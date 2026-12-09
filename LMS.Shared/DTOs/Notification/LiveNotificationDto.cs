namespace LMS.Shared.DTOs.Notification;

public record LiveNotificationDto
{
    /// <summary>Kind value of a control message that disables links to deleted content.</summary>
    public const string LinksRemovedKind = "links-removed";

    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Title { get; init; }
    public required string Message { get; init; }
    public string Category { get; init; } = "System";
    public string? LinkUrl { get; init; }
    public string? ActorName { get; init; }
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;

    /// <summary>"notification" for a normal message, <see cref="LinksRemovedKind"/> for a control message.</summary>
    public string Kind { get; init; } = "notification";

    /// <summary>For <see cref="LinksRemovedKind"/>: links that now point to deleted content.</summary>
    public string[]? RemovedLinks { get; init; }
}
