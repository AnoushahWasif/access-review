using System.Net;
using AccessReview.Core.GitHub;
using AccessReview.Tests.Auth;

namespace AccessReview.Tests.GitHub;

public sealed class GitHubClientTests
{
    private const string Members = "/orgs/acme/members";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestClock _clock = new();

    internal sealed record Member(string Login, long Id);

    private static string Page(int from, int count) =>
        "[" + string.Join(",", Enumerable.Range(from, count).Select(i => $$"""{"login":"user-{{i}}","id":{{i}}}""")) + "]";

    private static string Link(int page) => $"<{FakeGitHub.BaseUrl}orgs/acme/members?per_page=100&page={page}>; rel=\"next\", <{FakeGitHub.BaseUrl}orgs/acme/members?per_page=100&page=3>; rel=\"last\"";

    private static async Task<List<T>> AllAsync<T>(IAsyncEnumerable<T> items)
    {
        var list = new List<T>();
        await foreach (var item in items)
        {
            list.Add(item);
        }
        return list;
    }

    [Fact]
    public async Task AListingFollowsNextLinksAcrossPages()
    {
        using var github = new FakeGitHub().WithToken(_clock.GetUtcNow())
            .On("GET", $"{Members}?per_page=100", HttpStatusCode.OK, Page(1, 100), ("Link", Link(2)))
            .On("GET", $"{Members}?per_page=100&page=2", HttpStatusCode.OK, Page(101, 100), ("Link", Link(3)))
            .On("GET", $"{Members}?per_page=100&page=3", HttpStatusCode.OK, Page(201, 5));
        using var client = github.Client(_clock);

        var members = await AllAsync(client.ListAsync<Member>(FakeGitHub.Installation, "orgs/acme/members", Ct));

        Assert.Equal(205, members.Count);
        Assert.Equal(new Member("user-205", 205), members[^1]);
    }

    [Fact]
    public async Task EveryRequestCarriesGitHubsHeadersAndTheInstallationToken()
    {
        using var github = new FakeGitHub().WithToken(_clock.GetUtcNow())
            .On("GET", $"{Members}?per_page=100", HttpStatusCode.OK, Page(1, 1));
        using var client = github.Client(_clock);

        await AllAsync(client.ListAsync<Member>(FakeGitHub.Installation, "orgs/acme/members", Ct));

        var tokenRequest = github.Requests[0];
        var listRequest = github.Requests[1];
        Assert.StartsWith("Bearer ey", tokenRequest.Authorization, StringComparison.Ordinal);
        Assert.Equal("Bearer installation-token-1", listRequest.Authorization);
        Assert.All(github.Requests, r =>
        {
            Assert.Equal("application/vnd.github+json", r.Accept);
            Assert.Equal(GitHubClient.ApiVersion, r.ApiVersion);
            Assert.Equal("access-review", r.UserAgent);
        });
    }

    [Fact]
    public async Task TheTokenIsReusedUntilFiveMinutesBeforeItExpires()
    {
        using var github = new FakeGitHub().WithToken(_clock.GetUtcNow())
            .WithToken(_clock.GetUtcNow().AddMinutes(55), "installation-token-2");
        using var client = github.Client(_clock);

        var first = await client.InstallationTokenAsync(FakeGitHub.Installation, Ct);
        _clock.Advance(TimeSpan.FromMinutes(54));
        var stillFirst = await client.InstallationTokenAsync(FakeGitHub.Installation, Ct);
        _clock.Advance(TimeSpan.FromMinutes(2));
        var second = await client.InstallationTokenAsync(FakeGitHub.Installation, Ct);

        Assert.Equal(("installation-token-1", "installation-token-1", "installation-token-2"), (first, stillFirst, second));
        Assert.Equal(2, github.Count("POST", "/app/installations"));
    }

    [Fact]
    public async Task AnInstallationWithWriteAccessIsRefused()
    {
        using var github = new FakeGitHub().WithToken(_clock.GetUtcNow(), permissions: """{"members":"read","contents":"write"}""");
        using var client = github.Client(_clock);

        var error = await Assert.ThrowsAsync<GitHubException>(() => client.InstallationTokenAsync(FakeGitHub.Installation, Ct));

        Assert.Contains("contents", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("installation-token-1", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANextLinkToAnotherHostIsNotFollowed()
    {
        using var github = new FakeGitHub().WithToken(_clock.GetUtcNow())
            .On("GET", $"{Members}?per_page=100", HttpStatusCode.OK, Page(1, 1),
                ("Link", "<https://evil.example.test/steal?page=2>; rel=\"next\""));
        using var client = github.Client(_clock);

        await Assert.ThrowsAsync<GitHubException>(() => AllAsync(client.ListAsync<Member>(FakeGitHub.Installation, "orgs/acme/members", Ct)));

        Assert.DoesNotContain(github.Requests, r => r.PathAndQuery.StartsWith("/steal", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AListingThatNeverEndsStopsAtThePageCap()
    {
        // Every page points at itself: a loop GitHub would never send, but the guard has to hold.
        using var github = new FakeGitHub().WithToken(_clock.GetUtcNow())
            .On("GET", $"{Members}?per_page=100", HttpStatusCode.OK, Page(1, 1),
                ("Link", $"<{FakeGitHub.BaseUrl}orgs/acme/members?per_page=100>; rel=\"next\""));
        using var client = github.Client(_clock);

        var error = await Assert.ThrowsAsync<GitHubException>(() => AllAsync(client.ListAsync<Member>(FakeGitHub.Installation, "orgs/acme/members", Ct)));

        Assert.Contains("more than 100 pages", error.Message, StringComparison.Ordinal);
        Assert.Equal(GitHubClient.MaxPages, github.Count("GET", Members));
    }

    [Fact]
    public async Task AFailedCallNamesThePathButNeverTheToken()
    {
        using var github = new FakeGitHub().WithToken(_clock.GetUtcNow());
        using var client = github.Client(_clock);

        var error = await Assert.ThrowsAsync<GitHubException>(() => client.GetAsync<Member>(FakeGitHub.Installation, "orgs/nope", Ct));

        Assert.Equal(HttpStatusCode.NotFound, error.Status);
        Assert.Contains("/orgs/nope", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("installation-token", error.ToString(), StringComparison.Ordinal);
    }
}
