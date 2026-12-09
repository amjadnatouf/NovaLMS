using AutoMapper;
using Domain.Models.Entities;
using LMS.Infractructure.Data;
using LMS.Shared.DTOs.Common;
using LMS.Shared.DTOs.User;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Service.Contracts;

namespace LMS.Services;

public class UserService : IUserService
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly RoleManager<IdentityRole> _roleManager;
    private readonly ApplicationDbContext _db;
    private readonly IMapper _mapper;

    public UserService(UserManager<ApplicationUser> userManager, RoleManager<IdentityRole> roleManager, ApplicationDbContext db, IMapper mapper)
    {
        _userManager = userManager;
        _roleManager = roleManager;
        _db = db;
        _mapper = mapper;
    }

    // helpers
    private async Task<string?> GetRoleIdAsync(string roleName, CancellationToken ct) =>
        await _db.Roles
            .Where(r => r.Name == roleName)
            .Select(r => r.Id)
            .FirstOrDefaultAsync(ct);

    private IQueryable<ApplicationUser> UsersInRole(string roleId) =>
        _db.Users.Where(u =>
            _db.UserRoles.Any(ur => ur.UserId == u.Id && ur.RoleId == roleId));

    private async Task<UserDto> MapToUserDtoAsync(ApplicationUser u)
    {
        var roles = await _userManager.GetRolesAsync(u);
        var enrolledCourses = u.EnrolledCourses?
            .Where(cs => cs.Course is not null)
            .Select(cs => (cs.CourseId, cs.Course.Name))
            .ToList() ?? [];

        if (u.CourseId is int legacyId && enrolledCourses.All(c => c.CourseId != legacyId))
        {
            var legacyName = u.Course?.Name;
            if (!string.IsNullOrEmpty(legacyName))
                enrolledCourses.Add((legacyId, legacyName));
        }

        var teachingCourses = roles.Contains("Teacher")
            ? await _db.CourseTeachers
                .AsNoTracking()
                .Where(t => t.TeacherId == u.Id)
                .OrderBy(t => t.Course.Name)
                .Select(t => new { t.CourseId, t.Course.Name })
                .ToListAsync()
            : [];

        return new UserDto
        {
            Id = u.Id,
            Name = u.UserName ?? string.Empty,
            Email = u.Email ?? string.Empty,
            Role = roles.FirstOrDefault() ?? "Unknown",
            CourseId = enrolledCourses.FirstOrDefault().CourseId is int firstId && firstId > 0 ? firstId : u.CourseId,
            CourseName = enrolledCourses.Count > 0
                ? string.Join(", ", enrolledCourses.Select(c => c.Name))
                : u.Course?.Name,
            CourseIds = enrolledCourses.Select(c => c.CourseId).ToList(),
            CourseNames = enrolledCourses.Select(c => c.Name).ToList(),
            TeachingCourseIds = teachingCourses.Select(c => c.CourseId).ToList(),
            TeachingCourseNames = teachingCourses.Select(c => c.Name).ToList()
        };
    }

    private async Task<ApplicationUser> RequireUserInRoleAsync(string userId, string role)
    {
        var user = await _userManager.FindByIdAsync(userId)
            ?? throw new KeyNotFoundException($"User '{userId}' was not found.");

        if (!await _userManager.IsInRoleAsync(user, role))
            throw new InvalidOperationException($"'{user.UserName}' is not a {role.ToLowerInvariant()}.");

        return user;
    }

    // ---------------------------------------------------------------- teacher ↔ course responsibility

    public async Task AddTeacherToCourseAsync(string teacherId, int courseId, CancellationToken ct = default)
    {
        await RequireUserInRoleAsync(teacherId, "Teacher");

        if (!await _db.Courses.AnyAsync(c => c.Id == courseId, ct))
            throw new KeyNotFoundException($"Course '{courseId}' was not found.");

        if (await _db.CourseTeachers.AnyAsync(t => t.CourseId == courseId && t.TeacherId == teacherId, ct))
            return;

        _db.CourseTeachers.Add(new CourseTeacher { CourseId = courseId, TeacherId = teacherId });
        await _db.SaveChangesAsync(ct);
    }

    public async Task RemoveTeacherFromCourseAsync(string teacherId, int courseId, CancellationToken ct = default)
    {
        var assignment = await _db.CourseTeachers
            .FirstOrDefaultAsync(t => t.CourseId == courseId && t.TeacherId == teacherId, ct);

        if (assignment is null)
            return;

        _db.CourseTeachers.Remove(assignment);
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Replaces the full set of courses a teacher is responsible for (one, many or all).</summary>
    public async Task<UserDto> SetTeacherCoursesAsync(string teacherId, IEnumerable<int> courseIds, CancellationToken ct = default)
    {
        var teacher = await RequireUserInRoleAsync(teacherId, "Teacher");

        var wanted = courseIds.Distinct().ToHashSet();
        var existingCourseIds = await _db.Courses
            .Where(c => wanted.Contains(c.Id))
            .Select(c => c.Id)
            .ToListAsync(ct);

        var missing = wanted.Except(existingCourseIds).ToList();
        if (missing.Count > 0)
            throw new KeyNotFoundException($"Course(s) not found: {string.Join(", ", missing)}.");

        var current = await _db.CourseTeachers.Where(t => t.TeacherId == teacherId).ToListAsync(ct);

        _db.CourseTeachers.RemoveRange(current.Where(t => !wanted.Contains(t.CourseId)));

        var currentIds = current.Select(t => t.CourseId).ToHashSet();
        foreach (var courseId in wanted.Where(id => !currentIds.Contains(id)))
            _db.CourseTeachers.Add(new CourseTeacher { CourseId = courseId, TeacherId = teacherId });

        await _db.SaveChangesAsync(ct);
        return await MapToUserDtoAsync(teacher);
    }

    private async Task<PagedResultDto<UserDto>> ToPagedResultAsync(
    IQueryable<ApplicationUser> query, int page, int pageSize, CancellationToken ct)
    {
        // Same bounds as QueryableExtensions.PagedResult: page >= 1, page size 1..1000.
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 1000);

        var totalCount = await query.CountAsync(ct);
        var skip = (long)(page - 1) * pageSize;
        var users = skip > int.MaxValue
            ? new List<ApplicationUser>()
            : await query
                .Skip((int)skip)
                .Take(pageSize)
                .ToListAsync(ct);

        var items = new List<UserDto>(users.Count);
        foreach (var u in users)
            items.Add(await MapToUserDtoAsync(u));

        return new PagedResultDto<UserDto>
        {
            Items = items,
            TotalCount = totalCount,
            PageNumber = page,
            PageSize = pageSize
        };
    }

    private async Task<PagedResultDto<UserDto>> GetUsersByRolePagedAsync(
        string roleName, int page, int pageSize, CancellationToken ct)
    {
        var roleId = await GetRoleIdAsync(roleName, ct);
        if (roleId is null) return new PagedResultDto<UserDto>
        {
            Items = [],
            TotalCount = 0,
            PageNumber = page,
            PageSize = pageSize
        };

        var query = UsersInRole(roleId)
            .Include(u => u.Course)
            .Include(u => u.EnrolledCourses)
                .ThenInclude(cs => cs.Course)
            .OrderBy(u => u.Email);

        return await ToPagedResultAsync(query, page, pageSize, ct);
    }

    // queries
    public Task<PagedResultDto<UserDto>> GetAllStudentsAsync(
        int page, int pageSize, CancellationToken ct = default) =>
        GetUsersByRolePagedAsync("Student", page, pageSize, ct);

    public async Task<UserDto?> GetUserByIdAsync(string id, CancellationToken ct = default)
    {
        var user = await _db.Users
            .Include(u => u.Course)
            .Include(u => u.EnrolledCourses)
                .ThenInclude(cs => cs.Course)
            .FirstOrDefaultAsync(u => u.Id == id, ct);

        return user is null ? null : await MapToUserDtoAsync(user);
    }

    public async Task<ApplicationUser?> GetUserWithRelationsAsync(string userId, CancellationToken ct = default)
    {
        return await _db.Users
            .Include(u => u.TeachingCourses)
            .Include(u => u.UploadedDocuments)
            .Include(u => u.Course)
            .Include(u => u.EnrolledCourses)
            .FirstOrDefaultAsync(u => u.Id == userId, ct);
    }

    public async Task<IEnumerable<StudentDto>> GetUsersByCourseAsync(
        int courseId, CancellationToken ct = default)
    {
        return await _db.Users
            .Where(u => u.CourseId == courseId || u.EnrolledCourses.Any(cs => cs.CourseId == courseId))
            .OrderBy(u => u.UserName)
            .Select(u => new StudentDto
            {
                Id = u.Id,
                Name = u.UserName ?? string.Empty,
                Email = u.Email ?? string.Empty
            })
            .ToListAsync(ct);
    }

    public async Task<PagedResultDto<UserDto>> GetUsersWithoutCourseAsync(
        int page, int pageSize, CancellationToken ct = default)
    {
        var roleId = await GetRoleIdAsync("Student", ct);
        if (roleId is null) return new PagedResultDto<UserDto>
        {
            Items = [],
            TotalCount = 0,
            PageNumber = page,
            PageSize = pageSize
        };

        var query = UsersInRole(roleId)
            .Where(u => u.CourseId == null && !u.EnrolledCourses.Any())
            .OrderBy(u => u.Email);

        return await ToPagedResultAsync(query, page, pageSize, ct);
    }

    public Task<PagedResultDto<UserDto>> GetTeachersAsync(
        int page, int pageSize, CancellationToken ct = default) =>
        GetUsersByRolePagedAsync("Teacher", page, pageSize, ct);

    public Task<PagedResultDto<UserDto>> GetAdminsAsync(
        int page, int pageSize, CancellationToken ct = default) =>
        GetUsersByRolePagedAsync("Admin", page, pageSize, ct);

    // commands

    public async Task<(IdentityResult, UserDto?)> CreateUserAsync(CreateUserDto createUserDto, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(createUserDto);

        var isRoleValid = !string.IsNullOrWhiteSpace(createUserDto.Role);

        if (isRoleValid)
        {
            var roleExists = await _roleManager.RoleExistsAsync(createUserDto.Role);
            if (!roleExists)
                return (IdentityResult.Failed(new IdentityError { Description = "Role does not exist" }), null);
        }

        var user = _mapper.Map<ApplicationUser>(createUserDto);
        user.EmailConfirmed = true;
        if (createUserDto.Role is "Teacher" or "Admin")
            user.CourseId = null;

        var result = await _userManager.CreateAsync(user, createUserDto.Password);

        if (result.Succeeded && isRoleValid)
            result = await _userManager.AddToRoleAsync(user, createUserDto.Role);

        if (result.Succeeded && createUserDto.CourseId is int initialCourseId && createUserDto.Role == "Student")
        {
            var exists = await _db.CourseStudents.AnyAsync(cs => cs.CourseId == initialCourseId && cs.StudentId == user.Id, ct);
            if (!exists)
            {
                _db.CourseStudents.Add(new CourseStudent { CourseId = initialCourseId, StudentId = user.Id });
                await _db.SaveChangesAsync(ct);
            }
        }

        // A teacher created with a course becomes responsible for that course.
        if (result.Succeeded && createUserDto.CourseId is int teacherCourseId && createUserDto.Role == "Teacher")
            await AddTeacherToCourseAsync(user.Id, teacherCourseId, ct);

        return (result, result.Succeeded ? await MapToUserDtoAsync(user) : null);
    }

    public async Task EnrollUserInCourseAsync(string userId, int courseId, CancellationToken ct = default)
    {
        // Only students are enrolled; teachers are assigned via AddTeacherToCourseAsync.
        var user = await RequireUserInRoleAsync(userId, "Student");

        var courseExists = await _db.Courses.AnyAsync(c => c.Id == courseId, ct);
        if (!courseExists)
            throw new KeyNotFoundException($"Course '{courseId}' was not found.");

        var alreadyEnrolled = await _db.CourseStudents
            .AnyAsync(cs => cs.CourseId == courseId && cs.StudentId == userId, ct);

        if (!alreadyEnrolled)
        {
            _db.CourseStudents.Add(new CourseStudent
            {
                CourseId = courseId,
                StudentId = userId
            });
        }

        if (user.CourseId is null)
            user.CourseId = courseId;

        var result = await _userManager.UpdateAsync(user);
        if (!result.Succeeded)
            throw new InvalidOperationException(
                string.Join(", ", result.Errors.Select(e => e.Description)));

        await _db.SaveChangesAsync(ct);
    }

    public async Task RemoveUserFromCourseAsync(string userId, int? courseId = null, CancellationToken ct = default)
    {
        var user = await _userManager.FindByIdAsync(userId)
            ?? throw new KeyNotFoundException($"User '{userId}' was not found.");

        if (courseId.HasValue)
        {
            var enrollments = await _db.CourseStudents
                .Where(cs => cs.StudentId == userId && cs.CourseId == courseId.Value)
                .ToListAsync(ct);
            if (enrollments.Count > 0)
                _db.CourseStudents.RemoveRange(enrollments);

            if (user.CourseId == courseId.Value)
            {
                var nextCourseId = await _db.CourseStudents
                    .Where(cs => cs.StudentId == userId && cs.CourseId != courseId.Value)
                    .Select(cs => (int?)cs.CourseId)
                    .FirstOrDefaultAsync(ct);
                user.CourseId = nextCourseId;
            }
        }
        else
        {
            var enrollments = await _db.CourseStudents
                .Where(cs => cs.StudentId == userId)
                .ToListAsync(ct);
            if (enrollments.Count > 0)
                _db.CourseStudents.RemoveRange(enrollments);

            user.CourseId = null;
        }

        var result = await _userManager.UpdateAsync(user);
        if (!result.Succeeded)
            throw new InvalidOperationException(
                string.Join(", ", result.Errors.Select(e => e.Description)));

        await _db.SaveChangesAsync(ct);
    }

    public async Task DeleteUserAsync(string currentUserId, string targetUserId, CancellationToken ct = default)
    {
        if (currentUserId == targetUserId)
            throw new InvalidOperationException("You cannot delete your own account.");

        var user = await _userManager.FindByIdAsync(targetUserId)
            ?? throw new KeyNotFoundException($"User '{targetUserId}' was not found.");

        var result = await _userManager.DeleteAsync(user);
        if (!result.Succeeded)
            throw new InvalidOperationException(
                string.Join(", ", result.Errors.Select(e => e.Description)));
    }

    public async Task<UserDto> UpdateUserAsync(string userId, UpdateUserDto dto, CancellationToken ct = default)
    {
        var user = await _userManager.FindByIdAsync(userId)
            ?? throw new KeyNotFoundException($"User '{userId}' was not found.");

        // Role change
        if (!string.IsNullOrWhiteSpace(dto.Role))
        {
            if (!await _roleManager.RoleExistsAsync(dto.Role))
                throw new InvalidOperationException($"Role '{dto.Role}' does not exist.");

            var currentRoles = await _userManager.GetRolesAsync(user);
            if (!currentRoles.Contains(dto.Role))
            {
                var removeResult = await _userManager.RemoveFromRolesAsync(user, currentRoles);
                if (!removeResult.Succeeded)
                    throw new InvalidOperationException(
                        string.Join(", ", removeResult.Errors.Select(e => e.Description)));

                var addResult = await _userManager.AddToRoleAsync(user, dto.Role);
                if (!addResult.Succeeded)
                    throw new InvalidOperationException(
                        string.Join(", ", addResult.Errors.Select(e => e.Description)));

                await _userManager.UpdateSecurityStampAsync(user);
            }
        }

        // Course assignment
        if (dto.CourseId is not null)
        {
            var courseExists = await _db.Courses.AnyAsync(c => c.Id == dto.CourseId, ct);
            if (!courseExists)
                throw new KeyNotFoundException($"Course '{dto.CourseId}' was not found.");

            user.CourseId = dto.CourseId;
        }
        else
        {
            user.CourseId = null;
        }

        // Name update
        if (!string.IsNullOrWhiteSpace(dto.Name))
        {
            var setNameResult = await _userManager.SetUserNameAsync(user, dto.Name);
            if (!setNameResult.Succeeded)
                throw new InvalidOperationException(
                    string.Join(", ", setNameResult.Errors.Select(e => e.Description)));
        }

        // Email update
        if (!string.IsNullOrWhiteSpace(dto.Email))
        {
            var setEmailResult = await _userManager.SetEmailAsync(user, dto.Email);
            if (!setEmailResult.Succeeded)
                throw new InvalidOperationException(
                    string.Join(", ", setEmailResult.Errors.Select(e => e.Description)));
        }

        var updateResult = await _userManager.UpdateAsync(user);
        if (!updateResult.Succeeded)
            throw new InvalidOperationException(
                string.Join(", ", updateResult.Errors.Select(e => e.Description)));

        // reload with course name
        await _db.Entry(user).Reference(u => u.Course).LoadAsync(ct);

        return await MapToUserDtoAsync(user);
    }

    public async Task<IEnumerable<UserDto>> GetTeachersByCourseAsync(int courseId, CancellationToken ct = default)
    {
        var course = await _db.Courses
            .Include(c => c.CourseTeachers)
                .ThenInclude(ct => ct.Teacher)
            .FirstOrDefaultAsync(c => c.Id == courseId, ct);

        if (course is null) return [];

        return course.CourseTeachers.Select(ct => new UserDto
        {
            Id = ct.TeacherId,
            Name = ct.Teacher?.UserName ?? string.Empty,
            Email = ct.Teacher?.Email ?? string.Empty,
            Role = "Teacher"
        });
    }
}
