using System.Net;
using AccessReview.Web;

namespace AccessReview.Tests;

public sealed class WebBasicsTests(AppFactory factory) : IClassFixture<AppFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<HttpResponseMessage> GetAsync(string path)
    {
        using var client = factory.CreateClient();
        return await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
    }

    [Fact]
    public async Task LiveHealthSaysHealthyAndNothingMore()
    {
        using var response = await GetAsync("/health/live");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(Ct));
    }

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/api/v1/does-not-exist")]
    [InlineData(AppFactory.ThrowPath)]
    public async Task EveryResponseCarriesSecurityHeaders(string path)
    {
        using var response = await GetAsync(path);

        Assert.Equal(SecurityHeaders.ContentSecurityPolicy,
            Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
    }

    // The sign-in fallback covers requests that match no endpoint too, so an anonymous caller
    // can't tell which routes exist.
    [Fact]
    public async Task UnknownRouteIsProblemDetailsAnd401WhenAnonymous()
    {
        using var response = await GetAsync("/api/v1/does-not-exist");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task UnhandledErrorHidesExceptionDetails()
    {
        using var response = await GetAsync(AppFactory.ThrowPath);
        var body = await response.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("traceId", body, StringComparison.Ordinal);
        Assert.DoesNotContain(AppFactory.ExceptionMarker, body, StringComparison.Ordinal);
        Assert.DoesNotContain("InvalidOperationException", body, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", body, StringComparison.Ordinal);
    }
}
