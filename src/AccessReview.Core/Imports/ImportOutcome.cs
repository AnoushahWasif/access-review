using AccessReview.Core.Csv;

namespace AccessReview.Core.Imports;

public static class ImportStatus
{
    /// <summary>Written to the database.</summary>
    public const string Applied = "applied";

    /// <summary>The file has problems; nothing was written.</summary>
    public const string Rejected = "rejected";

    /// <summary>Valid, but would remove more than the guard allows; nothing written until it's sent again with confirm.</summary>
    public const string NeedsConfirm = "needs_confirm";
}

/// <summary>What an import did, or why it didn't. Shown to the Admin who uploaded the file.</summary>
public sealed record ImportOutcome(
    string Status,
    IReadOnlyList<CsvProblem> Problems,
    IReadOnlyList<CsvProblem> Warnings,
    IReadOnlyDictionary<string, int> Counts,
    bool MoreProblems = false,
    string? Message = null)
{
    public static ImportOutcome Rejected(IReadOnlyList<CsvProblem> problems, bool more = false) =>
        new(ImportStatus.Rejected, problems, [], new Dictionary<string, int>(), more);
}
