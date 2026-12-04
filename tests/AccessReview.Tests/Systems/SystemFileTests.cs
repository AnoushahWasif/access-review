using System.Text;
using AccessReview.Core.Csv;
using AccessReview.Core.Systems;

namespace AccessReview.Tests.Systems;

public sealed class SystemFileTests
{
    private const string Header = "account_id,login,email,entitlement,privileged,last_login\n";

    private static ParsedGrants Parse(string rows)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Header + rows));
        return SystemFile.Parse(CsvReader.Read(stream, SystemFile.Columns));
    }

    [Fact]
    public void AValidExportParses()
    {
        var parsed = Parse("""
            AIDA1,alice,alice@x.test,AdministratorAccess,true,2026-11-30T09:15:00+02:00
            AIDA1,alice,alice@x.test,ReadOnly,no,
            AIDA2,bob,,ReadOnly,,2026-11-01
            """);

        Assert.True(parsed.Ok, string.Join("; ", parsed.Problems));
        Assert.Equal(3, parsed.Grants.Count);
        Assert.True(parsed.Grants[0].Privileged);
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 7, 15, 0, TimeSpan.Zero), parsed.Grants[0].LastLogin);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), parsed.Grants[2].LastLogin);
        Assert.Null(parsed.Grants[2].Email);
    }

    [Fact]
    public void ADuplicateRowCountsOnceWithAWarning()
    {
        var parsed = Parse("A1,alice,,ReadOnly,false,\nA1,alice,,ReadOnly,false,\n");

        Assert.Single(parsed.Grants);
        Assert.Equal(new CsvProblem(3, null, "Same grant as row 2; counted once."), Assert.Single(parsed.Warnings));
    }

    [Fact]
    public void OneAccountWithTwoLoginsIsAProblem()
    {
        var problem = Assert.Single(Parse("A1,alice,,ReadOnly,,\nA1,alicia,,Admin,,\n").Problems);

        Assert.Equal((3, SystemFile.Login), (problem.Row, problem.Column));
    }

    [Fact]
    public void AnEntitlementMarkedBothWaysIsAProblem()
    {
        var problem = Assert.Single(Parse("A1,alice,,Admin,true,\nA2,bob,,Admin,false,\n").Problems);

        Assert.Equal((3, SystemFile.Privileged), (problem.Row, problem.Column));
    }

    [Theory]
    [InlineData(",alice,,ReadOnly,,", SystemFile.AccountId)]
    [InlineData("A1,,,ReadOnly,,", SystemFile.Login)]
    [InlineData("A1,alice,,,,", SystemFile.Entitlement)]
    [InlineData("A1,alice,not-email,ReadOnly,,", SystemFile.Email)]
    [InlineData("A1,alice,,ReadOnly,maybe,", SystemFile.Privileged)]
    [InlineData("A1,alice,,ReadOnly,,03/04/2026", SystemFile.LastLogin)]
    [InlineData("A1,alice,,ReadOnly,,2026-13-01", SystemFile.LastLogin)]
    public void EachBadValueIsReportedAgainstItsColumn(string row, string column)
    {
        var parsed = Parse(row + "\n");

        Assert.Empty(parsed.Grants);
        Assert.Equal((2, column), (Assert.Single(parsed.Problems).Row, parsed.Problems[0].Column));
    }

    [Fact]
    public void AValueOverTheColumnLimitIsRefused()
    {
        var problem = Assert.Single(Parse($"A1,{new string('l', 257)},,ReadOnly,,\n").Problems);

        Assert.Equal(SystemFile.Login, problem.Column);
    }
}
