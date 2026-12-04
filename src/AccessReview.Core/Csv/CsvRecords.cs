using System.Text;

namespace AccessReview.Core.Csv;

/// <param name="TooLong">Indexes of fields that were cut at the length limit.</param>
/// <param name="SyntaxError">
/// Set on the last record read when the file breaks the format (an unclosed quote, say). Nothing
/// after it can be trusted, so reading stops there.
/// </param>
internal sealed record CsvRecord(int Row, IReadOnlyList<string> Fields, IReadOnlyList<int> TooLong, string? SyntaxError = null)
{
    public bool IsBlank => Fields is [""];
}

/// <summary>
/// Splits text into records and fields, RFC 4180 style: comma separated, fields optionally in
/// double quotes, a doubled quote inside quotes is one quote, and quoted fields may hold commas
/// and line breaks. Strict about stray quotes, because guessing what they meant could shift
/// every later column by one.
/// </summary>
internal static class CsvRecords
{
    public static IEnumerable<CsvRecord> Read(TextReader input, int maxFieldLength)
    {
        var row = 0;
        var fields = new List<string>();
        var tooLong = new List<int>();
        var field = new StringBuilder();
        var inQuotes = false;
        var wasQuoted = false;
        var afterClosingQuote = false;
        var startedRecord = false;

        void EndField()
        {
            fields.Add(field.ToString());
            field.Clear();
            wasQuoted = false;
            afterClosingQuote = false;
        }

        void Append(char c)
        {
            if (field.Length < maxFieldLength)
            {
                field.Append(c);
            }
            else if (!tooLong.Contains(fields.Count))
            {
                tooLong.Add(fields.Count);
            }
        }

        CsvRecord EndRecord()
        {
            EndField();
            var record = new CsvRecord(row, fields.ToArray(), tooLong.ToArray());
            fields.Clear();
            tooLong.Clear();
            startedRecord = false;
            return record;
        }

        int next;
        while ((next = input.Read()) != -1)
        {
            var c = (char)next;
            if (!startedRecord)
            {
                startedRecord = true;
                row++;
            }

            if (inQuotes)
            {
                if (c != '"')
                {
                    Append(c);
                }
                else if (input.Peek() == '"')
                {
                    input.Read();
                    Append('"');
                }
                else
                {
                    inQuotes = false;
                    afterClosingQuote = true;
                }
                continue;
            }

            switch (c)
            {
                case ',':
                    EndField();
                    break;
                case '\r' or '\n':
                    if (c == '\r' && input.Peek() == '\n')
                    {
                        input.Read();
                    }
                    yield return EndRecord();
                    break;
                case '"' when field.Length == 0 && !wasQuoted && !afterClosingQuote:
                    inQuotes = true;
                    wasQuoted = true;
                    break;
                case '"':
                    yield return Broken(row, "A quote inside a field that doesn't start with a quote. Put the whole field in quotes and double the quote.");
                    yield break;
                default:
                    if (afterClosingQuote)
                    {
                        yield return Broken(row, "Text after a closing quote. A quoted field must end at a comma or the end of the line.");
                        yield break;
                    }
                    Append(c);
                    break;
            }
        }

        if (inQuotes)
        {
            yield return Broken(row, "A quoted field is never closed.");
            yield break;
        }
        if (startedRecord)
        {
            yield return EndRecord();
        }
    }

    private static CsvRecord Broken(int row, string reason) => new(row, [], [], reason);
}
