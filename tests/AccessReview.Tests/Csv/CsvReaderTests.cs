using System.Text;
using AccessReview.Core.Csv;

namespace AccessReview.Tests.Csv;

public sealed class CsvReaderTests
{
    private static readonly string[] Columns = ["email", "name"];

    private static CsvResult Read(string text) => Read(Encoding.UTF8.GetBytes(text));

    private static CsvResult Read(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        return CsvReader.Read(stream, Columns);
    }

    [Fact]
    public void RowsAreKeyedByColumnAndNumberedLikeASpreadsheet()
    {
        var result = Read("email,name\na@example.test,Ann\nb@example.test,Bo\n");

        int[] rows = [2, 3];
        Assert.True(result.Ok);
        Assert.Equal(rows, result.Rows.Select(r => r.Row));
        Assert.Equal(("a@example.test", "Ann"), (result.Rows[0]["email"], result.Rows[0]["name"]));
    }

    [Fact]
    public void WhatRealExportsDoIsAccepted()
    {
        // BOM, CRLF, a quoted comma, a doubled quote, a line break inside quotes, blank lines,
        // and no newline at the end.
        var text = "﻿email,name\r\n\"a@example.test\",\"Smith, Ann\"\r\n\r\nb@example.test,\"Bo \"\"B\"\" Ray\"\r\nc@example.test,\"two\r\nlines\"";

        var result = Read(text);

        string[] names = ["Smith, Ann", "Bo \"B\" Ray", "two\r\nlines"];
        // The blank line is row 3, as a spreadsheet would show it.
        int[] rows = [2, 4, 5];
        Assert.True(result.Ok, string.Join("; ", result.Problems));
        Assert.Equal(names, result.Rows.Select(r => r["name"]));
        Assert.Equal(rows, result.Rows.Select(r => r.Row));
    }

    [Fact]
    public void OldMacLineEndingsWork()
    {
        Assert.Equal(2, Read("email,name\ra@x.test,A\rb@x.test,B").Rows.Count);
    }

    [Fact]
    public void HeadersMatchIgnoringCaseSpacesOrderAndExtraColumns()
    {
        var result = Read(" Name ,department,EMAIL\nAnn,Sales,a@example.test\n");

        Assert.True(result.Ok);
        Assert.Equal(("a@example.test", "Ann"), (result.Rows[0]["email"], result.Rows[0]["name"]));
    }

    [Fact]
    public void HeaderOnlyIsAValidEmptyFile()
    {
        var result = Read("email,name\n");

        Assert.True(result.Ok);
        Assert.Empty(result.Rows);
    }

    [Theory]
    [InlineData("")]
    [InlineData("﻿")]
    [InlineData("\n\n")]
    public void AnEmptyFileIsRefused(string text)
    {
        Assert.Equal(new CsvProblem(1, null, "The file is empty. It needs a header row."), Assert.Single(Read(text).Problems));
    }

    [Fact]
    public void MissingAndDuplicateColumnsAreAllReported()
    {
        var result = Read("email,Email,department\n");

        CsvProblem[] expected =
        [
            new(1, "Email", "This column appears twice."),
            new(1, "name", "Required column is missing."),
        ];
        Assert.Equal(expected, result.Problems);
    }

    [Fact]
    public void EveryBadRowIsReportedAndNoRowsComeBack()
    {
        var result = Read("email,name\na@x.test,A\nb@x.test\nc@x.test,C,extra\nd@x.test,D\n");

        int[] badRows = [3, 4];
        Assert.Empty(result.Rows);
        Assert.Equal(badRows, result.Problems.Select(p => p.Row));
        Assert.All(result.Problems, p => Assert.Contains("the header has 2", p.Reason, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("email,name\na@x.test,Ann \"A\" Lee\n", 2, "A quote inside a field")]
    [InlineData("email,name\na@x.test,\"Ann\" Lee\n", 2, "Text after a closing quote")]
    [InlineData("email,name\na@x.test,A\nb@x.test,\"never closed\n", 3, "never closed")]
    public void BrokenQuotingStopsAtTheRowItHappens(string text, int row, string reason)
    {
        var problem = Assert.Single(Read(text).Problems);

        Assert.Equal(row, problem.Row);
        Assert.Contains(reason, problem.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Latin1IsRefusedNotGarbled()
    {
        var bytes = Encoding.Latin1.GetBytes("email,name\na@x.test,René\n");

        Assert.Contains("isn't UTF-8", Assert.Single(Read(bytes).Problems).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Utf16WithAByteOrderMarkIsRefusedNotSniffed()
    {
        var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("email,name\na@x.test,A\n")).ToArray();

        Assert.Contains("isn't UTF-8", Assert.Single(Read(bytes).Problems).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void UnicodeAndRightToLeftTextSurvive()
    {
        var result = Read("email,name\na@x.test,שלום \U0001F512 Zoë\n");

        Assert.Equal("שלום \U0001F512 Zoë", result.Rows[0]["name"]);
    }

    [Fact]
    public void FiftyThousandRowsAreFineAndOneMoreIsNot()
    {
        var body = new StringBuilder("email,name\n");
        for (var i = 0; i < CsvReader.MaxRows; i++)
        {
            body.Append("a@x.test,A\n");
        }

        Assert.Equal(CsvReader.MaxRows, Read(body.ToString()).Rows.Count);
        var tooMany = Read(body.Append("a@x.test,A\n").ToString());
        Assert.Contains("More than 50,000 rows", Assert.Single(tooMany.Problems).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void AFieldOverTheHardCapIsAProblemWithItsColumn()
    {
        var ok = Read($"email,name\na@x.test,{new string('n', CsvReader.MaxFieldLength)}\n");
        var tooLong = Read($"email,name\na@x.test,\"{new string('n', 5_000_000)}\"\n");

        Assert.True(ok.Ok);
        Assert.Equal(new CsvProblem(2, "name", "Longer than 1,000 characters."), Assert.Single(tooLong.Problems));
    }

    [Fact]
    public void AfterAHundredProblemsTheRestAreCountedNotListed()
    {
        var body = new StringBuilder("email,name\n");
        for (var i = 0; i < 150; i++)
        {
            body.Append("only-one-field\n");
        }

        var result = Read(body.ToString());

        Assert.Equal(CsvReader.MaxProblems, result.Problems.Count);
        Assert.True(result.MoreProblems);
    }
}
