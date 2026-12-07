namespace AccessReview.Core.GitHub;

/// <summary>A GitHub user as the org listings return them. Ids are stable; logins can change.</summary>
public sealed record GitHubUser(long Id, string Login);

public sealed record GitHubTeam(long Id, string Slug, string Name);

public sealed record GitHubAccount(long Id, string Login);

public sealed record GitHubInstallation(long Id, GitHubAccount Account);

/// <summary>
/// Everything a sync needs from one organisation, fetched completely before it's returned
/// (SR13): owners, members, outside collaborators, and each team's members.
/// </summary>
public sealed record OrgSnapshot(
    string Org,
    IReadOnlyList<GitHubUser> Owners,
    IReadOnlyList<GitHubUser> Members,
    IReadOnlyList<GitHubUser> OutsideCollaborators,
    IReadOnlyDictionary<GitHubTeam, IReadOnlyList<GitHubUser>> Teams);

public sealed class GitHubOrganisation(GitHubClient github)
{
    /// <summary>
    /// Fetches the installation's organisation. Any failure on any page throws, so a caller can
    /// never mark grants removed from a half-read organisation.
    /// </summary>
    public async Task<OrgSnapshot> FetchAsync(long installationId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(github);
        var installation = await github.AppGetAsync<GitHubInstallation>($"app/installations/{installationId}", cancellationToken);
        var org = Uri.EscapeDataString(installation.Account.Login);

        var owners = await AllAsync(github.ListAsync<GitHubUser>(installationId, $"orgs/{org}/members?role=admin", cancellationToken));
        var members = await AllAsync(github.ListAsync<GitHubUser>(installationId, $"orgs/{org}/members?role=member", cancellationToken));
        var outside = await AllAsync(github.ListAsync<GitHubUser>(installationId, $"orgs/{org}/outside_collaborators", cancellationToken));
        var teams = new Dictionary<GitHubTeam, IReadOnlyList<GitHubUser>>();
        foreach (var team in await AllAsync(github.ListAsync<GitHubTeam>(installationId, $"orgs/{org}/teams", cancellationToken)))
        {
            teams[team] = await AllAsync(github.ListAsync<GitHubUser>(
                installationId, $"orgs/{org}/teams/{Uri.EscapeDataString(team.Slug)}/members?role=all", cancellationToken));
        }
        return new OrgSnapshot(installation.Account.Login, owners, members, outside, teams);
    }

    private static async Task<IReadOnlyList<T>> AllAsync<T>(IAsyncEnumerable<T> items)
    {
        var list = new List<T>();
        await foreach (var item in items)
        {
            list.Add(item);
        }
        return list;
    }
}
