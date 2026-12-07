using System.Globalization;
using AccessReview.Core.Systems;

namespace AccessReview.Core.GitHub;

/// <summary>Turns an organisation snapshot into the grants a sync applies (S4).</summary>
public static class GitHubGrants
{
    public const string Owner = "org:owner";
    public const string Member = "org:member";
    public const string OutsideCollaborator = "org:outside_collaborator";
    public const string TeamPrefix = "team:";

    public static IReadOnlyList<SyncedGrant> From(OrgSnapshot org)
    {
        ArgumentNullException.ThrowIfNull(org);
        var grants = new Dictionary<(long, string), SyncedGrant>();
        void Add(GitHubUser user, string key, string name, bool privileged) =>
            // Keyed on the numeric id: logins can be renamed, ids can't. The org listings carry
            // no email, so GitHub accounts are linked to people by hand (S6).
            grants[(user.Id, key)] = new SyncedGrant(
                user.Id.ToString(CultureInfo.InvariantCulture), user.Login, null, key, name, privileged, null);

        foreach (var user in org.Owners)
        {
            Add(user, Owner, "Organisation owner", privileged: true);
        }
        foreach (var user in org.Members)
        {
            Add(user, Member, "Organisation member", privileged: false);
        }
        foreach (var user in org.OutsideCollaborators)
        {
            Add(user, OutsideCollaborator, "Outside collaborator", privileged: false);
        }
        foreach (var (team, members) in org.Teams)
        {
            foreach (var user in members)
            {
                Add(user, TeamPrefix + team.Slug, $"Team: {team.Name}", privileged: false);
            }
        }
        return grants.Values.ToList();
    }
}
