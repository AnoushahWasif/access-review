namespace AccessReview.Core.Audit;

/// <summary>One row of the audit log. Only ever inserted, never edited.</summary>
public sealed class AuditEvent
{
    public long Seq { get; init; }
    public required Guid Id { get; init; }
    public required DateTimeOffset At { get; init; }
    public Guid? ActorUserId { get; init; }
    public required string Action { get; init; }
    public required string TargetType { get; init; }
    public Guid? TargetId { get; init; }

    /// <summary>A JSON object. Postgres keeps it as jsonb, which reorders keys, so hashing uses the canonical form.</summary>
    public required string Data { get; init; }

    public required byte[] PrevHash { get; init; }
    /// <summary>Set by <see cref="AuditLog"/> once every other field is final.</summary>
    public byte[] Hash { get; internal set; } = [];
}
