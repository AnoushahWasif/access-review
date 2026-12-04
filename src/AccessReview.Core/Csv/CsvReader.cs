using System.Globalization;
using System.Text;

namespace AccessReview.Core.Csv;

/// <summary>Reads an uploaded CSV with the limits of SR8, collecting every problem instead of stopping at the first.</summary>
public static class CsvReader
{
    public const int MaxRows = 50_000;
    public const int MaxProblems = 100;

    /// <summary>
    /// A hard cap that keeps one enormous cell from filling memory. Importers apply their own,
    /// smaller per-column limits on top.
    /// </summary>
    public const int MaxFieldLength = 1_000;

    // Strict: invalid bytes throw instead of becoming U+FFFD, so a Latin-1 export is rejected
    // with a reason rather than imported with garbled names.
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static CsvResult Read(Stream input, IReadOnlyList<string> requiredColumns)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(requiredColumns);
        var problems = new Problems();
        var rows = new List<CsvRow>();

        // No byte-order-mark detection: it would quietly accept UTF-16 and UTF-32 files.
        using var text = new StreamReader(input, StrictUtf8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        try
        {
            if (text.Peek() == '﻿')
            {
                text.Read();
            }

            Dictionary<string, int>? columns = null;
            var headerWidth = 0;
            var dataRows = 0;
            foreach (var record in CsvRecords.Read(text, MaxFieldLength))
            {
                if (record.SyntaxError is not null)
                {
                    problems.Add(record.Row, null, record.SyntaxError);
                    break;
                }
                if (record.IsBlank)
                {
                    continue;
                }
                if (columns is null)
                {
                    columns = Header(record, requiredColumns, problems);
                    headerWidth = record.Fields.Count;
                    if (columns is null)
                    {
                        break;
                    }
                    continue;
                }
                if (++dataRows > MaxRows)
                {
                    problems.Add(record.Row, null, $"More than {MaxRows.ToString("N0", CultureInfo.InvariantCulture)} rows. Split the file.");
                    break;
                }
                if (Row(record, columns, headerWidth, problems) is { } row)
                {
                    rows.Add(row);
                }
            }

            if (columns is null && problems.Count == 0)
            {
                problems.Add(1, null, "The file is empty. It needs a header row.");
            }
        }
        catch (DecoderFallbackException)
        {
            // Row 0: the whole file. The decoder reads ahead, so the row it failed on isn't exact.
            problems.Add(0, null, "The file isn't UTF-8. Export it again as \"CSV UTF-8\".");
        }

        return problems.Count == 0
            ? new CsvResult(rows, [], false)
            : new CsvResult([], problems.List, problems.More);
    }

    private static Dictionary<string, int>? Header(CsvRecord header, IReadOnlyList<string> required, Problems problems)
    {
        var positions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < header.Fields.Count; i++)
        {
            var name = header.Fields[i].Trim();
            if (name.Length > 0 && !positions.TryAdd(name, i))
            {
                problems.Add(header.Row, name, "This column appears twice.");
            }
        }
        foreach (var column in required.Where(c => !positions.ContainsKey(c)))
        {
            problems.Add(header.Row, column, "Required column is missing.");
        }
        if (problems.Count > 0)
        {
            return null;
        }
        return required.ToDictionary(c => c, c => positions[c], StringComparer.Ordinal);
    }

    private static CsvRow? Row(CsvRecord record, Dictionary<string, int> columns, int headerWidth, Problems problems)
    {
        // More fields than the header usually means an unquoted comma, which shifts every
        // column after it; reading on would put the wrong values in the wrong places.
        if (record.Fields.Count != headerWidth)
        {
            problems.Add(record.Row, null, $"Has {record.Fields.Count} fields; the header has {headerWidth}. A comma inside a value needs quotes around the value.");
            return null;
        }
        var ok = true;
        foreach (var (column, index) in columns)
        {
            if (record.TooLong.Contains(index))
            {
                problems.Add(record.Row, column, $"Longer than {MaxFieldLength.ToString("N0", CultureInfo.InvariantCulture)} characters.");
                ok = false;
            }
        }
        return ok ? new CsvRow(record.Row, columns.ToDictionary(c => c.Key, c => record.Fields[c.Value], StringComparer.Ordinal)) : null;
    }

    private sealed class Problems
    {
        public List<CsvProblem> List { get; } = [];

        public bool More { get; private set; }

        public int Count => List.Count;

        public void Add(int row, string? column, string reason)
        {
            if (List.Count < MaxProblems)
            {
                List.Add(new CsvProblem(row, column, reason));
            }
            else
            {
                More = true;
            }
        }
    }
}
