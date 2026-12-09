using System.Globalization;
using System.Text;

namespace AccessReview.Core.Evidence;

/// <summary>
/// A CSV file for auditors to open in a spreadsheet. Every cell is neutralised (SR14): account
/// names and reasons come from imports and reviewers, and one starting with "=" would otherwise
/// run as a formula on the auditor's machine.
/// </summary>
public sealed class CsvTable
{
    private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);
    private readonly int _columns;
    private readonly StringBuilder _text = new();

    public CsvTable(params string[] header)
    {
        ArgumentNullException.ThrowIfNull(header);
        if (header.Length == 0)
        {
            throw new ArgumentException("A table needs at least one column.", nameof(header));
        }
        _columns = header.Length;
        Append(header);
    }

    public int Rows { get; private set; }

    public void Add(params object?[] cells)
    {
        ArgumentNullException.ThrowIfNull(cells);
        if (cells.Length != _columns)
        {
            throw new ArgumentException($"This table has {_columns} columns, not {cells.Length}.", nameof(cells));
        }
        Append(cells);
        Rows++;
    }

    /// <summary>UTF-8 with a BOM, which is how Excel knows it isn't the local code page.</summary>
    public byte[] ToBytes() => [.. Utf8WithBom.GetPreamble(), .. Utf8WithBom.GetBytes(_text.ToString())];

    public static string Format(object? value) => value switch
    {
        null => "",
        string s => s,
        DateTimeOffset t => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    /// <summary>A leading quote makes the spreadsheet show the text instead of evaluating it.</summary>
    public static string Neutralise(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r' ? "'" + value : value;
    }

    /// <summary>RFC 4180: quoted only when it has to be, with quotes doubled.</summary>
    public static string Quote(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.AsSpan().IndexOfAny(",\"\r\n") >= 0 ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : value;
    }

    private void Append(object?[] cells)
    {
        for (var i = 0; i < cells.Length; i++)
        {
            if (i > 0)
            {
                _text.Append(',');
            }
            _text.Append(Quote(Neutralise(Format(cells[i]))));
        }
        _text.Append("\r\n");
    }
}
