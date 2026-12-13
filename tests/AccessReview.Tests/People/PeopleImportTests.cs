using System.Globalization;
using System.Text;
using AccessReview.Core;
using AccessReview.Core.Audit;
using AccessReview.Core.Csv;
using AccessReview.Core.People;
using AccessReview.Core.Uploads;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using Microsoft.EntityFrameworkCore;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.People;

public sealed class PeopleImportTests(PostgresFixture postgres)
{
    private const string Header = "employee_id,email,name,department,manager_employee_id,status,end_date\n";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestClock _clock = new();

    private async Task<TestDatabase> NewDatabaseAsync() => await (await postgres.CreateDatabaseAsync()).MigrateAsync();

    private async Task<ImportOutcome> ImportAsync(TestDatabase db, string rows, bool confirm = false, OrgCalendar? calendar = null)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Header + rows));
        var parsed = PeopleFile.Parse(CsvReader.Read(stream, PeopleFile.Columns));
        await using var context = Context(db);
        return await new PeopleImport(context, new AuditLog(context, _clock), calendar ?? new OrgCalendar(TimeZoneInfo.Utc, _clock))
            .ApplyAsync(parsed, confirm, null, Guid.CreateVersion7(), Ct);
    }

    private static async Task<Dictionary<string, Person>> PeopleAsync(TestDatabase db)
    {
        await using var context = Context(db);
        return await context.People.AsNoTracking().ToDictionaryAsync(p => p.EmployeeId, Ct);
    }

    private static string Staff(int count, int skip = 0) =>
        string.Concat(Enumerable.Range(1, count).Where(i => i > skip).Select(i => $"E{i},p{i}@x.test,Person {i},Ops,,active,\n"));

    [Fact]
    public async Task AFirstImportAddsEveryoneAndLinksManagersListedBelowTheirReports()
    {
        var db = await NewDatabaseAsync();

        var outcome = await ImportAsync(db, """
            E2,dev@x.test,Dev,Engineering,E1,active,
            E1,ceo@x.test,Ceo,Exec,,active,
            """);

        Assert.Equal(ImportStatus.Applied, outcome.Status);
        Assert.Equal(2, outcome.Counts[PeopleImport.Added]);
        var people = await PeopleAsync(db);
        Assert.Equal(people["E1"].Id, people["E2"].ManagerId);
        Assert.Null(people["E1"].ManagerId);
    }

    [Fact]
    public async Task AnImportIsAuditedWithCountsAndNoPersonalData()
    {
        var db = await NewDatabaseAsync();

        await ImportAsync(db, "E1,ceo@x.test,Ada Lovelace,Exec,,active,\n");

        var e = Assert.Single(await ChainAsync(db));
        Assert.Equal("people.imported", e.Action);
        // Parsed, not matched as text: jsonb hands it back in its own spacing.
        Assert.Equal(1, System.Text.Json.JsonDocument.Parse(e.Data).RootElement.GetProperty("added").GetInt32());
        Assert.DoesNotContain("ceo@x.test", e.Data, StringComparison.Ordinal);
        Assert.DoesNotContain("Ada", e.Data, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AReimportUpdatesOnlyWhatChanged()
    {
        var db = await NewDatabaseAsync();
        await ImportAsync(db, "E1,a@x.test,A,Ops,,active,\nE2,b@x.test,B,Ops,E1,active,\nE3,c@x.test,C,Ops,E1,active,\n");

        var outcome = await ImportAsync(db, "E1,a@x.test,A,Ops,,active,\nE2,b@x.test,B,Sales,E1,active,\nE3,c@x.test,C,Ops,E2,active,\n");

        Assert.Equal((0, 2, 1), (outcome.Counts[PeopleImport.Added], outcome.Counts[PeopleImport.Updated], outcome.Counts[PeopleImport.Unchanged]));
        var people = await PeopleAsync(db);
        Assert.Equal("Sales", people["E2"].Department);
        Assert.Equal(people["E2"].Id, people["E3"].ManagerId);
    }

    [Theory]
    // 02:00 on 5 Dec in Karachi (UTC+5) is still 4 Dec in UTC.
    [InlineData("Asia/Karachi", "2026-12-04T21:00:00Z", "2026-12-05")]
    // 19:00 on 4 Dec in Los Angeles (UTC-8) is already 5 Dec in UTC.
    [InlineData("America/Los_Angeles", "2026-12-05T03:00:00Z", "2026-12-04")]
    [InlineData("", "2026-12-05T03:00:00Z", "2026-12-05")]
    public async Task ALeaversEndDateIsTodayWhereTheOrganisationIs(string zone, string utc, string expected)
    {
        var db = await NewDatabaseAsync();
        var calendar = new OrgCalendar(OrgCalendar.FindZone(zone)!, new TestClock(DateTimeOffset.Parse(utc, CultureInfo.InvariantCulture)));
        await ImportAsync(db, Staff(10), calendar: calendar);

        await ImportAsync(db, Staff(10, skip: 1), calendar: calendar);

        Assert.Equal(DateOnly.Parse(expected, CultureInfo.InvariantCulture), (await PeopleAsync(db))["E1"].EndedOn);
    }

    [Fact]
    public async Task PeopleMissingFromTheFileAreMarkedLeftNotDeleted()
    {
        var db = await NewDatabaseAsync();
        await ImportAsync(db, Staff(10));

        // 2 of 10 is exactly 20%: allowed without confirm.
        var outcome = await ImportAsync(db, Staff(10, skip: 2));

        Assert.Equal((ImportStatus.Applied, 2), (outcome.Status, outcome.Counts[PeopleImport.MarkedLeft]));
        var people = await PeopleAsync(db);
        Assert.Equal(10, people.Count);
        Assert.Equal((PersonStatus.Left, DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime)), (people["E1"].Status, people["E1"].EndedOn));
    }

    [Fact]
    public async Task MoreThanAFifthLeavingNeedsConfirmAndWritesNothingUntilThen()
    {
        var db = await NewDatabaseAsync();
        await ImportAsync(db, Staff(10));

        var unconfirmed = await ImportAsync(db, Staff(10, skip: 3));

        Assert.Equal(ImportStatus.NeedsConfirm, unconfirmed.Status);
        Assert.Contains("3 of 10", unconfirmed.Message, StringComparison.Ordinal);
        Assert.All((await PeopleAsync(db)).Values, p => Assert.Equal(PersonStatus.Active, p.Status));
        Assert.Single(await ChainAsync(db));

        var confirmed = await ImportAsync(db, Staff(10, skip: 3), confirm: true);

        Assert.Equal((ImportStatus.Applied, 3), (confirmed.Status, confirmed.Counts[PeopleImport.MarkedLeft]));
    }

    [Fact]
    public async Task LeaversListedAsLeftCountTowardsTheGuardToo()
    {
        var db = await NewDatabaseAsync();
        await ImportAsync(db, Staff(4));

        var outcome = await ImportAsync(db, "E1,p1@x.test,Person 1,Ops,,left,2026-11-30\n" + Staff(4, skip: 1));

        Assert.Equal(ImportStatus.NeedsConfirm, outcome.Status);
    }

    [Fact]
    public async Task SomeoneWhoComesBackIsActiveAgain()
    {
        var db = await NewDatabaseAsync();
        await ImportAsync(db, Staff(5));
        await ImportAsync(db, Staff(5, skip: 1));

        var outcome = await ImportAsync(db, Staff(5));

        Assert.Equal(1, outcome.Counts[PeopleImport.Returned]);
        var person = (await PeopleAsync(db))["E1"];
        Assert.Equal((PersonStatus.Active, (DateOnly?)null), (person.Status, person.EndedOn));
    }

    [Fact]
    public async Task ARejectedFileWritesNothing()
    {
        var db = await NewDatabaseAsync();

        var outcome = await ImportAsync(db, "E1,a@x.test,A,,E9,active,\nE2,b@x.test,B,,,active,\n");

        Assert.Equal(ImportStatus.Rejected, outcome.Status);
        Assert.Empty(await PeopleAsync(db));
        Assert.Empty(await ChainAsync(db));
    }
}
