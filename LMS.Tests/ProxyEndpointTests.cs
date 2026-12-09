namespace LMS.Tests;

/// <summary>
/// The proxy must only ever forward to relative API paths, so a crafted link cannot make the
/// server send a user's token or cookies to another host.
/// </summary>
public class ProxyEndpointTests
{
    [Theory]
    [InlineData("api/courses")]
    [InlineData("api/courses/5")]
    [InlineData("api/documents/12/file")]
    [InlineData("api/users/abc-123/enroll/4")]
    [InlineData("API/activity-types")]
    public void Allows_relative_api_paths(string endpoint)
    {
        Assert.True(ApiProxyController.IsAllowedEndpoint(endpoint));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://evil.example/x")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("//evil.example/x")]
    [InlineData("/evil.example/x")]
    [InlineData("api//evil.example/x")]
    [InlineData("api/../../admin")]
    [InlineData("api/./courses")]
    [InlineData("api\\..\\x")]
    [InlineData("api/https:evil.example")]
    [InlineData("swagger/index.html")]
    [InlineData("courses")]
    public void Rejects_anything_that_could_leave_the_api(string? endpoint)
    {
        Assert.False(ApiProxyController.IsAllowedEndpoint(endpoint));
    }
}
