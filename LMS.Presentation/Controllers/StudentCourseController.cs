using LMS.Shared.DTOs.Course;
using LMS.Shared.DTOs.User;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Service.Contracts;
using Swashbuckle.AspNetCore.Annotations;
using System.Security.Claims;

namespace LMS.Presentation.Controllers;

[Route("api/studentcourse")]
[ApiController]
[Authorize]
public class StudentCourseController : ControllerBase
{
    private readonly IStudentCourseService studentCourseService;

    public StudentCourseController(IStudentCourseService studentCourseService)
    {
        this.studentCourseService = studentCourseService;
    }

    [HttpGet("mycourse")]
    [SwaggerOperation(
        Summary = "Get current student's primary enrolled course",
        Description = "Returns the first enrolled course for the authenticated student. Requires JWT.")]
    [SwaggerResponse(StatusCodes.Status200OK, "Course found", typeof(CourseDto))]
    [SwaggerResponse(StatusCodes.Status401Unauthorized, "Not authenticated")]
    [SwaggerResponse(StatusCodes.Status404NotFound, "User is not a student, has no course, or course not found")]
    public async Task<ActionResult<CourseDto>> GetMyCourse()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized();

        var course = await studentCourseService.GetStudentCourseAsync(userId);
        if (course is null)
            return NotFound();

        return Ok(course);
    }

    [HttpGet("mycourses")]
    [SwaggerOperation(
        Summary = "Get all enrolled courses for the current student",
        Description = "Returns all courses the authenticated student is enrolled in. Requires JWT.")]
    [SwaggerResponse(StatusCodes.Status200OK, "Enrolled courses", typeof(IReadOnlyList<CourseDto>))]
    [SwaggerResponse(StatusCodes.Status401Unauthorized, "Not authenticated")]
    public async Task<ActionResult<IReadOnlyList<CourseDto>>> GetMyCourses()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized();

        var courses = await studentCourseService.GetStudentCoursesAsync(userId);
        return Ok(courses);
    }

    [HttpGet("classmates")]
    [SwaggerOperation(
        Summary = "Get classmates in the same course",
        Description = "Returns other students enrolled in the specified course (or the student's first course if omitted). Current user is excluded.")]
    [SwaggerResponse(StatusCodes.Status200OK, "List of classmates", typeof(IEnumerable<StudentDto>))]
    [SwaggerResponse(StatusCodes.Status401Unauthorized, "Not authenticated")]
    [SwaggerResponse(StatusCodes.Status404NotFound, "Cannot resolve student's course")]
    public async Task<ActionResult<IReadOnlyList<StudentDto>>> GetClassmates([FromQuery] int? courseId = null)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized();

        int resolvedCourseId;
        if (courseId.HasValue)
        {
            resolvedCourseId = courseId.Value;
        }
        else
        {
            var course = await studentCourseService.GetStudentCourseAsync(userId);
            if (course is null)
                return NotFound();
            resolvedCourseId = course.Id;
        }

        var classmates = await studentCourseService.GetCourseClassmatesAsync(resolvedCourseId, userId);
        return Ok(classmates);
    }
}
