namespace AccessReview.Core.Uploads;

public sealed class Upload
{
    public const string People = "people";
    public const string System = "system";

    /// <summary>The largest file accepted (SR8).</summary>
    public const int MaxBytes = 5 * 1024 * 1024;

    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required string Kind { get; init; }
    public Guid? SystemId { get; init; }
    public required string FileName { get; init; }
    public required byte[] Sha256 { get; init; }
    public required byte[] Content { get; init; }
    public bool Confirm { get; init; }
    public required Guid UploadedBy { get; init; }
    public DateTimeOffset UploadedAt { get; init; } = DateTimeOffset.UtcNow;
    public required Guid JobId { get; init; }

    /// <summary>The <see cref="ImportOutcome"/> as JSON, once the job has run.</summary>
    public string? Outcome { get; set; }
}
