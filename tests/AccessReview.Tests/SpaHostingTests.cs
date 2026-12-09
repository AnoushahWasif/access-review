using System.Net;
using AccessReview.Web;

namespace AccessReview.Tests;

public sealed class SpaHostingTests(AppFactory factory) : IClassFixture<AppFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        return await client.SendAsync(request, Ct);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/reviews")]
    [InlineData("/campaigns/01937a6e-6b8c-7c2f-9a41-3f1d2e8b5c10/items")]
    [InlineData("/apis")]
    public async Task AppPagesGetIndexWithoutSigningIn(string path)
    {
        using var response = await SendAsync(HttpMethod.Get, path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains(TestWebRoot.IndexMarker, await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.True(response.Headers.CacheControl?.NoCache);
        Assert.Equal(SecurityHeaders.ContentSecurityPolicy, Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
    }

    [Fact]
    public async Task HashedAssetsAreCachedForAYear()
    {
        using var response = await SendAsync(HttpMethod.Get, TestWebRoot.Script);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/javascript", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal((TimeSpan?)TimeSpan.FromDays(365), response.Headers.CacheControl?.MaxAge);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
    }

    [Theory]
    [InlineData("/assets/missing-123.js")]
    [InlineData("/favicon.ico")]
    public async Task AMissingFileIsNeverTheIndex(string path)
    {
        using var response = await SendAsync(HttpMethod.Get, path);

        // It matches no route, so the sign-in fallback answers, as for any unknown URL.
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.DoesNotContain(TestWebRoot.IndexMarker, await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GET", "/api")]
    [InlineData("GET", "/api/v1/does-not-exist")]
    [InlineData("GET", "/API/v1/does-not-exist")]
    [InlineData("GET", "/health/nope")]
    [InlineData("POST", "/reviews")]
    public async Task ApiRoutesAndOtherMethodsNeverFallBackToTheApp(string method, string path)
    {
        using var response = await SendAsync(new HttpMethod(method), path);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.DoesNotContain(TestWebRoot.IndexMarker, await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("reviews/", true)]
    [InlineData("people/jo.smith/", false)]
    [InlineData("api", false)]
    [InlineData("Api/v1/x", false)]
    [InlineData("health", false)]
    [InlineData("healthy", true)]
    [InlineData("assets/app.js", false)]
    public void WhichPathsAreAppPages(string? path, bool expected)
    {
        Assert.Equal(expected, SpaPathConstraint.IsAppPage(path));
    }
}
