namespace AccessReview.Core.Remediations;

/// <summary>The follow-up for one revoke decision (C5, R1). Only a sync can verify it (R2).</summary>
public sealed class Remediation
{
    public const string Open = "open";
    public const string MarkedDone = "marked_done";
    public const string Verified = "verified";

    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid CampaignItemId { get; init; }
    public required Guid GrantId { get; init; }
    public string Status { get; set; } = Open;
    /// <summary>The system owner at close time; an Admin can hand it to someone else (#103).</summary>
    public Guid? OwnerUserId { get; set; }
    public required DateOnly DueOn { get; init; }
    public DateTimeOffset? MarkedDoneAt { get; set; }
    public DateTimeOffset? VerifiedAt { get; set; }
    public Guid? VerifiedBySyncId { get; set; }
    public int TimesReopened { get; set; }
}
