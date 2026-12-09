using System.Net;
using System.Text;
using System.Text.Json;
using AccessReview.Core.Audit;
using AccessReview.Core.Csv;
using AccessReview.Core.Remediations;
using AccessReview.Core.Systems;
using AccessReview.Core.Uploads;
using AccessReview.Tests.Database;
using Microsoft.EntityFrameworkCore;
using static AccessReview.Tests.Audit.AuditDb;
using static AccessReview.Tests.Reviews.ReviewSetup;

namespace AccessReview.Tests.Reviews;

/// <summary>R2 for a CSV system: each upload is a sync that verifies or reopens remediations.</summary>
public sealed class VerificationTests(PostgresFixture postgres)
{
    private const string Sam = "A1,sam,,ReadOnly,,\nA1,sam,,Admin,true,\n";
    private const string Kim = "A2,kim,,ReadOnly,,\n";
    private const string Bot = "A3,old-bot,,ReadOnly,,\n";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Kim's and old-bot's ReadOnly are revoked and the campaign closed: two open remediations, owned by the Admin.</summary>
    private static async Task CloseAsync(ReviewSetup s)
    {
        foreach (var (item, decision) in new[] { (s.Plain, "keep"), (s.Plain2, "revoke"), (s.Flagged, "revoke") })
        {
            using var decided = await DecideAsync(s.Lead, item, await ETagAsync(s.Lead, item), decision);
            Is(HttpStatusCode.OK, decided);
        }
        using var close = await PostAsync(s.Admin, $"/api/v1/campaigns/{s.Campaign}/close", new { reason = "Privileged item left open" });
        Is(HttpStatusCode.OK, close);
    }

    private static async Task<ImportOutcome> UploadAsync(ReviewSetup s, string rows, bool confirm = true)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("account_id,login,email,entitlement,privileged,last_login\n" + rows));
        var parsed = SystemFile.Parse(CsvReader.Read(stream, SystemFile.Columns));
        await using var context = Context(s.App.Db);
        return await new SystemImport(context, new AuditLog(context, TimeProvider.System), TimeProvider.System)
            .ApplyAsync(s.System, parsed, new string('b', 64), confirm, s.AdminId, Ct);
    }

    private static async Task<Remediation> RemediationAsync(ReviewSetup s, Guid item)
    {
        await using var context = Context(s.App.Db);
        return await context.Remediations.AsNoTracking().SingleAsync(r => r.CampaignItemId == item, Ct);
    }

    private static async Task<Guid> LatestRunAsync(ReviewSetup s)
    {
        await using var context = Context(s.App.Db);
        return await context.SyncRuns.OrderByDescending(r => r.StartedAt).Select(r => r.Id).FirstAsync(Ct);
    }

    private static async Task<HttpResponseMessage> DoneAsync(ReviewSetup s, Guid item) =>
        await PostAsync(s.Admin, $"/api/v1/remediations/{(await RemediationAsync(s, item)).Id}/done", new { });

    private static (int Verified, int Reopened) Counted(ImportOutcome outcome) =>
        (outcome.Counts[RemediationCheck.VerifiedCount], outcome.Counts[RemediationCheck.ReopenedCount]);

    [Fact]
    public async Task MarkedDoneButStillThereReopensThenVerifiesOnceItIsGone()
    {
        await using var s = await CreateAsync(postgres);
        await CloseAsync(s);
        using (var done = await DoneAsync(s, s.Plain2))
        {
            Is(HttpStatusCode.OK, done);
        }

        var stillThere = await UploadAsync(s, Sam + Kim + Bot);

        Assert.Equal((0, 1), Counted(stillThere));
        var reopened = await RemediationAsync(s, s.Plain2);
        Assert.Equal((Remediation.Open, 1, (DateTimeOffset?)null), (reopened.Status, reopened.TimesReopened, reopened.MarkedDoneAt));
        var untouched = await RemediationAsync(s, s.Flagged);
        Assert.Equal((Remediation.Open, 0), (untouched.Status, untouched.TimesReopened));

        var gone = await UploadAsync(s, Sam + Bot);

        Assert.Equal((1, 0), Counted(gone));
        var verified = await RemediationAsync(s, s.Plain2);
        Assert.Equal((Remediation.Verified, (Guid?)await LatestRunAsync(s), 1), (verified.Status, verified.VerifiedBySyncId, verified.TimesReopened));
        Assert.NotNull(verified.VerifiedAt);
        var events = (await ChainAsync(s.App.Db)).Where(e => e.Action.StartsWith("remediation.", StringComparison.Ordinal)).ToList();
        Assert.Equal("remediation.marked_done remediation.reopened remediation.verified", string.Join(' ', events.Select(e => e.Action)));
        Assert.All(events, e => Assert.Equal((s.AdminId, verified.Id), (e.ActorUserId, e.TargetId)));
        using var data = JsonDocument.Parse(events[2].Data);
        Assert.Equal(verified.VerifiedBySyncId, data.RootElement.GetProperty("syncRunId").GetGuid());
        Assert.False(data.RootElement.GetProperty("wasMarkedDone").GetBoolean());
    }

    [Fact]
    public async Task AccessGoneBeforeAnyoneMarksItDoneIsStillVerified()
    {
        await using var s = await CreateAsync(postgres);
        await CloseAsync(s);

        var outcome = await UploadAsync(s, Sam);

        Assert.Equal((2, 0), Counted(outcome));
        var bot = await RemediationAsync(s, s.Flagged);
        Assert.Equal(Remediation.Verified, bot.Status);
        using var done = await DoneAsync(s, s.Flagged);
        Is(HttpStatusCode.Conflict, done);
        var verified = Assert.Single(await ChainAsync(s.App.Db), e => e.Action == "remediation.verified" && e.TargetId == bot.Id);
        using var data = JsonDocument.Parse(verified.Data);
        Assert.False(data.RootElement.GetProperty("wasMarkedDone").GetBoolean());
    }

    [Fact]
    public async Task AnOpenRemediationWhoseAccessIsStillThereIsLeftAlone()
    {
        await using var s = await CreateAsync(postgres);
        await CloseAsync(s);

        var outcome = await UploadAsync(s, Sam + Kim + Bot);

        Assert.Equal((0, 0), Counted(outcome));
        var open = await RemediationAsync(s, s.Plain2);
        Assert.Equal((Remediation.Open, 0), (open.Status, open.TimesReopened));
        Assert.DoesNotContain(await ChainAsync(s.App.Db), e => e.Action.StartsWith("remediation.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AVerifiedRemediationStaysVerifiedWhenTheAccessComesBack()
    {
        await using var s = await CreateAsync(postgres);
        await CloseAsync(s);
        await UploadAsync(s, Sam + Bot);
        var provedBy = await LatestRunAsync(s);

        var back = await UploadAsync(s, Sam + Kim + Bot);

        Assert.Equal((0, 0), Counted(back));
        Assert.Equal(1, back.Counts[SystemImport.GrantsReturned]);
        var verified = await RemediationAsync(s, s.Plain2);
        Assert.Equal((Remediation.Verified, (Guid?)provedBy), (verified.Status, verified.VerifiedBySyncId));
    }

    [Fact]
    public async Task AnUploadWaitingForConfirmationVerifiesNothing()
    {
        await using var s = await CreateAsync(postgres);
        await CloseAsync(s);

        // Two of four grants gone at once is over the 20% guard.
        var outcome = await UploadAsync(s, Sam, confirm: false);

        Assert.Equal(ImportStatus.NeedsConfirm, outcome.Status);
        Assert.Equal(Remediation.Open, (await RemediationAsync(s, s.Plain2)).Status);
        Assert.Equal(Remediation.Open, (await RemediationAsync(s, s.Flagged)).Status);
    }

    [Fact]
    public async Task AccessRemovedBeforeTheCampaignClosedVerifiesAtTheNextSync()
    {
        await using var s = await CreateAsync(postgres);
        // Kim's access goes between the snapshot and the decision; the item stays (R2 edge case).
        await UploadAsync(s, Sam + Bot);
        await CloseAsync(s);
        Assert.Equal(Remediation.Open, (await RemediationAsync(s, s.Plain2)).Status);

        var outcome = await UploadAsync(s, Sam + Bot);

        Assert.Equal((1, 0), Counted(outcome));
        Assert.Equal(Remediation.Verified, (await RemediationAsync(s, s.Plain2)).Status);
    }

    [Fact]
    public async Task AnotherSystemsSyncDoesntTouchThisSystemsRemediations()
    {
        await using var s = await CreateAsync(postgres);
        await CloseAsync(s);
        var okta = Guid.CreateVersion7();
        await using (var db = await s.DbAsync())
        {
            await Sql.ExecAsync(db, "INSERT INTO systems (id, name, kind) VALUES ($1, 'Okta', 'csv')", okta);
        }
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("account_id,login,email,entitlement,privileged,last_login\nX1,someone,,User,,\n"));
        var parsed = SystemFile.Parse(CsvReader.Read(stream, SystemFile.Columns));
        await using var context = Context(s.App.Db);

        var outcome = await new SystemImport(context, new AuditLog(context, TimeProvider.System), TimeProvider.System)
            .ApplyAsync(okta, parsed, new string('c', 64), true, s.AdminId, Ct);

        Assert.Equal((0, 0), Counted(outcome));
        Assert.Equal(Remediation.Open, (await RemediationAsync(s, s.Plain2)).Status);
    }

    [Fact]
    public async Task MarkingDoneDuringASyncEndsVerifiedEitherWay()
    {
        await using var s = await CreateAsync(postgres);
        await CloseAsync(s);

        var done = DoneAsync(s, s.Plain2);
        var sync = UploadAsync(s, Sam + Bot);
        await Task.WhenAll(done, sync);

        using var response = await done;
        Assert.Contains(response.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Conflict });
        Assert.Equal(Remediation.Verified, (await RemediationAsync(s, s.Plain2)).Status);
        await using var context = Context(s.App.Db);
        Assert.True((await AuditChain.VerifyAsync(context, Ct)).Valid);
    }
}
