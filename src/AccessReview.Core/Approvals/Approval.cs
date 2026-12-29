namespace AccessReview.Core.Approvals;

/// <summary>A sensitive action one Admin asked for and another has to approve (#3).</summary>
public sealed class Approval
{
    public const string CampaignClose = "campaign_close";
    public const string ItemReassign = "item_reassign";
    public const string ReviewerReassign = "reviewer_reassign";
    public const string UserInvite = "user_invite";
    public const string UserChange = "user_change";

    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Withdrawn = "withdrawn";
    public const string Expired = "expired";

    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required string Kind { get; init; }
    public Guid? CampaignId { get; init; }
    public Guid? TargetId { get; init; }

    /// <summary>An <see cref="ApprovalDetails"/> as JSON.</summary>
    public required string Details { get; init; }

    public string? Reason { get; init; }
    public required Guid RequestedBy { get; init; }
    public required DateTimeOffset RequestedAt { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public string Status { get; set; } = Pending;
    public Guid? DecidedBy { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
}

/// <summary>What was asked for. Each kind fills in the fields it needs.</summary>
/// <param name="Items">How many open items it covered when it was asked for.</param>
/// <param name="From">The reviewer items move away from.</param>
/// <param name="To">The reviewer items move to.</param>
/// <param name="Email">The address to invite.</param>
/// <param name="Role">The role to invite with or change to.</param>
/// <param name="Disabled">For a user change: disable (true), enable (false) or leave alone (null).</param>
/// <param name="FromRole">The user's role when it was asked for. If it has changed since, the request is stale.</param>
/// <param name="FromDisabled">Whether the user was disabled when it was asked for.</param>
public sealed record ApprovalDetails(
    int? Items = null, Guid? From = null, Guid? To = null, string? Email = null, string? Role = null,
    bool? Disabled = null, string? FromRole = null, bool? FromDisabled = null);
