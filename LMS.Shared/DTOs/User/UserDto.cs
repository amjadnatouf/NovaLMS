namespace LMS.Shared.DTOs.User;

public record UserDto : UserBasicDto
{
    public required string Role { get; init; }
    public int? CourseId { get; init; }
    public string? CourseName { get; init; }

    /// <summary>Courses a student is enrolled in.</summary>
    public List<int> CourseIds { get; init; } = [];
    public List<string> CourseNames { get; init; } = [];

    /// <summary>Courses a teacher is responsible for (assigned by an admin or created by the teacher).</summary>
    public List<int> TeachingCourseIds { get; init; } = [];
    public List<string> TeachingCourseNames { get; init; } = [];
}
