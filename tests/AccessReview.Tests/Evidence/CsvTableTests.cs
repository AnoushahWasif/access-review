using System.Text;
using AccessReview.Core.Evidence;

namespace AccessReview.Tests.Evidence;

public sealed class CsvTableTests
{
    private static string Text(CsvTable table)
    {
        var bytes = table.ToBytes();
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        return Encoding.UTF8.GetString(bytes[3..]);
    }

    [Theory]
    [InlineData("=HYPERLINK(\"x\")", "\"'=HYPERLINK(\"\"x\"\")\"")]
    [InlineData("+1", "'+1")]
    [InlineData("-1+2", "'-1+2")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("\t=1", "'\t=1")]
    [InlineData("\r=1", "\"'\r=1\"")]
    [InlineData("alice", "alice")]
    [InlineData(" =1", " =1")]
    [InlineData("a=b", "a=b")]
    [InlineData("", "")]
    public void FormulaLeadingCellsAreShownAsText(string value, string expected)
    {
        var table = new CsvTable("login");
        table.Add(value);

        Assert.Equal("login\r\n" + expected + "\r\n", Text(table));
    }

    [Theory]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("two\nlines", "\"two\nlines\"")]
    [InlineData("Zoë", "Zoë")]
    public void CellsAreQuotedOnlyWhenTheyHaveTo(string value, string expected)
    {
        Assert.Equal(expected, CsvTable.Quote(CsvTable.Neutralise(value)));
    }

    [Fact]
    public void ValuesHaveOneFormatWhateverTheMachinesCulture()
    {
        var before = Thread.CurrentThread.CurrentCulture;
        Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
        try
        {
            var table = new CsvTable("at", "on", "n", "ok", "id", "none");
            var id = Guid.Parse("01937a6e-6b8c-7c2f-9a41-3f1d2e8b5c10");
            table.Add(
                new DateTimeOffset(2027, 1, 14, 12, 22, 31, TimeSpan.FromHours(2)), new DateOnly(2027, 3, 1), 1234.5, true, id, null);

            Assert.Equal(
                "at,on,n,ok,id,none\r\n2027-01-14T10:22:31Z,2027-03-01,1234.5,true,01937a6e-6b8c-7c2f-9a41-3f1d2e8b5c10,\r\n",
                Text(table));
            Assert.Equal(1, table.Rows);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = before;
        }
    }

    [Fact]
    public void ARowOfTheWrongWidthIsABug()
    {
        var table = new CsvTable("a", "b");

        Assert.Throws<ArgumentException>(() => table.Add("only one"));
        Assert.Throws<ArgumentException>(() => new CsvTable());
        Assert.Equal(0, table.Rows);
    }
}
