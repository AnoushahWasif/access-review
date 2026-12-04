using AccessReview.Core.Audit;
using AccessReview.Tests.Database;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.Audit;

/// <summary>
/// R4, SR11. Tampering is done as the owner role, the only one allowed to change these rows,
/// which is exactly the person the chain is there to catch.
/// </summary>
public sealed class AuditChainTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<TestDatabase> FiveEventsAsync()
    {
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();
        for (var i = 1; i <= 5; i++)
        {
            await WriteCommittedAsync(db, "user.disabled", new { i });
        }
        return db;
    }

    private static async Task<ChainReport> VerifyAsync(TestDatabase db)
    {
        await using var context = Context(db);
        return await AuditChain.VerifyAsync(context, Ct);
    }

    private static async Task AsOwnerAsync(TestDatabase db, string sql, params object?[] values)
    {
        await using var owner = await db.OpenAsMigratorAsync();
        await Sql.ExecAsync(owner, sql, values);
    }

    [Fact]
    public async Task AnUntouchedChainIsValidAndReportsItsHead()
    {
        var db = await FiveEventsAsync();
        var chain = await ChainAsync(db);

        var report = await VerifyAsync(db);

        Assert.True(report.Valid);
        Assert.Equal(5, report.Checked);
        Assert.Equal(chain[^1].Seq, report.HeadSeq);
        Assert.Equal(chain[^1].Hash, report.HeadHash);
    }

    [Fact]
    public async Task AnEmptyLogIsValidWithTheGenesisHead()
    {
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();

        var report = await VerifyAsync(db);

        Assert.True(report.Valid);
        Assert.Equal(0, report.Checked);
        Assert.Null(report.HeadSeq);
        Assert.Equal(AuditHash.Genesis(), report.HeadHash);
    }

    [Theory]
    [InlineData("UPDATE audit_events SET data = '{\"i\": 99}' WHERE seq = $1")]
    [InlineData("UPDATE audit_events SET action = 'user.enabled' WHERE seq = $1")]
    [InlineData("UPDATE audit_events SET actor_user_id = NULL, target_id = gen_random_uuid() WHERE seq = $1")]
    [InlineData("UPDATE audit_events SET at = at - interval '1 day' WHERE seq = $1")]
    public async Task AnEditedEventIsCaughtAtThatEvent(string edit)
    {
        var db = await FiveEventsAsync();
        var third = (await ChainAsync(db))[2];

        await AsOwnerAsync(db, edit, third.Seq);
        var report = await VerifyAsync(db);

        Assert.Equal(new ChainBreak(third.Seq, AuditChain.ContentsChanged), report.BrokenAt);
        Assert.Equal(third.Seq - 1, report.HeadSeq);
    }

    [Fact]
    public async Task ADeletedEventIsCaughtAtTheOneAfterIt()
    {
        var db = await FiveEventsAsync();
        var chain = await ChainAsync(db);

        await AsOwnerAsync(db, "DELETE FROM audit_events WHERE seq = $1", chain[2].Seq);
        var report = await VerifyAsync(db);

        Assert.Equal(new ChainBreak(chain[3].Seq, AuditChain.LinkBroken), report.BrokenAt);
    }

    [Fact]
    public async Task AnEventWithAForgedLinkIsCaught()
    {
        var db = await FiveEventsAsync();
        var chain = await ChainAsync(db);

        // Pointing at an older event, as if the ones in between never happened.
        await AsOwnerAsync(db, "UPDATE audit_events SET prev_hash = $1 WHERE seq = $2", chain[0].Hash, chain[3].Seq);
        var report = await VerifyAsync(db);

        Assert.Equal(new ChainBreak(chain[3].Seq, AuditChain.LinkBroken), report.BrokenAt);
    }

    /// <summary>The first stated limit: the chain alone can't see its newest events cut off.</summary>
    [Fact]
    public async Task CuttingOffTheNewestEventsOnlyShowsAsADifferentHead()
    {
        var db = await FiveEventsAsync();
        var before = await VerifyAsync(db);

        await AsOwnerAsync(db, "DELETE FROM audit_events WHERE seq = $1", before.HeadSeq);
        var after = await VerifyAsync(db);

        Assert.True(after.Valid);
        Assert.NotEqual(before.HeadHash, after.HeadHash);
    }

    /// <summary>The second stated limit: the owner can rewrite every event after a point consistently.</summary>
    [Fact]
    public async Task AConsistentRewriteByTheOwnerOnlyShowsAsADifferentHead()
    {
        var db = await FiveEventsAsync();
        var before = await VerifyAsync(db);
        var chain = await ChainAsync(db);

        var prev = chain[1].Hash;
        for (var i = 2; i < chain.Count; i++)
        {
            var e = chain[i];
            var data = i == 2 ? """{"i":99}""" : e.Data;
            var hash = AuditHash.Compute(new AuditEvent
            {
                Id = e.Id,
                At = e.At,
                ActorUserId = e.ActorUserId,
                Action = e.Action,
                TargetType = e.TargetType,
                TargetId = e.TargetId,
                Data = data,
                PrevHash = prev,
            });
            await AsOwnerAsync(db, "UPDATE audit_events SET data = $1::jsonb, prev_hash = $2, hash = $3 WHERE seq = $4",
                data, prev, hash, e.Seq);
            prev = hash;
        }
        var after = await VerifyAsync(db);

        Assert.True(after.Valid);
        Assert.NotEqual(before.HeadHash, after.HeadHash);
    }
}
