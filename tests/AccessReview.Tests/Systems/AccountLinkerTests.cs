using System.Text;
using AccessReview.Core;
using AccessReview.Core.Audit;
using AccessReview.Core.Csv;
using AccessReview.Core.People;
using AccessReview.Core.Systems;
using AccessReview.Tests.Database;
using Microsoft.EntityFrameworkCore;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.Systems;

public sealed class AccountLinkerTests(PostgresFixture postgres)
{
    private const string PeopleHeader = "employee_id,email,name,department,manager_employee_id,status,end_date\n";
    private const string GrantHeader = "account_id,login,email,entitlement,privileged,last_login\n";
    private const string Staff = """
        E1,alice@x.test,Alice,,,active,
        E2,bob@x.test,Bob,,,active,
        E3,shared@x.test,Shared One,,,active,
        E4,shared@x.test,Shared Two,,,active,

        """;

    private static readonly (string?, string?) Unlinked = (null, null);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<(TestDatabase Db, Guid System)> StartAsync()
    {
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();
        var system = Guid.CreateVersion7();
        await using (var app = await db.OpenAsAppAsync())
        {
            await Sql.ExecAsync(app, "INSERT INTO systems (id, name, kind) VALUES ($1, 'Slack', 'csv')", system);
        }
        await ImportPeopleAsync(db, Staff);
        return (db, system);
    }

    private static async Task ImportPeopleAsync(TestDatabase db, string rows)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(PeopleHeader + rows));
        await using var context = Context(db);
        var outcome = await new PeopleImport(context, new AuditLog(context, TimeProvider.System), new OrgCalendar(TimeZoneInfo.Utc, TimeProvider.System))
            .ApplyAsync(PeopleFile.Parse(CsvReader.Read(stream, PeopleFile.Columns)), true, null, null, Ct);
        Assert.True(outcome.Problems.Count == 0, string.Join("; ", outcome.Problems));
    }

    private static async Task SyncAsync(TestDatabase db, Guid system, string rows)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(GrantHeader + rows));
        await using var context = Context(db);
        await new SystemImport(context, new AuditLog(context, TimeProvider.System), TimeProvider.System)
            .ApplyAsync(system, SystemFile.Parse(CsvReader.Read(stream, SystemFile.Columns)), new string('a', 64), true, null, Ct);
    }

    /// <summary>Each account's linked employee id (or null) and how it was linked.</summary>
    private static async Task<Dictionary<string, (string? Person, string? Source)>> LinksAsync(TestDatabase db)
    {
        await using var context = Context(db);
        var rows = await (from a in context.Accounts
                          join p in context.People on a.PersonId equals p.Id into linked
                          from p in linked.DefaultIfEmpty()
                          select new { a.ExternalId, Person = p == null ? null : p.EmployeeId, a.LinkSource }).ToListAsync(Ct);
        return rows.ToDictionary(r => r.ExternalId, r => ((string?)r.Person, (string?)r.LinkSource));
    }

    private static async Task SetLinkAsync(TestDatabase db, string externalId, string? employeeId)
    {
        await using var app = await db.OpenAsAppAsync();
        if (employeeId is null)
        {
            await Sql.ExecAsync(app, "UPDATE accounts SET link_source = 'manual', person_id = NULL WHERE external_id = $1", externalId);
            return;
        }
        await Sql.ExecAsync(app, """
            UPDATE accounts SET link_source = 'manual', person_id = (SELECT id FROM people WHERE employee_id = $2)
            WHERE external_id = $1
            """, externalId, employeeId);
    }

    [Fact]
    public async Task AccountsLinkByEmailIgnoringCaseButNotToAnAmbiguousEmail()
    {
        var (db, system) = await StartAsync();

        await SyncAsync(db, system, "A1,alice,ALICE@X.TEST,member,,\nA2,shared,shared@x.test,member,,\nA3,bot,,member,,\nA4,ghost,nobody@x.test,member,,\n");

        var links = await LinksAsync(db);
        Assert.Equal(("E1", AccountLinker.Email), links["A1"]);
        Assert.Equal(Unlinked, links["A2"]);
        Assert.Equal(Unlinked, links["A3"]);
        Assert.Equal(Unlinked, links["A4"]);
    }

    [Fact]
    public async Task ManualLinksAndManualNoPersonSurviveLaterSyncs()
    {
        var (db, system) = await StartAsync();
        const string rows = "A1,alice,alice@x.test,member,,\nA3,bot,,member,,\n";
        await SyncAsync(db, system, rows);
        await SetLinkAsync(db, "A1", null);
        await SetLinkAsync(db, "A3", "E2");

        await SyncAsync(db, system, rows);

        var links = await LinksAsync(db);
        Assert.Equal((null, AccountLinker.Manual), links["A1"]);
        Assert.Equal(("E2", AccountLinker.Manual), links["A3"]);
    }

    [Fact]
    public async Task AnAutomaticLinkFollowsTheAccountsEmail()
    {
        var (db, system) = await StartAsync();
        await SyncAsync(db, system, "A1,alice,alice@x.test,member,,\n");

        await SyncAsync(db, system, "A1,alice,bob@x.test,member,,\n");
        var moved = (await LinksAsync(db))["A1"];
        await SyncAsync(db, system, "A1,alice,,member,,\n");
        var gone = (await LinksAsync(db))["A1"];

        Assert.Equal(("E2", AccountLinker.Email), moved);
        Assert.Equal(Unlinked, gone);
    }

    [Fact]
    public async Task APeopleImportRelinksAccountsWhenEmailsChange()
    {
        var (db, system) = await StartAsync();
        await SyncAsync(db, system, "A1,alice,alice@x.test,member,,\nA2,shared,shared@x.test,member,,\n");

        // Alice's email moves away, and one of the two "shared" people gets a new one.
        await ImportPeopleAsync(db, """
            E1,alice.new@x.test,Alice,,,active,
            E2,bob@x.test,Bob,,,active,
            E3,shared@x.test,Shared One,,,active,
            E4,two@x.test,Shared Two,,,active,

            """);

        var links = await LinksAsync(db);
        Assert.Equal(Unlinked, links["A1"]);
        Assert.Equal(("E3", AccountLinker.Email), links["A2"]);
    }
}
