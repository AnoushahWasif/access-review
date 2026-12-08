using AccessReview.Core.GitHub;
using AccessReview.Core.People;
using AccessReview.Core.Systems;

namespace AccessReview.Core.Campaigns;

/// <summary>The names stored in <c>campaign_items.hints</c>.</summary>
public static class Hint
{
    public const string Leaver = "leaver";
    public const string Unlinked = "unlinked";
    public const string Dormant = "dormant";
    public const string Privileged = "privileged";
    public const string OutsideCollaborator = "outside_collaborator";
    public const string RareForTeam = "rare_for_team";
}

/// <summary>The person behind an account, as the hints need them.</summary>
public sealed record HintPerson(string Status, DateOnly? EndedOn, string? Department);

/// <summary>One grant, as the hints need it. <see cref="Person"/> is null for an unlinked account.</summary>
public sealed record HintGrant(
    string SystemKind, Guid EntitlementId, string EntitlementKey, bool Privileged, DateTimeOffset? LastLoginAt,
    HintPerson? Person);

/// <summary>The hints for one item, with the reason for each, keyed by hint name.</summary>
public sealed record ItemHints(IReadOnlyList<string> Hints, IReadOnlyDictionary<string, object> Details);

/// <summary>
/// Rules, not a model (decision 12): each hint has a reason a reviewer can check for themselves.
/// Hints are shown to reviewers and never decide anything.
/// </summary>
public sealed class RiskHints
{
    public static readonly TimeSpan DormantAfter = TimeSpan.FromDays(90);

    /// <summary>Below this, one person is already 20% or more, so "rare" would say nothing.</summary>
    public const int SmallestDepartment = 5;

    private readonly IReadOnlyDictionary<string, int> _departmentSizes;
    private readonly IReadOnlyDictionary<(string Department, Guid EntitlementId), int> _holders;
    private readonly DateTimeOffset _now;

    /// <param name="departmentSizes">Active people per department.</param>
    /// <param name="holders">Active people per department holding each entitlement, counting each person once.</param>
    /// <param name="now">The snapshot time.</param>
    public RiskHints(
        IReadOnlyDictionary<string, int> departmentSizes,
        IReadOnlyDictionary<(string Department, Guid EntitlementId), int> holders,
        DateTimeOffset now)
    {
        _departmentSizes = departmentSizes;
        _holders = holders;
        _now = now;
    }

    public ItemHints For(HintGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        var hints = new List<string>();
        var details = new Dictionary<string, object>(StringComparer.Ordinal);
        var person = grant.Person;
        var today = DateOnly.FromDateTime(_now.UtcDateTime);

        if (person is null)
        {
            hints.Add(Hint.Unlinked);
        }
        else if (person.Status == PersonStatus.Left || person.EndedOn < today)
        {
            hints.Add(Hint.Leaver);
            details[Hint.Leaver] = new { status = person.Status, endedOn = person.EndedOn };
        }

        // Only systems that report a last login can be dormant; GitHub's member API doesn't.
        if (grant.LastLoginAt is { } lastLogin && _now - lastLogin > DormantAfter)
        {
            hints.Add(Hint.Dormant);
            details[Hint.Dormant] = new { lastLoginAt = lastLogin, days = (int)(_now - lastLogin).TotalDays };
        }

        if (grant.Privileged)
        {
            hints.Add(Hint.Privileged);
        }

        if (grant.SystemKind == ConnectedSystem.GitHub && grant.EntitlementKey == GitHubGrants.OutsideCollaborator)
        {
            hints.Add(Hint.OutsideCollaborator);
        }

        // Leavers aren't counted in their department, so "rare" is only worked out for active people.
        if (person is { Status: PersonStatus.Active, Department: { } department }
            && _departmentSizes.TryGetValue(department, out var size)
            && size >= SmallestDepartment)
        {
            var holders = _holders.GetValueOrDefault((department, grant.EntitlementId));
            // Fewer than 20%, in whole numbers: exactly 20% isn't rare.
            if (holders * 5 < size)
            {
                hints.Add(Hint.RareForTeam);
                details[Hint.RareForTeam] = new { department, holders, size };
            }
        }

        return new ItemHints(hints, details);
    }
}
