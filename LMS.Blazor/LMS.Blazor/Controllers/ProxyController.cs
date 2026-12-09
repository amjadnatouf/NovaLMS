using LMS.Blazor.Services;
using LMS.Shared.DTOs.AuthDtos;
using LMS.Shared.DTOs.Notification;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;

[IgnoreAntiforgeryToken]
[Route("api/proxy")]
[ApiController]
[Authorize]
[RequestSizeLimit(ApiProxyController.MaxRequestBytes)]
[RequestFormLimits(MultipartBodyLengthLimit = ApiProxyController.MaxRequestBytes)]
public class ApiProxyController : ControllerBase
{
    /// <summary>Largest request body the proxy accepts (uploads are limited to 10 MB per file).</summary>
    public const long MaxRequestBytes = 25 * 1024 * 1024;

    /// <summary>
    /// Only these browser headers are forwarded to the API. Everything else, in particular
    /// Cookie (the Identity session) and Authorization, stays on this server.
    /// </summary>
    private static readonly HashSet<string> ForwardedRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Accept",
        "Accept-Language",
        "Accept-Encoding",
        "If-None-Match",
        "If-Modified-Since",
        "Range"
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ITokenStorage _tokenStorage;
    private readonly NotificationSocketManager _notificationSockets;
    private readonly ProxyNotificationPlanner _notificationPlanner;
    private readonly ILogger<ApiProxyController> _logger;

    public ApiProxyController(
        IHttpClientFactory httpClientFactory,
        ITokenStorage tokenStorage,
        NotificationSocketManager notificationSockets,
        ProxyNotificationPlanner notificationPlanner,
        ILogger<ApiProxyController> logger)
    {
        _httpClientFactory = httpClientFactory;
        _tokenStorage = tokenStorage;
        _notificationSockets = notificationSockets;
        _notificationPlanner = notificationPlanner;
        _logger = logger;
    }

    [Route("{**endpoint}")]
    [AcceptVerbs("GET", "POST", "PUT", "DELETE", "PATCH")]
    public async Task<IActionResult> ProxyRequest(string endpoint, CancellationToken ct)
    {
        if (!IsAllowedEndpoint(endpoint))
            return BadRequest("Invalid API endpoint.");

        var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized("User ID not found");

        var accessToken = await _tokenStorage.GetAccessTokenAsync(userId);
        if (string.IsNullOrWhiteSpace(accessToken))
            return Unauthorized("Unable to obtain valid access token");

        var client = _httpClientFactory.CreateClient("LmsApiClient");

        try
        {
            // Resolve who should be notified *before* forwarding (deletes remove the data we need).
            var deliveries = await _notificationPlanner.PlanAsync(Request, endpoint, accessToken, User, ct);

            using var response = await ForwardRequestToApiAsync(client, endpoint, accessToken, ct);


            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                var newTokens = await TryRefreshTokenAsync(client, userId, ct);
                if (newTokens == null)
                {
                    await _tokenStorage.RemoveTokensAsync(userId);
                    return Unauthorized("Token refresh failed");
                }

                // The first plan ran with the expired token, so its lookups failed: plan again.
                deliveries = await _notificationPlanner.PlanAsync(Request, endpoint, newTokens.AccessToken, User, ct);

                using var retryResponse = await ForwardRequestToApiAsync(client, endpoint, newTokens.AccessToken, ct);
                if (retryResponse.IsSuccessStatusCode)
                {
                    await PublishAsync(deliveries, userId, ct);
                    await RemoveLinksToDeletedContentAsync(endpoint, ct);
                }
                return await ConvertHttpResponseToActionResultAsync(retryResponse, ct);
            }

            if (response.IsSuccessStatusCode)
            {
                await PublishAsync(deliveries, userId, ct);
                await RemoveLinksToDeletedContentAsync(endpoint, ct);
            }

            return await ConvertHttpResponseToActionResultAsync(response, ct);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Could not reach the API for {Method} {Endpoint}.", Request.Method, endpoint);
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                "Service unavailable could not reach API");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new EmptyResult();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Proxy request failed for {Method} {Endpoint}.", Request.Method, endpoint);
            return StatusCode(StatusCodes.Status500InternalServerError, "Internal server error");
        }
    }

    private async Task<TokenDto?> TryRefreshTokenAsync(HttpClient client, string userId, CancellationToken ct)
    {
        try
        {
            TokenDto? token = await _tokenStorage.GetTokensAsync(userId);
            if (token == null)
                return null;

            var refreshEndPoint = "api/token/refresh";
            var jsonContent = JsonSerializer.Serialize(token);
            var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

            var response = await client.PostAsync(refreshEndPoint, content, ct);

            if (!response.IsSuccessStatusCode)
                return null;

            var responseContwnt = await response.Content.ReadAsStringAsync(ct);
            var newTokens = JsonSerializer.Deserialize<TokenDto?>(responseContwnt, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            });

            if (newTokens == null)
                return null;

            await _tokenStorage.StoreTokensAsync(userId, newTokens);

            return newTokens;

        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<IActionResult> ConvertHttpResponseToActionResultAsync(HttpResponseMessage response, CancellationToken ct)
    {
        Response.StatusCode = (int)response.StatusCode;

        foreach (var header in response.Headers)
            Response.Headers[header.Key] = header.Value.ToArray();

        foreach (var header in response.Content.Headers)
            Response.Headers[header.Key] = header.Value.ToArray();

        Response.Headers.Remove("transfer-encoding");

        if (!response.IsSuccessStatusCode)
            _logger.LogWarning("API request failed. Status: {StatusCode}", response.StatusCode);

        await using var responseStream = await response.Content.ReadAsStreamAsync(ct);
        await responseStream.CopyToAsync(Response.Body, ct);

        return new EmptyResult();
    }

    private async Task<HttpResponseMessage> ForwardRequestToApiAsync(
    HttpClient client,
    string endpoint,
    string accessToken,
    CancellationToken ct)
    {
        var targetUri = BuildTargetUri(client.BaseAddress!, endpoint);

        var requestMessage = new HttpRequestMessage(new HttpMethod(Request.Method), targetUri);
        requestMessage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync(ct);
            var multipartContent = new MultipartFormDataContent();

            foreach (var field in form)
            {
                foreach (var value in field.Value)
                {
                    multipartContent.Add(new StringContent(value ?? string.Empty), field.Key);
                }
            }

            foreach (var file in form.Files)
            {

                await using var sourceStream = file.OpenReadStream();
                using var ms = new MemoryStream();
                await sourceStream.CopyToAsync(ms, ct);

                var fileContent = new ByteArrayContent(ms.ToArray());

                if (!string.IsNullOrWhiteSpace(file.ContentType))
                {
                    fileContent.Headers.ContentType =
                        MediaTypeHeaderValue.Parse(file.ContentType);
                }

                multipartContent.Add(fileContent, file.Name, file.FileName);
            }

            requestMessage.Content = multipartContent;
        }
        else if (Request.ContentLength > 0 || Request.Headers.ContainsKey("Transfer-Encoding"))
        {
            Request.EnableBuffering();

            if (Request.Body.CanSeek)
                Request.Body.Position = 0;

            using var buffer = new MemoryStream();
            await Request.Body.CopyToAsync(buffer, ct);

            if (Request.Body.CanSeek)
                Request.Body.Position = 0;

            requestMessage.Content = new ByteArrayContent(buffer.ToArray());

            if (!string.IsNullOrWhiteSpace(Request.ContentType))
            {
                requestMessage.Content.Headers.ContentType =
                    MediaTypeHeaderValue.Parse(Request.ContentType);
            }
        }

        foreach (var header in Request.Headers)
        {
            if (!ForwardedRequestHeaders.Contains(header.Key))
                continue;

            var addedToRequestHeaders = requestMessage.Headers.TryAddWithoutValidation(
                header.Key,
                header.Value.ToArray());

            if (!addedToRequestHeaders && requestMessage.Content is not null)
            {
                requestMessage.Content.Headers.TryAddWithoutValidation(
                    header.Key,
                    header.Value.ToArray());
            }
        }

        return await client.SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    /// <summary>
    /// Accepts only relative API paths such as "api/courses/5". Absolute URLs ("https://other.host/..."),
    /// protocol-relative or rooted paths ("//other.host", "/x"), backslashes and dot segments are rejected,
    /// so a crafted link can never make the server send the user's token anywhere but the API.
    /// </summary>
    public static bool IsAllowedEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
            return false;

        if (!endpoint.StartsWith("api/", StringComparison.OrdinalIgnoreCase))
            return false;

        if (endpoint.Contains('\\') || endpoint.Contains(':') || endpoint.Contains("//"))
            return false;

        var segments = endpoint.Split('/');
        if (segments.Any(s => s == "." || s == ".."))
            return false;

        return Uri.TryCreate(endpoint, UriKind.Relative, out _);
    }

    private Uri BuildTargetUri(Uri baseAddress, string endpoint)
    {
        var uri = new Uri(baseAddress, endpoint);

        // Defence in depth: the resolved address must still be on the API host.
        if (!string.Equals(uri.Scheme, baseAddress.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Authority, baseAddress.Authority, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Proxy target is not on the API host.");
        }

        var builder = new UriBuilder(uri);

        if (Request.QueryString.HasValue)
        {
            builder.Query = Request.QueryString.Value!.TrimStart('?');
        }

        return builder.Uri;
    }
    /// <summary>
    /// After a successful DELETE of a course, module or activity, old notifications that link to it
    /// are disabled for everyone, so clicking them can't open a page for content that no longer exists.
    /// </summary>
    private async Task RemoveLinksToDeletedContentAsync(string endpoint, CancellationToken ct)
    {
        if (!HttpMethods.IsDelete(Request.Method))
            return;

        var segs = endpoint.Split('?')[0].Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length != 3 || !segs[0].Equals("api", StringComparison.OrdinalIgnoreCase) || !int.TryParse(segs[2], out var id))
            return;

        string[] links = segs[1].ToLowerInvariant() switch
        {
            "activities" => [$"/activities/{id}/details", $"/admin/activities/{id}/details"],
            "modules" => [$"/modules/{id}/details", $"/admin/modules/{id}/details"],
            "courses" => [$"/courses/{id}", $"/admin/courses/{id}", $"/admin/courses/{id}/details"],
            _ => []
        };

        try
        {
            await _notificationSockets.RemoveLinksAsync(links, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to remove notification links for {Endpoint}.", endpoint);
        }
    }

    private async Task PublishAsync(IReadOnlyList<NotificationDelivery> deliveries, string actorUserId, CancellationToken ct)
    {
        foreach (var delivery in deliveries)
        {
            try
            {
                await _notificationSockets.BroadcastAsync(
                    delivery.Notification,
                    delivery.Roles,
                    delivery.UserIds,
                    excludeUserId: actorUserId,
                    ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to publish live notification {Title}.", delivery.Notification.Title);
            }
        }
    }
}
