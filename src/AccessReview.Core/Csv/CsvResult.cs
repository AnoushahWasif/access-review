namespace AccessReview.Core.Csv;

/// <summary>One thing wrong with an uploaded file. Row 1 is the header, as in a spreadsheet.</summary>
public sealed record CsvProblem(int Row, string? Column, string Reason);

/// <summary>A data row's values, keyed by the required column names as the caller spelled them.</summary>
public sealed record CsvRow(int Row, IReadOnlyDictionary<string, string> Values)
{
    public string this[string column] => Values[column];
}

/// <param name="Problems">At most <see cref="CsvReader.MaxProblems"/>; <paramref name="MoreProblems"/> says if there were others.</param>
public sealed record CsvResult(IReadOnlyList<CsvRow> Rows, IReadOnlyList<CsvProblem> Problems, bool MoreProblems)
{
    public bool Ok => Problems.Count == 0;
}
