using System.Net;
using System.Text.Json;
using AccessReview.Core.Accounts;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using Microsoft.EntityFrameworkCore;
using static AccessReview.Tests.Audit.AuditDb;
using static AccessReview.Tests.Reviews.ReviewSetup;

namespace AccessReview.Tests.Reviews;

public sealed class RemediationTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>"other" owns the system; Plain2 and Flagged are revoked and the campaign is closed.</summary>
    private async Task<(ReviewSetup Setup, Guid Remediation)> ClosedAsync()
    {
        var s = await CreateAsync(postgres);
        await using (var db = await s.DbAsync())
        {
            await Sql.ExecAsync(db, "UPDATE systems SET owner_user_id = $2 WHERE id = $1", s.System, s.OtherId);
        }
        foreach (var (item, decision) in new[] { (s.Plain, "keep"), (s.Plain2, "revoke"), (s.Flagged, "revoke") })
        {
            using var decided = await DecideAsync(s.Lead, item, await ETagAsync(s.Lead, item), decision);
            Is(HttpStatusCode.OK, decided);
        }
        using (var close = await PostAsync(s.Admin, $"/api/v1/campaigns/{s.Campaign}/close", new { reason = "Privileged item left open" }))
        {
            Is(HttpStatusCode.OK, close);
        }
        await using var context = Context(s.App.Db);
        return (s, await context.Remediations.Where(r => r.CampaignItemId == s.Plain2).Select(r => r.Id).SingleAsync(Ct));
    }

    private static async Task<JsonElement> ListAsync(HttpClient browser, string query = "")
    {
        using var response = await browser.GetAsync(Browsing.Url($"/api/v1/remediations{query}"), Ct);
        Is(HttpStatusCode.OK, response);
        return await response.JsonAsync();
    }

    private static Task<HttpResponseMessage> DoneAsync(HttpClient browser, Guid id) =>
        PostAsync(browser, $"/api/v1/remediations/{id}/done", new { });

    [Fact]
    public async Task OwnersSeeTheirOwnAndAdminsAndAuditorsSeeAll()
    {
        var closed = await ClosedAsync();
        await using var s = closed.Setup;
        var (_, auditorKey) = await s.App.CreateUserAsync("auditor@example.test", Roles.Auditor);
        using var auditor = s.App.Browser();
        await auditor.SignInAsync("auditor@example.test", auditorKey);

        var owner = await ListAsync(s.Other);

        Assert.Equal(2, owner.GetProperty("total").GetInt32());
        var first = owner.GetProperty("items")[0];
        Assert.Equal(("AWS", "kim", "open", s.OtherId, false), (
            first.GetProperty("systemName").GetString(), first.GetProperty("accountLogin").GetString(),
            first.GetProperty("status").GetString(), first.GetProperty("ownerUserId").GetGuid(), first.GetProperty("overdue").GetBoolean()));
        Assert.Equal(0, (await ListAsync(s.Lead)).GetProperty("total").GetInt32());
        Assert.Equal(2, (await ListAsync(s.Admin)).GetProperty("total").GetInt32());
        Assert.Equal(2, (await ListAsync(auditor)).GetProperty("total").GetInt32());
        Assert.Equal(2, (await ListAsync(s.Admin, $"?campaignId={s.Campaign}&status=open")).GetProperty("total").GetInt32());
        Assert.Equal(0, (await ListAsync(s.Admin, "?status=verified")).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task TheOwnerMarksItDoneOnce()
    {
        var closed = await ClosedAsync();
        await using var s = closed.Setup;
        var remediation = closed.Remediation;

        using var done = await DoneAsync(s.Other, remediation);
        using var again = await DoneAsync(s.Other, remediation);

        Is(HttpStatusCode.OK, done);
        Assert.Equal("marked_done", (await done.JsonAsync()).GetProperty("status").GetString());
        Is(HttpStatusCode.Conflict, again);
        var marked = Assert.Single(await ChainAsync(s.App.Db), e => e.Action == "remediation.marked_done");
        Assert.Equal((s.OtherId, remediation), (marked.ActorUserId, marked.TargetId));
    }

    [Fact]
    public async Task OnlyTheOwnerCanMarkIt()
    {
        var closed = await ClosedAsync();
        await using var s = closed.Setup;
        var remediation = closed.Remediation;

        using var admin = await DoneAsync(s.Admin, remediation);
        using var lead = await DoneAsync(s.Lead, remediation);
        using var unknown = await DoneAsync(s.Other, Guid.CreateVersion7());

        Is(HttpStatusCode.NotFound, admin);
        Is(HttpStatusCode.NotFound, lead);
        Is(HttpStatusCode.NotFound, unknown);
        Assert.Equal("open open", string.Join(' ', (await ListAsync(s.Other)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("status").GetString())));
    }

    [Fact]
    public async Task AVerifiedRemediationCantBeMarked()
    {
        var closed = await ClosedAsync();
        await using var s = closed.Setup;
        var remediation = closed.Remediation;
        await using (var db = await s.DbAsync())
        {
            await Sql.ExecAsync(db, """
                UPDATE remediations SET status = 'verified', verified_at = now(),
                    verified_by_sync_id = (SELECT snapshot_sync_id FROM campaign_systems WHERE campaign_id = $2)
                WHERE id = $1
                """, remediation, s.Campaign);
        }

        using var response = await DoneAsync(s.Other, remediation);

        Is(HttpStatusCode.Conflict, response);
    }

    [Fact]
    public async Task AnOpenRemediationPastItsDueDateIsOverdue()
    {
        var closed = await ClosedAsync();
        await using var s = closed.Setup;
        var remediation = closed.Remediation;
        await using (var db = await s.DbAsync())
        {
            await Sql.ExecAsync(db, "UPDATE remediations SET due_on = current_date - 1 WHERE id = $1", remediation);
        }

        var items = (await ListAsync(s.Other)).GetProperty("items").EnumerateArray().ToList();

        Assert.True(items.Single(i => i.GetProperty("id").GetGuid() == remediation).GetProperty("overdue").GetBoolean());
        Assert.False(items.Single(i => i.GetProperty("id").GetGuid() != remediation).GetProperty("overdue").GetBoolean());
    }

    [Theory]
    [InlineData("?status=done")]
    [InlineData("?pageSize=0")]
    [InlineData("?page=0")]
    public async Task BadQueriesAre400(string query)
    {
        await using var s = await CreateAsync(postgres);

        using var response = await s.Admin.GetAsync(Browsing.Url($"/api/v1/remediations{query}"), Ct);

        Is(HttpStatusCode.BadRequest, response);
    }
}
