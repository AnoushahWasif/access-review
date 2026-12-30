using System.Text.Json;
using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using AccessReview.Worker;
using Microsoft.Extensions.DependencyInjection;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.Audit;

/// <summary>The log's latest hash kept outside the database (#4), and what only it can show.</summary>
public sealed class AuditAnchorTests : IDisposable
{
    private readonly PostgresFixture _postgres;
    private readonly string _folder = Directory.CreateTempSubdirectory("anchors").FullName;
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 29, 9, 0, 0, TimeSpan.Zero));

    public AuditAnchorTests(PostgresFixture postgres) => _postgres = postgres;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AuditAnchors Anchors => new(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private async Task<TestDatabase> LogAsync(int events)
    {
        var db = await (await _postgres.CreateDatabaseAsync()).MigrateAsync();
        for (var i = 1; i <= events; i++)
        {
            await WriteCommittedAsync(db, "user.disabled", new { i });
        }
        return db;
    }

    private async Task<AnchorRun> RunAsync(TestDatabase db)
    {
        await using var context = Context(db);
        return await new AuditAnchorWriter(context, Anchors, _clock).RunAsync(Ct);
    }

    private async Task<(ChainReport Chain, AnchorReport Anchors)> VerifyAsync(TestDatabase db)
    {
        await using var context = Context(db);
        return await AuditChain.VerifyAsync(context, Anchors.Read(), Ct);
    }

    /// <summary>What the database's owner can do: change one event and recompute every hash after it.</summary>
    private static async Task RewriteAsync(TestDatabase db, string newFirstData)
    {
        var chain = await ChainAsync(db);
        await using var owner = await db.OpenAsMigratorAsync();
        var prev = AuditHash.Genesis();
        foreach (var e in chain)
        {
            var data = e == chain[0] ? newFirstData : e.Data;
            var forged = new AuditEvent
            {
                Id = e.Id,
                At = e.At,
                ActorUserId = e.ActorUserId,
                Action = e.Action,
                TargetType = e.TargetType,
                TargetId = e.TargetId,
                Data = data,
                PrevHash = prev,
            };
            var hash = AuditHash.Compute(forged);
            await Sql.ExecAsync(owner, "UPDATE audit_events SET data = $1::jsonb, prev_hash = $2, hash = $3 WHERE seq = $4", data, prev, hash, e.Seq);
            prev = hash;
        }
    }

    [Fact]
    public async Task OneIsSavedADayAndNeverReplaced()
    {
        var db = await LogAsync(2);

        var first = await RunAsync(db);
        await WriteCommittedAsync(db, "user.enabled");
        _clock.Advance(TimeSpan.FromHours(14));
        var sameDay = await RunAsync(db);
        _clock.Advance(TimeSpan.FromHours(2));
        var nextDay = await RunAsync(db);

        var chain = await ChainAsync(db);
        Assert.Equal((chain[1].Seq, Convert.ToHexStringLower(chain[1].Hash)), (first.Written!.Seq, first.Written.Hash));
        Assert.Null(sameDay.Written);
        Assert.Equal(chain[2].Seq, nextDay.Written!.Seq);
        Assert.Null(nextDay.Mismatch);
        Assert.Equal("audit-head-2026-12-29.json audit-head-2026-12-30.json",
            string.Join(' ', Directory.GetFiles(_folder).Select(Path.GetFileName).Order(StringComparer.Ordinal)));
        Assert.False(Anchors.Write(new DateOnly(2026, 12, 29), nextDay.Written));
        Assert.Equal(first.Written, Anchors.Read()[0].Anchor);
    }

    [Fact]
    public async Task AnEmptyLogHasNothingToSave()
    {
        var db = await LogAsync(0);

        Assert.Equal(new AnchorRun(null, null), await RunAsync(db));

        Assert.Empty(Directory.GetFiles(_folder));
        var (chain, anchors) = await VerifyAsync(db);
        Assert.True(chain.Valid);
        Assert.Null(anchors.Latest);
        Assert.Empty(anchors.Problems);
    }

    [Fact]
    public async Task TwoWorkersAtOnceSaveOne()
    {
        var db = await LogAsync(1);

        // Many days, because one try rarely hits the moment between looking for the file and saving it.
        for (var day = 1; day <= 40; day++)
        {
            var runs = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => RunAsync(db), Ct)));

            Assert.Single(runs, r => r.Written is not null);
            Assert.Equal(day, Directory.GetFiles(_folder).Length);
            _clock.Advance(TimeSpan.FromDays(1));
        }
    }

    [Fact]
    public async Task AConsistentRewriteFoolsTheChainButNotTheAnchor()
    {
        var db = await LogAsync(3);
        await RunAsync(db);
        await WriteCommittedAsync(db, "user.enabled");

        await RewriteAsync(db, """{"i": 99}""");

        var (chain, anchors) = await VerifyAsync(db);
        Assert.True(chain.Valid);
        Assert.Equal((0, "rewritten"), (anchors.Matching, Assert.Single(anchors.Problems).Reason));
        // The worker notices the next day, says so, and keeps the proof next to the new hash.
        _clock.Advance(TimeSpan.FromDays(1));
        var next = await RunAsync(db);
        Assert.NotNull(next.Mismatch);
        Assert.NotNull(next.Written);
        Assert.Equal((1, 1), ((await VerifyAsync(db)).Anchors.Matching, (await VerifyAsync(db)).Anchors.Problems.Count));
    }

    [Fact]
    public async Task ACutOffTailIsFound()
    {
        var db = await LogAsync(3);
        await RunAsync(db);
        await using (var owner = await db.OpenAsMigratorAsync())
        {
            await Sql.ExecAsync(owner, "DELETE FROM audit_events WHERE seq = (SELECT max(seq) FROM audit_events)");
        }

        var (chain, anchors) = await VerifyAsync(db);

        Assert.True(chain.Valid);
        Assert.Equal("cut_short", Assert.Single(anchors.Problems).Reason);
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.NotNull((await RunAsync(db)).Mismatch);
    }

    [Fact]
    public async Task PastABreakNothingIsClaimed()
    {
        var db = await LogAsync(3);
        await RunAsync(db);
        await using (var owner = await db.OpenAsMigratorAsync())
        {
            await Sql.ExecAsync(owner, "UPDATE audit_events SET data = '{\"i\": 9}' WHERE seq = (SELECT min(seq) + 1 FROM audit_events)");
        }

        var (chain, anchors) = await VerifyAsync(db);

        Assert.False(chain.Valid);
        Assert.Equal((0, 0), (anchors.Matching, anchors.Problems.Count));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"seq":1,"hash":"abc","at":"2026-12-28T00:00:00Z"}""")]
    [InlineData("""{"seq":"one"}""")]
    [InlineData("too long")]
    public async Task ADamagedFileIsReportedNotSkipped(string content)
    {
        var db = await LogAsync(1);
        await RunAsync(db);
        await File.WriteAllTextAsync(Path.Combine(_folder, "audit-head-2026-12-28.json"),
            content == "too long" ? new string(' ', 5000) : content, Ct);

        var (_, anchors) = await VerifyAsync(db);

        Assert.Equal(1, anchors.Matching);
        Assert.Equal(new AnchorProblem("audit-head-2026-12-28.json", null, "unreadable"), Assert.Single(anchors.Problems));
    }

    [Fact]
    public async Task TheCheckInTheAppComparesThem()
    {
        var db = await LogAsync(2);
        await RunAsync(db);
        await using var app = new AuthTestApp(db, settings: [("App:AnchorDirectory", _folder)]);
        await app.CreateUserAsync("auditor@example.test", Roles.Auditor);
        using var auditor = app.Browser();
        await auditor.SignInAsync("auditor@example.test");

        var intact = await CheckAsync(auditor);
        await RewriteAsync(db, """{"i": 99}""");
        var rewritten = await CheckAsync(auditor);

        Assert.True(intact.GetProperty("valid").GetBoolean());
        Assert.Equal(1, intact.GetProperty("anchors").GetProperty("matching").GetInt32());
        Assert.False(rewritten.GetProperty("valid").GetBoolean());
        Assert.Equal(JsonValueKind.Null, rewritten.GetProperty("brokenAt").ValueKind);
        Assert.Equal("rewritten", rewritten.GetProperty("anchors").GetProperty("problems")[0].GetProperty("reason").GetString());
    }

    [Fact]
    public async Task WithoutAFolderTheAppSaysNoneAreKept()
    {
        await using var app = new AuthTestApp(await LogAsync(1));
        await app.CreateUserAsync("auditor@example.test", Roles.Auditor);
        using var auditor = app.Browser();
        await auditor.SignInAsync("auditor@example.test");

        var report = await CheckAsync(auditor);

        Assert.True(report.GetProperty("valid").GetBoolean());
        Assert.Equal(JsonValueKind.Null, report.GetProperty("anchors").ValueKind);
    }

    private static async Task<JsonElement> CheckAsync(HttpClient browser)
    {
        using var response = await browser.GetAsync(Browsing.Url("/api/v1/audit-events/verify"), Ct);
        return await response.JsonAsync();
    }

    [Fact]
    public void AFolderThatDisappearedIsAProblemNotAnEmptyOne()
    {
        var gone = new AuditAnchors(Path.Combine(_folder, "gone"));

        Assert.Null(Assert.Single(gone.Read()).Anchor);
    }

    [Fact]
    public void TheWorkerStopsAtStartupIfItCantWriteThere()
    {
        Assert.Empty(new ServiceCollection().AddAuditAnchors(null));
        Assert.Empty(new ServiceCollection().AddAuditAnchors(" "));
        Assert.NotEmpty(new ServiceCollection().AddAuditAnchors(_folder));
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddAuditAnchors(Path.Combine(_folder, "missing")));
        Assert.Empty(Directory.GetFiles(_folder));
    }
}
