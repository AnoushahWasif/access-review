namespace AccessReview.Core.Systems;

/// <summary>A place where access exists: a GitHub organisation or a CSV export (S4, S5).</summary>
public sealed class ConnectedSystem
{
    public const string GitHub = "github";
    public const string Csv = "csv";

    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required string Name { get; set; }
    public required string Kind { get; init; }
    public Guid? OwnerUserId { get; set; }
    public long? GithubInstallationId { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>One GitHub fetch or one CSV upload of a system (decision 11).</summary>
public sealed class SyncRun
{
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string CsvUpload = "csv_upload";
    public const string GithubFetch = "github_fetch";

    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid SystemId { get; init; }
    public required string Source { get; init; }
    public string Status { get; set; } = Running;
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinishedAt { get; set; }
    public string Counts { get; set; } = "{}";
    public string? Error { get; set; }
    public string? UploadedFileSha256 { get; init; }
}

/// <summary>A login in a system, matched on the system's stable id so a rename is the same account.</summary>
public sealed class Account
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid SystemId { get; init; }
    public required string ExternalId { get; init; }
    public required string Login { get; set; }
    public string? Email { get; set; }
    public Guid? PersonId { get; set; }
    public string? LinkSource { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }
}

public sealed class Entitlement
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid SystemId { get; init; }
    public required string Key { get; init; }
    public required string DisplayName { get; set; }
    public bool Privileged { get; set; }
}

/// <summary>One account holding one entitlement. Removed grants keep their row (decision 11).</summary>
public sealed class Grant
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid AccountId { get; init; }
    public required Guid EntitlementId { get; init; }
    public required Guid FirstSeenSyncId { get; init; }
    public required Guid LastSeenSyncId { get; set; }
    public DateTimeOffset? RemovedAt { get; set; }
    public Guid? RemovedBySyncId { get; set; }
}
