using LMS.Shared.DTOs.Notification;
using Microsoft.AspNetCore.Components;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace LMS.Blazor.Client.Services;

public sealed class LiveNotificationClient : IAsyncDisposable
{
    public sealed class NotificationEntry
    {
        public required LiveNotificationDto Payload { get; set; }
        public bool IsRead { get; set; }
        /// <summary>The content this notification linked to has been deleted.</summary>
        public bool LinkRemoved { get; set; }
    }

    private readonly NavigationManager _navigation;
    private readonly ILogger<LiveNotificationClient> _logger;
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);
    private readonly List<NotificationEntry> _items = [];

    private CancellationTokenSource? _cts;
    private Task? _listenLoopTask;
    private bool _started;

    public LiveNotificationClient(NavigationManager navigation, ILogger<LiveNotificationClient> logger)
    {
        _navigation = navigation;
        _logger = logger;
    }

    public IReadOnlyList<NotificationEntry> Items => _items;
    public int UnreadCount => _items.Count(i => !i.IsRead);
    public bool IsConnected { get; private set; }

    public event Action<LiveNotificationDto>? OnNotificationReceived;
    public event Action? OnStateChanged;

    public void EnsureStarted()
    {
        if (_started)
            return;

        _started = true;
        _cts = new CancellationTokenSource();
        _listenLoopTask = RunSocketLoopAsync(_cts.Token);
    }

    public void MarkAllRead()
    {
        foreach (var item in _items)
            item.IsRead = true;

        OnStateChanged?.Invoke();
    }

    public void MarkRead(Guid id)
    {
        var entry = _items.FirstOrDefault(i => i.Payload.Id == id);
        if (entry is not null && !entry.IsRead)
        {
            entry.IsRead = true;
            OnStateChanged?.Invoke();
        }
    }

    private void ApplyRemovedLinks(string[]? links)
    {
        if (links is null || links.Length == 0)
            return;

        var removed = links.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changed = false;
        foreach (var entry in _items)
        {
            if (entry.Payload.LinkUrl is { } url && removed.Contains(url))
            {
                entry.Payload = entry.Payload with { LinkUrl = null };
                entry.LinkRemoved = true;
                changed = true;
            }
        }

        if (changed)
            OnStateChanged?.Invoke();
    }

    private async Task RunSocketLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using var ws = new ClientWebSocket();
            try
            {
                var baseUri = new Uri(_navigation.BaseUri);
                var scheme = baseUri.Scheme == "https" ? "wss" : "ws";
                var socketUri = new Uri($"{scheme}://{baseUri.Authority}/ws/notifications");

                await ws.ConnectAsync(socketUri, ct);
                IsConnected = true;
                OnStateChanged?.Invoke();

                var buffer = new byte[4096];
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await ws.ReceiveAsync(buffer, ct);
                        if (result.MessageType == WebSocketMessageType.Close)
                            break;
                        ms.Write(buffer, 0, result.Count);
                    }
                    while (!result.EndOfMessage);

                    if (result.MessageType == WebSocketMessageType.Close)
                        break;

                    var json = Encoding.UTF8.GetString(ms.ToArray());
                    var dto = JsonSerializer.Deserialize<LiveNotificationDto>(json, _jsonOptions);
                    if (dto?.Kind == LiveNotificationDto.LinksRemovedKind)
                    {
                        ApplyRemovedLinks(dto.RemovedLinks);
                        continue;
                    }

                    if (dto is not null && _items.All(x => x.Payload.Id != dto.Id))
                    {
                        _items.Insert(0, new NotificationEntry { Payload = dto, IsRead = false });
                        if (_items.Count > 30)
                            _items.RemoveAt(_items.Count - 1);

                        OnNotificationReceived?.Invoke(dto);
                        OnStateChanged?.Invoke();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Notification WebSocket disconnected; retrying shortly.");
            }
            finally
            {
                if (IsConnected)
                {
                    IsConnected = false;
                    OnStateChanged?.Invoke();
                }
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(4), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync();
            _cts.Dispose();
        }

        if (_listenLoopTask is not null)
        {
            try { await _listenLoopTask; } catch { }
        }
    }
}
