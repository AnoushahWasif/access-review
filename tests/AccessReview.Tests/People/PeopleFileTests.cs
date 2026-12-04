using System.Text;
using AccessReview.Core.Csv;
using AccessReview.Core.People;

namespace AccessReview.Tests.People;

public sealed class PeopleFileTests
{
    private const string Header = "employee_id,email,name,department,manager_employee_id,status,end_date\n";

    private static ParsedPeople Parse(string rows)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Header + rows));
        return PeopleFile.Parse(CsvReader.Read(stream, PeopleFile.Columns));
    }

    private static CsvProblem OnlyProblem(string rows)
    {
        var parsed = Parse(rows);
        Assert.Empty(parsed.People);
        return Assert.Single(parsed.Problems);
    }

    [Fact]
    public void AValidFileParsesWithManagersAndDates()
    {
        var parsed = Parse("""
            E1,ceo@example.test,Ada Ceo,Exec,,active,
            E2,dev@example.test, Dev One ,Engineering,E1,ACTIVE,
            E3,gone@example.test,Gone Person,Sales,E1,Left,2026-11-30
            """);

        Assert.True(parsed.Ok, string.Join("; ", parsed.Problems));
        Assert.Equal(3, parsed.People.Count);
        var dev = parsed.People[1];
        Assert.Equal(("Dev One", "E1", PersonStatus.Active), (dev.Name, dev.ManagerEmployeeId, dev.Status));
        Assert.Equal("Exec", parsed.People[0].Department);
        Assert.Equal((PersonStatus.Left, new DateOnly(2026, 11, 30)), (parsed.People[2].Status, parsed.People[2].EndDate));
    }

    [Fact]
    public void SomeoneWhoManagesThemselvesIsRefused()
    {
        Assert.Equal(new CsvProblem(2, PeopleFile.Manager, "A person can't be their own manager."),
            OnlyProblem("E1,a@x.test,A,,E1,active,\n"));
    }

    [Fact]
    public void AnUnknownManagerIsRefused()
    {
        var problem = OnlyProblem("E1,a@x.test,A,,E9,active,\n");

        Assert.Equal((2, PeopleFile.Manager), (problem.Row, problem.Column));
        Assert.Contains("'E9'", problem.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ATwoPersonLoopIsReportedOnceAtItsFirstRow()
    {
        var problem = OnlyProblem("""
            E0,boss@x.test,Boss,,,active,
            E1,a@x.test,A,,E2,active,
            E2,b@x.test,B,,E1,active,
            """);

        Assert.Equal(3, problem.Row);
        Assert.Equal("Managers go round in a loop: E1 → E2 → E1.", problem.Reason);
    }

    [Fact]
    public void ALongerLoopBelowSomeoneIsFoundButTheChainAboveIsFine()
    {
        // E4 reports into the loop but isn't part of it.
        var parsed = Parse("""
            E1,a@x.test,A,,E3,active,
            E2,b@x.test,B,,E1,active,
            E3,c@x.test,C,,E2,active,
            E4,d@x.test,D,,E1,active,
            """);

        var problem = Assert.Single(parsed.Problems);
        Assert.Equal(2, problem.Row);
        Assert.Contains("E1 → E3 → E2 → E1", problem.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void DuplicateEmployeeIdsPointToTheFirstRow()
    {
        var problem = OnlyProblem("E1,a@x.test,A,,,active,\nE1,b@x.test,B,,,active,\n");

        Assert.Equal(new CsvProblem(3, PeopleFile.EmployeeId, "Also on row 2. Each person appears once."), problem);
    }

    [Theory]
    [InlineData(",a@x.test,A,,,active,", PeopleFile.EmployeeId)]
    [InlineData("E1,,A,,,active,", PeopleFile.Email)]
    [InlineData("E1,not-an-email,A,,,active,", PeopleFile.Email)]
    [InlineData("E1,a b@x.test,A,,,active,", PeopleFile.Email)]
    [InlineData("E1,a@x.test,,,,active,", PeopleFile.Name)]
    [InlineData("E1,a@x.test,A,,,on leave,", PeopleFile.Status)]
    [InlineData("E1,a@x.test,A,,,left,", PeopleFile.EndDate)]
    [InlineData("E1,a@x.test,A,,,left,30/11/2026", PeopleFile.EndDate)]
    [InlineData("E1,a@x.test,A,,,active,2026-02-30", PeopleFile.EndDate)]
    public void EachBadValueIsReportedAgainstItsColumn(string row, string column)
    {
        var problem = OnlyProblem(row + "\n");

        Assert.Equal((2, column), (problem.Row, problem.Column));
    }

    [Fact]
    public void ALongNameIsCutWithAWarningButALongDepartmentIsRefused()
    {
        var longName = Parse($"E1,a@x.test,{new string('n', 300)},,,active,\n");
        var longDepartment = Parse($"E1,a@x.test,A,{new string('d', 300)},,active,\n");

        Assert.Equal(PeopleFile.MaxLength, Assert.Single(longName.People).Name.Length);
        Assert.Equal(new CsvProblem(2, PeopleFile.Name, "Cut to 256 characters."), Assert.Single(longName.Warnings));
        Assert.Equal(PeopleFile.Department, Assert.Single(longDepartment.Problems).Column);
    }

    [Fact]
    public void ReaderProblemsPassStraightThrough()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("employee_id,email\nE1,a@x.test\n"));

        var parsed = PeopleFile.Parse(CsvReader.Read(stream, PeopleFile.Columns));

        Assert.Equal(5, parsed.Problems.Count);
        Assert.All(parsed.Problems, p => Assert.Equal("Required column is missing.", p.Reason));
    }

    [Fact]
    public void HostileTextIsKeptAsTextNotInterpreted()
    {
        // Escaping is the job of whatever displays or exports it (React, the evidence CSV).
        var parsed = Parse("E1,a@x.test,\"=HYPERLINK(\"\"http://x\"\")<script>\",,,active,\n");

        Assert.Equal("=HYPERLINK(\"http://x\")<script>", Assert.Single(parsed.People).Name);
    }
}
