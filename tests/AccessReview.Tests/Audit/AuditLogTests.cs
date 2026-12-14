using AccessReview.Core.Audit;
using AccessReview.Tests.Database;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.Audit;

public sealed class AuditLogTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<TestDatabase> NewDatabaseAsync() => await (await postgres.CreateDatabaseAsync()).MigrateAsync();

    [Fact]
    public async Task EventsLinkFromGenesisAndStoredRowsRecomputeToTheirHash()
    {
        var db = await NewDatabaseAsync();
        // Keys out of order, nesting, non-ASCII: all things jsonb hands back differently.
        await WriteCommittedAsync(db, "user.role_changed", new { to = "auditor", from = "member", note = "café 🔒", n = 42 });
        await WriteCommittedAsync(db, "user.disabled", new { nested = new { b = true, a = (string?)null }, list = new List<int> { 3, 1, 2 } });

        var chain = await ChainAsync(db);

        Assert.Equal(2, chain.Count);
        Assert.Equal(AuditHash.Genesis(), chain[0].PrevHash);
        Assert.Equal(chain[0].Hash, chain[1].PrevHash);
        foreach (var e in chain)
        {
            Assert.Equal(e.Hash, AuditHash.Compute(e));
        }
    }

    [Fact]
    public async Task WritingOutsideATransactionIsRefused()
    {
        var db = await NewDatabaseAsync();
        await using var context = Context(db);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new AuditLog(context, TimeProvider.System).WriteAsync(null, "user.disabled", "user", null, null, Ct));

        Assert.Empty(await ChainAsync(db));
    }

    [Fact]
    public async Task ARolledBackEventLeavesNoMarkOnTheChain()
    {
        var db = await NewDatabaseAsync();
        await using (var context = Context(db))
        {
            await using var transaction = await context.Database.BeginTransactionAsync(Ct);
            await new AuditLog(context, TimeProvider.System).WriteAsync(null, "user.disabled", "user", null, null, Ct);
            await transaction.RollbackAsync(Ct);
        }

        await WriteCommittedAsync(db, "user.enabled");

        var chain = Assert.Single(await ChainAsync(db));
        Assert.Equal(AuditHash.Genesis(), chain.PrevHash);
    }

    [Theory]
    [InlineData("User.changed", "user")]
    [InlineData("", "user")]
    [InlineData("user.disabled\n", "user")]
    [InlineData("1user", "user")]
    [InlineData("user.disabled", "User")]
    [InlineData("user.disabled", "user.x")]
    public async Task BadNamesAreRefusedBeforeTheyCanAbortTheTransaction(string action, string targetType)
    {
        var db = await NewDatabaseAsync();
        await using var context = Context(db);
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        var log = new AuditLog(context, TimeProvider.System);

        await Assert.ThrowsAsync<ArgumentException>(() => log.WriteAsync(null, action, targetType, null, null, Ct));
        // Still usable: the database never saw the bad call.
        await log.WriteAsync(null, "user.disabled", "user", null, null, Ct);
        await transaction.CommitAsync(Ct);

        Assert.Single(await ChainAsync(db));
    }

    private static readonly object[] EmailData =
    [
        new { Email = "sam@example.test" },
        new { invitee = new { contactEmail = "sam@example.test" } },
        new { people = new[] { new { workEMAIL = "sam@example.test" } } },
    ];

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AnEmailFieldAtAnyDepthIsRefusedAndNothingIsWritten(int which)
    {
        var data = EmailData[which];
        var db = await NewDatabaseAsync();
        await using var context = Context(db);
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        var log = new AuditLog(context, TimeProvider.System);

        var error = await Assert.ThrowsAsync<ArgumentException>(() => log.WriteAsync(null, "invitation.created", "invitation", null, data, Ct));
        // An email typed into a free-text reason is the reviewer's words, not a copied field.
        await log.WriteAsync(null, "campaign.closed", "campaign", null, new { reason = "Asked sam@example.test" }, Ct);
        await transaction.CommitAsync(Ct);

        Assert.Equal("data", error.ParamName);
        Assert.Equal("campaign.closed", Assert.Single(await ChainAsync(db)).Action);
    }

    [Fact]
    public async Task FiftyConcurrentWritersMakeOneUnbrokenChain()
    {
        var db = await NewDatabaseAsync();

        await Task.WhenAll(Enumerable.Range(0, 50).Select(i => WriteCommittedAsync(db, "user.disabled", new { i })));

        var chain = await ChainAsync(db);
        Assert.Equal(50, chain.Count);
        Assert.Equal(AuditHash.Genesis(), chain[0].PrevHash);
        for (var i = 1; i < chain.Count; i++)
        {
            Assert.Equal(chain[i - 1].Hash, chain[i].PrevHash);
        }
        Assert.Equal(50, chain.Select(e => e.Data).Distinct().Count());
    }

    [Theory]
    [InlineData("UPDATE audit_events SET action = 'user.enabled'")]
    [InlineData("DELETE FROM audit_events")]
    [InlineData("TRUNCATE audit_events")]
    public async Task TheAppRoleCannotRewriteHistory(string sql)
    {
        var db = await NewDatabaseAsync();
        await WriteCommittedAsync(db, "user.disabled");
        await using var app = await db.OpenAsAppAsync();

        Assert.Equal("42501", await Sql.RefusedAsync(app, sql));
        Assert.Single(await ChainAsync(db));
    }
}
