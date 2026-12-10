using AccessReview.Core.People;

namespace AccessReview.Core.Campaigns;

/// <summary>A person as the reviewer rule needs them: who they report to and which login is theirs.</summary>
public sealed record ReviewerPerson(Guid Id, Guid? UserId, Guid? ManagerId, string Status);

/// <summary>
/// Picks who reviews a grant (C1): the person's manager, then the system owner, then an Admin.
/// A reviewer needs an enabled login that isn't an Auditor, and is never the person whose access it is (SR6).
/// </summary>
public sealed class ReviewerRule
{
    private readonly IReadOnlyDictionary<Guid, ReviewerPerson> _people;
    private readonly IReadOnlySet<Guid> _enabledUsers;
    private readonly IReadOnlyList<Guid> _admins;

    /// <param name="people">Everyone in the HR data, by id.</param>
    /// <param name="enabledUsers">Logins that may review: not disabled, and not Auditors.</param>
    /// <param name="admins">Enabled Admins, in the order to try them.</param>
    public ReviewerRule(
        IReadOnlyDictionary<Guid, ReviewerPerson> people, IReadOnlySet<Guid> enabledUsers, IReadOnlyList<Guid> admins)
    {
        _people = people;
        _enabledUsers = enabledUsers;
        _admins = admins;
    }

    /// <summary>The reviewer for a grant held by <paramref name="personId"/> (null when unlinked), or null if nobody qualifies.</summary>
    public Guid? For(Guid? personId, Guid? systemOwnerUserId)
    {
        var person = personId is { } id ? _people.GetValueOrDefault(id) : null;
        var own = person?.UserId;

        if (person?.ManagerId is { } managerId
            && _people.GetValueOrDefault(managerId) is { Status: PersonStatus.Active, UserId: { } manager }
            && Allowed(manager, own))
        {
            return manager;
        }
        if (systemOwnerUserId is { } owner && Allowed(owner, own))
        {
            return owner;
        }
        foreach (var admin in _admins)
        {
            if (Allowed(admin, own))
            {
                return admin;
            }
        }
        return null;
    }

    /// <summary>Whether <paramref name="reviewer"/> may review a grant of the person whose login is <paramref name="personUserId"/>.</summary>
    public bool Allowed(Guid reviewer, Guid? personUserId) =>
        _enabledUsers.Contains(reviewer) && reviewer != personUserId;
}
