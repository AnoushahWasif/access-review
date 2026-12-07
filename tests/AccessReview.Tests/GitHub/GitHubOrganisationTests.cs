using System.Net;
using System.Text.Json;
using AccessReview.Core.GitHub;
using AccessReview.Tests.Auth;

namespace AccessReview.Tests.GitHub;

public sealed class GitHubOrganisationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestClock _clock = new();

    /// <summary>A small synthetic organisation in the shapes GitHub's REST API documents.</summary>
    private FakeGitHub Acme(bool lastPageFails = false) => new FakeGitHub().WithToken(_clock.GetUtcNow())
        .On("GET", $"/app/installations/{FakeGitHub.Installation}", HttpStatusCode.OK,
            """{"id":42,"account":{"login":"acme","id":900,"type":"Organization"}}""")
        .On("GET", "/orgs/acme/members?role=admin&per_page=100", HttpStatusCode.OK, """[{"login":"owner-1","id":1,"type":"User"}]""")
        .On("GET", "/orgs/acme/members?role=member&per_page=100", HttpStatusCode.OK,
            """[{"login":"dev-2","id":2,"type":"User"},{"login":"<script>alert(1)</script>","id":3,"type":"User"}]""")
        .On("GET", "/orgs/acme/outside_collaborators?per_page=100", HttpStatusCode.OK, """[{"login":"contractor-4","id":4,"type":"User"}]""")
        .On("GET", "/orgs/acme/teams?per_page=100", HttpStatusCode.OK,
            """[{"id":10,"slug":"platform","name":"Platform"},{"id":11,"slug":"billing-admins","name":"=HYPERLINK(\"x\")"}]""")
        .On("GET", "/orgs/acme/teams/platform/members?role=all&per_page=100", HttpStatusCode.OK,
            """[{"login":"owner-1","id":1},{"login":"dev-2","id":2}]""")
        .On("GET", "/orgs/acme/teams/billing-admins/members?role=all&per_page=100",
            lastPageFails ? HttpStatusCode.Forbidden : HttpStatusCode.OK, lastPageFails ? "{}" : """[{"login":"dev-2","id":2}]""");

    [Fact]
    public async Task TheWholeOrganisationComesBackKeyedByIds()
    {
        using var github = Acme();
        using var client = github.Client(_clock);

        var org = await new GitHubOrganisation(client).FetchAsync(FakeGitHub.Installation, Ct);

        Assert.Equal("acme", org.Org);
        Assert.Equal(1, Assert.Single(org.Owners).Id);
        Assert.Equal(2, org.Members.Count);
        Assert.Equal("contractor-4", Assert.Single(org.OutsideCollaborators).Login);
        Assert.Equal(2, org.Teams.Count);
        var billing = org.Teams.Keys.Single(t => t.Slug == "billing-admins");
        Assert.Equal(2, Assert.Single(org.Teams[billing]).Id);
    }

    [Fact]
    public async Task TheInstallationIsLookedUpAsTheAppAndTheRestAsTheInstallation()
    {
        using var github = Acme();
        using var client = github.Client(_clock);

        await new GitHubOrganisation(client).FetchAsync(FakeGitHub.Installation, Ct);

        var lookup = github.Requests.Single(r => r.PathAndQuery == $"/app/installations/{FakeGitHub.Installation}");
        Assert.StartsWith("Bearer ey", lookup.Authorization, StringComparison.Ordinal);
        Assert.All(github.Requests.Where(r => r.PathAndQuery.StartsWith("/orgs/", StringComparison.Ordinal)),
            r => Assert.Equal("Bearer installation-token-1", r.Authorization));
    }

    [Fact]
    public async Task HostileNamesStayAsPlainText()
    {
        using var github = Acme();
        using var client = github.Client(_clock);

        var org = await new GitHubOrganisation(client).FetchAsync(FakeGitHub.Installation, Ct);

        Assert.Contains(org.Members, m => m.Login == "<script>alert(1)</script>");
        Assert.Contains(org.Teams.Keys, t => t.Name == "=HYPERLINK(\"x\")");
    }

    [Fact]
    public async Task AFailureOnAnyPageFailsTheWholeFetch()
    {
        using var github = Acme(lastPageFails: true);
        using var client = github.Client(_clock);

        // The last listing fails after everything else succeeded: no partial snapshot comes back.
        await Assert.ThrowsAsync<GitHubException>(() => new GitHubOrganisation(client).FetchAsync(FakeGitHub.Installation, Ct));
    }

    [Fact]
    public void TheAppManifestAsksForReadOnlyAccessAndNoWebhook()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AccessReview.slnx")))
        {
            root = root.Parent;
        }
        Assert.NotNull(root);
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root.FullName, "docs", "github-app-manifest.json")));
        var m = manifest.RootElement;

        var permissions = m.GetProperty("default_permissions").EnumerateObject().ToList();
        Assert.NotEmpty(permissions);
        Assert.All(permissions, p => Assert.Equal("read", p.Value.GetString()));
        Assert.Empty(m.GetProperty("default_events").EnumerateArray());
        Assert.False(m.GetProperty("hook_attributes").GetProperty("active").GetBoolean());
        Assert.False(m.GetProperty("public").GetBoolean());
    }
}
