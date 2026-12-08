namespace AccessReview.Core.Campaigns;

/// <summary>One review round over some systems (C1).</summary>
public sealed class Campaign
{
    public const string Draft = "draft";
    public const string Active = "active";
    public const string Closed = "closed";

    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required string Name { get; set; }
    public string Status { get; set; } = Draft;
    public required DateOnly DueOn { get; set; }
    public required Guid CreatedBy { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public Guid? ClosedBy { get; set; }
    public string? CloseReason { get; set; }
    public required Guid[] SystemIds { get; init; }
    public string SnapshotStatus { get; set; } = Snapshot.Pending;
    public DateTimeOffset? SnapshotAt { get; set; }

    /// <summary>JSON array of why the snapshot was refused; empty unless it failed.</summary>
    public string SnapshotProblems { get; set; } = "[]";
}

public static class Snapshot
{
    public const string Pending = "pending";
    public const string Ready = "ready";
    public const string Failed = "failed";
}

/// <summary>Which sync of a system a campaign's items were copied from.</summary>
public sealed class CampaignSystem
{
    public required Guid CampaignId { get; init; }
    public required Guid SystemId { get; init; }
    public required Guid SnapshotSyncId { get; init; }
}

/// <summary>One grant inside a campaign: a copy of what the reviewer sees (decision 7), plus the decision.</summary>
public sealed class CampaignItem
{
    public const string Keep = "keep";
    public const string Revoke = "revoke";
    public const string NotReviewed = "not_reviewed";

    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid CampaignId { get; init; }
    public required Guid GrantId { get; init; }
    public required string SystemName { get; init; }
    public required string AccountLogin { get; init; }
    public required string AccountExternalId { get; init; }
    public Guid? PersonId { get; init; }
    public string? PersonDisplayName { get; init; }
    public string? PersonEmail { get; init; }
    public string? PersonDepartment { get; init; }
    public string? PersonStatus { get; init; }
    public required string EntitlementKey { get; init; }
    public required string EntitlementDisplayName { get; init; }
    public required bool Privileged { get; init; }
    public string[] Hints { get; init; } = [];
    public string HintDetails { get; init; } = "{}";
    public required Guid ReviewerUserId { get; set; }
    public string? Decision { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public Guid? DecidedBy { get; set; }

    /// <summary>Postgres <c>xmin</c>: it changes on every update, so it's the item's ETag (SR12).</summary>
    public uint Version { get; private set; }
}
