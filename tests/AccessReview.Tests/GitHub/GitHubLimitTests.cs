using System.Net;
using AccessReview.Core.GitHub;
using AccessReview.Tests.Auth;

namespace AccessReview.Tests.GitHub;

/// <summary>Threat D2, SR13. Waits are recorded instead of slept, so these run in milliseconds.</summary>
public sealed class GitHubLimitTests : IDisposable
{
    private const string Org = "/orgs/acme";
    private const string Ok = """{"login":"acme","id":1}""";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestClock _clock = new();
    private readonly FakeGitHub _github = new();
    private readonly List<TimeSpan> _waits = [];

    internal sealed record Organisation(string Login, long Id);

    public GitHubLimitTests() => _github.WithToken(_clock.GetUtcNow());

    public void Dispose() => _github.Dispose();

    private GitHubClient Client()
    {
        var client = _github.Client(_clock);
        client.Delay = (wait, _) =>
        {
            _waits.Add(wait);
            return Task.CompletedTask;
        };
        return client;
    }

    private async Task<Organisation> GetOrgAsync()
    {
        using var client = Client();
        return await client.GetAsync<Organisation>(FakeGitHub.Installation, "orgs/acme", Ct);
    }

    [Fact]
    public async Task ASecondaryLimitWaitsForRetryAfter()
    {
        _github.On("GET", Org, HttpStatusCode.Forbidden, """{"message":"You have exceeded a secondary rate limit."}""", ("Retry-After", "30"))
            .On("GET", Org, HttpStatusCode.OK, Ok);

        Assert.Equal("acme", (await GetOrgAsync()).Login);
        Assert.Equal(TimeSpan.FromSeconds(30), Assert.Single(_waits));
    }

    [Fact]
    public async Task ThePrimaryLimitWaitsUntilTheReset()
    {
        var reset = _clock.GetUtcNow().AddMinutes(2).ToUnixTimeSeconds();
        _github.On("GET", Org, HttpStatusCode.Forbidden, """{"message":"API rate limit exceeded"}""",
                ("x-ratelimit-remaining", "0"), ("x-ratelimit-reset", reset.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .On("GET", Org, HttpStatusCode.OK, Ok);

        await GetOrgAsync();

        var wait = Assert.Single(_waits);
        Assert.InRange(wait, TimeSpan.FromSeconds(119), TimeSpan.FromSeconds(122));
    }

    [Fact]
    public async Task AResetTooFarAwayFailsCleanlyWithoutWaiting()
    {
        var reset = _clock.GetUtcNow().AddMinutes(40).ToUnixTimeSeconds();
        _github.On("GET", Org, HttpStatusCode.Forbidden, "{}",
            ("x-ratelimit-remaining", "0"), ("x-ratelimit-reset", reset.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        var error = await Assert.ThrowsAsync<GitHubException>(GetOrgAsync);

        Assert.Empty(_waits);
        Assert.Contains("Rate limited until", error.Message, StringComparison.Ordinal);
        Assert.Contains("changed nothing", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "{}")]
    [InlineData(HttpStatusCode.Forbidden, """{"message":"You have exceeded a secondary rate limit. Please wait a few minutes."}""")]
    public async Task ASecondaryLimitWithoutRetryAfterWaitsAMinute(HttpStatusCode status, string body)
    {
        _github.On("GET", Org, status, body).On("GET", Org, HttpStatusCode.OK, Ok);

        await GetOrgAsync();

        Assert.Equal(GitHubClient.SecondaryLimitWait, Assert.Single(_waits));
    }

    [Fact]
    public async Task APlainForbiddenIsNotRetried()
    {
        _github.On("GET", Org, HttpStatusCode.Forbidden, """{"message":"Resource not accessible by integration"}""");

        var error = await Assert.ThrowsAsync<GitHubException>(GetOrgAsync);

        Assert.Equal(HttpStatusCode.Forbidden, error.Status);
        Assert.Empty(_waits);
        Assert.Equal(1, _github.Count("GET", Org));
    }

    [Fact]
    public async Task ServerErrorsBackOffTwoFourEight()
    {
        _github.On("GET", Org, HttpStatusCode.BadGateway)
            .On("GET", Org, HttpStatusCode.ServiceUnavailable)
            .On("GET", Org, HttpStatusCode.ServiceUnavailable)
            .On("GET", Org, HttpStatusCode.OK, Ok);

        await GetOrgAsync();

        TimeSpan[] expected = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8)];
        Assert.Equal(expected, _waits);
    }

    [Fact]
    public async Task ServerErrorsStopAfterFourTries()
    {
        _github.On("GET", Org, HttpStatusCode.ServiceUnavailable);

        var error = await Assert.ThrowsAsync<GitHubException>(GetOrgAsync);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.Status);
        Assert.Equal(GitHubClient.MaxAttempts, _github.Count("GET", Org));
    }

    [Fact]
    public async Task ADroppedConnectionIsRetried()
    {
        _github.Unreachable("GET", Org).On("GET", Org, HttpStatusCode.OK, Ok);

        Assert.Equal("acme", (await GetOrgAsync()).Login);
        Assert.Equal(TimeSpan.FromSeconds(2), Assert.Single(_waits));
    }

    [Fact]
    public async Task ABadKeyExplainsWhatToCheck()
    {
        using var github = new FakeGitHub()
            .On("POST", $"/app/installations/{FakeGitHub.Installation}/access_tokens", HttpStatusCode.Unauthorized,
                """{"message":"A JSON web token could not be decoded"}""");
        using var client = github.Client(_clock);

        var error = await Assert.ThrowsAsync<GitHubException>(() => client.InstallationTokenAsync(FakeGitHub.Installation, Ct));

        Assert.Contains("GitHub:AppId", error.Message, StringComparison.Ordinal);
        Assert.Contains("clock", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUninstalledAppSaysSo()
    {
        using var github = new FakeGitHub()
            .On("POST", $"/app/installations/{FakeGitHub.Installation}/access_tokens", HttpStatusCode.NotFound);
        using var client = github.Client(_clock);

        var error = await Assert.ThrowsAsync<GitHubException>(() => client.InstallationTokenAsync(FakeGitHub.Installation, Ct));

        Assert.Contains("isn't installed", error.Message, StringComparison.Ordinal);
    }
}
