using System.Net;
using System.Text.Json;

namespace AccessReview.Tests.GitHub;

/// <summary>Builds a synthetic organisation "acme" on a <see cref="FakeGitHub"/>, in GitHub's documented shapes.</summary>
internal sealed class OrgFixture
{
    public List<(long Id, string Login)> Owners { get; } = [];
    public List<(long Id, string Login)> Members { get; } = [];
    public List<(long Id, string Login)> Outside { get; } = [];
    public List<(string Slug, string Name, List<(long Id, string Login)> Members)> Teams { get; } = [];

    /// <summary>When set, the last team's member listing fails, after everything else has been read.</summary>
    public bool LastPageFails { get; set; }

    public FakeGitHub Serve(DateTimeOffset now)
    {
        var github = new FakeGitHub().WithToken(now)
            .On("GET", $"/app/installations/{FakeGitHub.Installation}", HttpStatusCode.OK,
                """{"id":42,"account":{"login":"acme","id":900}}""")
            .On("GET", "/orgs/acme/members?role=admin&per_page=100", HttpStatusCode.OK, Users(Owners))
            .On("GET", "/orgs/acme/members?role=member&per_page=100", HttpStatusCode.OK, Users(Members))
            .On("GET", "/orgs/acme/outside_collaborators?per_page=100", HttpStatusCode.OK, Users(Outside))
            .On("GET", "/orgs/acme/teams?per_page=100", HttpStatusCode.OK,
                JsonSerializer.Serialize(Teams.Select((t, i) => new { id = 100 + i, slug = t.Slug, name = t.Name })));
        for (var i = 0; i < Teams.Count; i++)
        {
            var fails = LastPageFails && i == Teams.Count - 1;
            github.On("GET", $"/orgs/acme/teams/{Teams[i].Slug}/members?role=all&per_page=100",
                fails ? HttpStatusCode.Forbidden : HttpStatusCode.OK, fails ? "{}" : Users(Teams[i].Members));
        }
        return github;
    }

    private static string Users(IEnumerable<(long Id, string Login)> users) =>
        JsonSerializer.Serialize(users.Select(u => new { id = u.Id, login = u.Login, type = "User" }));
}
