using System.Text;
using AccessReview.Core.Audit;
using AccessReview.Core.Csv;
using AccessReview.Core.Systems;
using AccessReview.Core.Uploads;
using AccessReview.Tests.Database;
using Microsoft.EntityFrameworkCore;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.Systems;

public sealed class SystemImportTests(PostgresFixture postgres)
{
    private const string Header = "account_id,login,email,entitlement,privileged,last_login\n";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<(TestDatabase Db, Guid System)> NewSystemAsync(string kind = "csv")
    {
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();
        var system = Guid.CreateVersion7();
        await using var app = await db.OpenAsAppAsync();
        await Sql.ExecAsync(app, "INSERT INTO systems (id, name, kind) VALUES ($1, 'AWS IAM', $2)", system, kind);
        return (db, system);
    }

    private static async Task<ImportOutcome> ImportAsync(TestDatabase db, Guid system, string rows, bool confirm = false)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Header + rows));
        var parsed = SystemFile.Parse(CsvReader.Read(stream, SystemFile.Columns));
        await using var context = Context(db);
        return await new SystemImport(context, new AuditLog(context, TimeProvider.System), TimeProvider.System)
            .ApplyAsync(system, parsed, new string('a', 64), confirm, null, Ct);
    }

    private static async Task<List<(string Login, string Key, bool Removed)>> GrantsAsync(TestDatabase db)
    {
        await using var context = Context(db);
        return (await (from g in context.Grants
                       join a in context.Accounts on g.AccountId equals a.Id
                       join e in context.Entitlements on g.EntitlementId equals e.Id
                       orderby a.Login, e.Key
                       select new { a.Login, e.Key, Removed = g.RemovedAt != null }).ToListAsync(Ct))
            .Select(g => (g.Login, g.Key, g.Removed)).ToList();
    }

    private static string Accounts(int count, int skip = 0) =>
        string.Concat(Enumerable.Range(1, count).Where(i => i > skip).Select(i => $"A{i},user{i},,ReadOnly,,\n"));

    [Fact]
    public async Task AFirstUploadCreatesAccountsEntitlementsGrantsAndOneSyncRun()
    {
        var (db, system) = await NewSystemAsync();

        var outcome = await ImportAsync(db, system, "A1,alice,alice@x.test,Admin,true,2026-11-30\nA1,alice,alice@x.test,ReadOnly,,\nA2,bob,,ReadOnly,,\n");

        Assert.Equal(ImportStatus.Applied, outcome.Status);
        Assert.Equal((2, 3), (outcome.Counts[SystemImport.AccountsAdded], outcome.Counts[SystemImport.GrantsAdded]));
        await using var context = Context(db);
        var run = await context.SyncRuns.SingleAsync(Ct);
        Assert.Equal((SyncRun.Succeeded, SyncRun.CsvUpload), (run.Status, run.Source));
        Assert.True(await context.Entitlements.Where(e => e.Key == "Admin").Select(e => e.Privileged).SingleAsync(Ct));
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero),
            await context.Accounts.Where(a => a.Login == "alice").Select(a => a.LastLoginAt).SingleAsync(Ct));
    }

    [Fact]
    public async Task ALoginRenameIsTheSameAccount()
    {
        var (db, system) = await NewSystemAsync();
        await ImportAsync(db, system, "A1,alice,,ReadOnly,,\n");

        var outcome = await ImportAsync(db, system, "A1,alice.smith,,ReadOnly,,\n");

        Assert.Equal((0, 1, 1), (outcome.Counts[SystemImport.AccountsAdded], outcome.Counts[SystemImport.AccountsUpdated], outcome.Counts[SystemImport.GrantsKept]));
        (string, string, bool)[] renamed = [("alice.smith", "ReadOnly", false)];
        Assert.Equal(renamed, await GrantsAsync(db));
    }

    [Fact]
    public async Task AMissingGrantIsMarkedRemovedAndComesBackOnTheSameRow()
    {
        var (db, system) = await NewSystemAsync();
        await ImportAsync(db, system, "X1,alice,,Admin,true,\n" + Accounts(5));
        Guid adminGrant;
        await using (var context = Context(db))
        {
            adminGrant = await context.Grants.Join(context.Entitlements.Where(e => e.Key == "Admin"), g => g.EntitlementId, e => e.Id, (g, _) => g.Id).SingleAsync(Ct);
        }

        var removed = await ImportAsync(db, system, Accounts(5));
        var back = await ImportAsync(db, system, "X1,alice,,Admin,true,\n" + Accounts(5));

        Assert.Equal(1, removed.Counts[SystemImport.GrantsRemoved]);
        Assert.Equal(1, back.Counts[SystemImport.GrantsReturned]);
        await using var check = Context(db);
        var grant = await check.Grants.SingleAsync(g => g.Id == adminGrant, Ct);
        Assert.Null(grant.RemovedAt);
        Assert.Equal(3, await check.SyncRuns.CountAsync(Ct));
        Assert.Equal(6, await check.Grants.CountAsync(Ct));
    }

    [Fact]
    public async Task RemovingMoreThanAFifthNeedsConfirmAndWritesNoSyncRun()
    {
        var (db, system) = await NewSystemAsync();
        await ImportAsync(db, system, Accounts(10));

        var unconfirmed = await ImportAsync(db, system, Accounts(10, skip: 3));
        await using (var context = Context(db))
        {
            Assert.Equal(1, await context.SyncRuns.CountAsync(Ct));
        }
        var confirmed = await ImportAsync(db, system, Accounts(10, skip: 3), confirm: true);

        Assert.Equal(ImportStatus.NeedsConfirm, unconfirmed.Status);
        Assert.Contains("3 of 10", unconfirmed.Message, StringComparison.Ordinal);
        Assert.Equal((ImportStatus.Applied, 3), (confirmed.Status, confirmed.Counts[SystemImport.GrantsRemoved]));
    }

    [Fact]
    public async Task AGithubSystemDoesNotTakeCsvUploads()
    {
        var (db, system) = await NewSystemAsync(kind: "github");

        var outcome = await ImportAsync(db, system, "A1,alice,,ReadOnly,,\n");

        Assert.Equal(ImportStatus.Rejected, outcome.Status);
        Assert.Empty(await GrantsAsync(db));
    }

    [Fact]
    public async Task ARejectedFileWritesNoSyncRunAndNoAuditEvent()
    {
        var (db, system) = await NewSystemAsync();

        var outcome = await ImportAsync(db, system, "A1,alice,,ReadOnly,maybe,\n");

        Assert.Equal(ImportStatus.Rejected, outcome.Status);
        await using var context = Context(db);
        Assert.Equal(0, await context.SyncRuns.CountAsync(Ct));
        Assert.Empty(await ChainAsync(db));
    }

    [Fact]
    public async Task TheSyncIsAuditedWithCountsAndNoLogins()
    {
        var (db, system) = await NewSystemAsync();

        await ImportAsync(db, system, "A1,alice,alice@x.test,ReadOnly,,\n");

        var e = Assert.Single(await ChainAsync(db));
        Assert.Equal(("system.synced", system), (e.Action, e.TargetId!.Value));
        Assert.DoesNotContain("alice", e.Data, StringComparison.Ordinal);
    }
}
