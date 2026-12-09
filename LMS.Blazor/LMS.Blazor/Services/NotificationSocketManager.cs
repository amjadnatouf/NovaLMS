using LMS.Shared.DTOs.Notification;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;

namespace LMS.Blazor.Services;

public class NotificationSocketManager
{
    private sealed record SocketClient(
        string ConnectionId,
        WebSocket Socket,
        string UserId,
        string UserName,
        HashSet<string> Roles)
    {
        public SemaphoreSlim SendLock { get; } = new(1, 1);
    }

    private sealed record NotificationTarget(
        HashSet<string> Roles,
        HashSet<string> UserIds,
        string? ExcludeUserId);

    private sealed record StoredNotification(
        LiveNotificationDto Notification,
        NotificationTarget Target);

    private readonly ConcurrentDictionary<string, SocketClient> _clients = new();
    private readonly ConcurrentQueue<StoredNotification> _recent = new();
    private readonly object _recentLock = new();
    private readonly ILogger<NotificationSocketManager> _logger;
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);

    public NotificationSocketManager(ILogger<NotificationSocketManager> logger)
    {
        _logger = logger;
    }

    public async Task HandleConnectionAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var userName = context.User.Identity?.Name ?? "User";
        var roles = context.User.FindAll(ClaimTypes.Role)
            .Select(c => c.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var connectionId = Guid.NewGuid().ToString("N");
        var client = new SocketClient(connectionId, socket, userId, userName, roles);
        _clients[connectionId] = client;

        _logger.LogDebug("WebSocket connected: {ConnectionId} ({UserName})", connectionId, userName);

        try
        {
            // Replay only recent notifications that this user/role is authorized to see
            foreach (var entry in _recent.Where(e => MatchesRecipient(client, e.Target)).TakeLast(5))
            {
                await SendToClientAsync(client, entry.Notification, context.RequestAborted);
            }

            var buffer = new byte[1024];
            while (socket.State == WebSocketState.Open && !context.RequestAborted.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(buffer, context.RequestAborted);
                if (result.MessageType == WebSocketMessageType.Close)
                    break;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException)
        {
        }
        finally
        {
            _clients.TryRemove(connectionId, out _);
            if (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived)
            {
                try
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closed", CancellationToken.None);
                }
                catch
                {
                }
            }
        }
    }

    /// <summary>
    /// Sends a notification to every connected client that is in one of <paramref name="targetRoles"/>
    /// or whose user id is in <paramref name="targetUserIds"/>. A notification with no targets is
    /// delivered to nobody (never broadcast to everyone by accident).
    /// </summary>
    public async Task BroadcastAsync(
        LiveNotificationDto notification,
        IEnumerable<string>? targetRoles = null,
        IEnumerable<string>? targetUserIds = null,
        string? excludeUserId = null,
        CancellationToken ct = default)
    {
        var target = new NotificationTarget(
            ToSet(targetRoles),
            ToSet(targetUserIds),
            string.IsNullOrWhiteSpace(excludeUserId) ? null : excludeUserId);

        if (target.Roles.Count == 0 && target.UserIds.Count == 0)
            return;

        lock (_recentLock)
        {
            _recent.Enqueue(new StoredNotification(notification, target));
            while (_recent.Count > 30 && _recent.TryDequeue(out _)) { }
        }

        var tasks = _clients.Values
            .Where(c => c.Socket.State == WebSocketState.Open && MatchesRecipient(c, target))
            .Select(c => SendToClientAsync(c, notification, ct))
            .ToList();

        if (tasks.Count > 0)
            await Task.WhenAll(tasks);
    }

    /// <summary>
    /// Content was deleted: strip links to it from the replay buffer and tell every connected
    /// client to disable those links, so an old notification no longer leads to a missing page.
    /// </summary>
    public async Task RemoveLinksAsync(IReadOnlyCollection<string> links, CancellationToken ct = default)
    {
        if (links.Count == 0)
            return;

        var removed = links.ToHashSet(StringComparer.OrdinalIgnoreCase);

        lock (_recentLock)
        {
            var kept = new List<StoredNotification>();
            while (_recent.TryDequeue(out var entry))
            {
                kept.Add(entry.Notification.LinkUrl is { } url && removed.Contains(url)
                    ? entry with { Notification = entry.Notification with { LinkUrl = null } }
                    : entry);
            }
            foreach (var entry in kept)
                _recent.Enqueue(entry);
        }

        var control = new LiveNotificationDto
        {
            Title = string.Empty,
            Message = string.Empty,
            Kind = LiveNotificationDto.LinksRemovedKind,
            RemovedLinks = removed.ToArray()
        };

        var tasks = _clients.Values
            .Where(c => c.Socket.State == WebSocketState.Open)
            .Select(c => SendToClientAsync(c, control, ct))
            .ToList();

        if (tasks.Count > 0)
            await Task.WhenAll(tasks);
    }

    private static HashSet<string> ToSet(IEnumerable<string>? values) =>
        values?.Where(v => !string.IsNullOrWhiteSpace(v)).ToHashSet(StringComparer.OrdinalIgnoreCase)
        ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private static bool MatchesRecipient(SocketClient client, NotificationTarget target)
    {
        if (target.ExcludeUserId is not null &&
            string.Equals(client.UserId, target.ExcludeUserId, StringComparison.OrdinalIgnoreCase))
            return false;

        return target.UserIds.Contains(client.UserId) || client.Roles.Any(target.Roles.Contains);
    }

    private async Task SendToClientAsync(SocketClient client, LiveNotificationDto notification, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(notification, _jsonOptions);
        var bytes = Encoding.UTF8.GetBytes(json);

        // WebSocket allows only one outstanding send per socket.
        await client.SendLock.WaitAsync(ct);
        try
        {
            await client.Socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
        }
        catch
        {
            _clients.TryRemove(client.ConnectionId, out _);
        }
        finally
        {
            client.SendLock.Release();
        }
    }
}
