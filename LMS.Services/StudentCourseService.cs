using Domain.Models.Entities;
using LMS.Infractructure.Data;
using LMS.Shared.DTOs.Course;
using LMS.Shared.DTOs.User;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Service.Contracts;

namespace LMS.Services;

public class StudentCourseService : IStudentCourseService
{
    private const string StudentRole = "Student";

    private readonly UserManager<ApplicationUser> userManager;
    private readonly ICourseService courseService;
    private readonly ApplicationDbContext db;
    private readonly ILmsAccessService lmsAccessService;

    public StudentCourseService(
        UserManager<ApplicationUser> userManager,
        ICourseService courseService,
        ApplicationDbContext db,
        ILmsAccessService lmsAccessService)
    {
        this.userManager = userManager;
        this.courseService = courseService;
        this.db = db;
        this.lmsAccessService = lmsAccessService;
    }

    public async Task<CourseDto?> GetStudentCourseAsync(string userId)
    {
        var courses = await GetStudentCoursesAsync(userId);
        return courses.FirstOrDefault();
    }

    public async Task<IReadOnlyList<CourseDto>> GetStudentCoursesAsync(string userId)
    {
        var user = await userManager.FindByIdAsync(userId);
        if (user is null)
            return [];

        if (!await userManager.IsInRoleAsync(user, StudentRole))
            return [];

        var courseIds = await db.CourseStudents
            .AsNoTracking()
            .Where(cs => cs.StudentId == userId)
            .Select(cs => cs.CourseId)
            .ToListAsync();

        if (user.CourseId is int legacyCourseId && !courseIds.Contains(legacyCourseId))
            courseIds.Add(legacyCourseId);

        if (courseIds.Count == 0)
            return [];

        var result = new List<CourseDto>(courseIds.Count);
        foreach (var courseId in courseIds)
        {
            var course = await courseService.GetCourseByIdAsync(courseId, userId);
            if (course is not null)
                result.Add(course);
        }

        return result;
    }

    public async Task<IReadOnlyList<StudentDto>> GetCourseClassmatesAsync(int courseId, string requestingUserId)
    {
        // Students may only list classmates of a course they are enrolled in (Admin/Teacher pass).
        await lmsAccessService.EnsureCanAccessCourseAsync(requestingUserId, courseId);

        var enrolledStudentIds = await db.CourseStudents
            .AsNoTracking()
            .Where(cs => cs.CourseId == courseId && cs.StudentId != requestingUserId)
            .Select(cs => cs.StudentId)
            .ToListAsync();

        var users = await userManager.Users
            .AsNoTracking()
            .Where(u => u.Id != requestingUserId && (enrolledStudentIds.Contains(u.Id) || u.CourseId == courseId))
            .OrderBy(u => u.UserName)
            .ToListAsync();

        return users
            .Select(u => new StudentDto
            {
                Id = u.Id,
                Name = u.UserName ?? string.Empty,
                Email = u.Email ?? string.Empty
            })
            .ToList();
    }
}
