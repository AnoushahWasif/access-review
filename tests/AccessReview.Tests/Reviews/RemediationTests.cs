using System.Net;
using System.Net.Http.Json;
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

    private static async Task<HttpResponseMessage> ReassignAsync(HttpClient browser, Guid id, Guid? ownerUserId, string? reason)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, Browsing.Url($"/api/v1/remediations/{id}/owner"))
        {
            Content = JsonContent.Create(new { ownerUserId, reason }),
        };
        request.Headers.Add("X-XSRF-TOKEN", await browser.SignedInCsrfAsync());
        return await browser.SendAsync(request, Ct);
    }

    private static async Task<JsonElement> AsAdminAsync(ReviewSetup s, Guid remediation) =>
        (await ListAsync(s.Admin)).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == remediation);

    [Fact]
    public async Task ARemediationWhoseOwnerLeftIsFlaggedAndAnAdminHandsItOver()
    {
        var closed = await ClosedAsync();
        await using var s = closed.Setup;
        var remediation = closed.Remediation;
        await using (var db = await s.DbAsync())
        {
            await Sql.ExecAsync(db, "UPDATE users SET disabled_at = now() WHERE id = $1", s.OtherId);
        }

        var stuck = await AsAdminAsync(s, remediation);
        Assert.True(stuck.GetProperty("needsOwner").GetBoolean());
        Assert.Equal("other@example.test", stuck.GetProperty("ownerEmail").GetString());

        using var moved = await ReassignAsync(s.Admin, remediation, s.LeadId, "Other left the company on 1 Dec");
        Is(HttpStatusCode.OK, moved);
        var body = await moved.JsonAsync();
        Assert.Equal((s.LeadId, "lead@example.test", false), (
            body.GetProperty("ownerUserId").GetGuid(), body.GetProperty("ownerEmail").GetString(), body.GetProperty("needsOwner").GetBoolean()));

        using var done = await DoneAsync(s.Lead, remediation);
        Is(HttpStatusCode.OK, done);
        var reassigned = Assert.Single(await ChainAsync(s.App.Db), e => e.Action == "remediation.reassigned");
        Assert.Equal((s.AdminId, remediation), (reassigned.ActorUserId, reassigned.TargetId));
        var data = JsonDocument.Parse(reassigned.Data).RootElement;
        Assert.Equal((s.OtherId, s.LeadId, "Other left the company on 1 Dec"), (
            data.GetProperty("from").GetGuid(), data.GetProperty("to").GetGuid(), data.GetProperty("reason").GetString()));
    }

    [Fact]
    public async Task ARemediationWithNoOwnerIsFlaggedUntilSomeoneHasIt()
    {
        var closed = await ClosedAsync();
        await using var s = closed.Setup;
        var remediation = closed.Remediation;
        await using (var db = await s.DbAsync())
        {
            await Sql.ExecAsync(db, "UPDATE remediations SET owner_user_id = NULL WHERE id = $1", remediation);
        }

        var stuck = await AsAdminAsync(s, remediation);
        Assert.True(stuck.GetProperty("needsOwner").GetBoolean());
        Assert.Equal(JsonValueKind.Null, stuck.GetProperty("ownerEmail").ValueKind);

        using var moved = await ReassignAsync(s.Admin, remediation, s.AdminId, "System had no owner at close");
        Is(HttpStatusCode.OK, moved);
        using var done = await DoneAsync(s.Admin, remediation);
        Is(HttpStatusCode.OK, done);
        var data = JsonDocument.Parse(Assert.Single(await ChainAsync(s.App.Db), e => e.Action == "remediation.reassigned").Data).RootElement;
        Assert.Equal(JsonValueKind.Null, data.GetProperty("from").ValueKind);
    }

    [Fact]
    public async Task AMarkedDoneRemediationIsNotFlagged()
    {
        var closed = await ClosedAsync();
        await using var s = closed.Setup;
        using (var done = await DoneAsync(s.Other, closed.Remediation))
        {
            Is(HttpStatusCode.OK, done);
        }
        await using (var db = await s.DbAsync())
        {
            await Sql.ExecAsync(db, "UPDATE users SET disabled_at = now() WHERE id = $1", s.OtherId);
        }

        Assert.False((await AsAdminAsync(s, closed.Remediation)).GetProperty("needsOwner").GetBoolean());
    }

    [Fact]
    public async Task HandingOverIsRefusedWhenItCantHelp()
    {
        var closed = await ClosedAsync();
        await using var s = closed.Setup;
        var remediation = closed.Remediation;
        var (auditor, _) = await s.App.CreateUserAsync("auditor@example.test", Roles.Auditor);
        var (gone, _) = await s.App.CreateUserAsync("gone@example.test", Roles.Member);
        await using (var db = await s.DbAsync())
        {
            await Sql.ExecAsync(db, "UPDATE users SET disabled_at = now() WHERE id = $1", gone.Id);
            // Kim, whose access Plain2 removes, signs in as lead.
            await Sql.ExecAsync(db, "UPDATE people SET user_id = $1 WHERE email = 'kim@example.test'", s.LeadId);
        }

        using var noReason = await ReassignAsync(s.Admin, remediation, s.AdminId, "  ");
        using var noOwner = await ReassignAsync(s.Admin, remediation, null, "reason");
        using var longReason = await ReassignAsync(s.Admin, remediation, s.AdminId, new string('x', 2001));
        using var toAuditor = await ReassignAsync(s.Admin, remediation, auditor.Id, "reason");
        using var toDisabled = await ReassignAsync(s.Admin, remediation, gone.Id, "reason");
        using var toNobody = await ReassignAsync(s.Admin, remediation, Guid.CreateVersion7(), "reason");
        using var toThemselves = await ReassignAsync(s.Admin, remediation, s.LeadId, "reason");
        using var unknown = await ReassignAsync(s.Admin, Guid.CreateVersion7(), s.AdminId, "reason");
        using var unchanged = await ReassignAsync(s.Admin, remediation, s.OtherId, "reason");

        Assert.Equal(
            "BadRequest BadRequest BadRequest BadRequest BadRequest BadRequest Conflict NotFound OK",
            string.Join(' ', new[] { noReason, noOwner, longReason, toAuditor, toDisabled, toNobody, toThemselves, unknown, unchanged }
                .Select(r => r.StatusCode)));
        Assert.Equal("That user is the person whose access this is", (await toThemselves.JsonAsync()).GetProperty("title").GetString());
        Assert.Equal(s.OtherId, (await AsAdminAsync(s, remediation)).GetProperty("ownerUserId").GetGuid());
        Assert.DoesNotContain(await ChainAsync(s.App.Db), e => e.Action == "remediation.reassigned");
    }

    [Fact]
    public async Task AVerifiedRemediationCantBeHandedOver()
    {
        var closed = await ClosedAsync();
        await using var s = closed.Setup;
        await using (var db = await s.DbAsync())
        {
            await Sql.ExecAsync(db, """
                UPDATE remediations SET status = 'verified', verified_at = now(),
                    verified_by_sync_id = (SELECT snapshot_sync_id FROM campaign_systems WHERE campaign_id = $2)
                WHERE id = $1
                """, closed.Remediation, s.Campaign);
        }

        using var response = await ReassignAsync(s.Admin, closed.Remediation, s.LeadId, "reason");

        Is(HttpStatusCode.Conflict, response);
        Assert.False((await AsAdminAsync(s, closed.Remediation)).GetProperty("needsOwner").GetBoolean());
    }

    [Fact]
    public async Task OnlyAdminsHandOver()
    {
        var closed = await ClosedAsync();
        await using var s = closed.Setup;

        using var owner = await ReassignAsync(s.Other, closed.Remediation, s.LeadId, "reason");

        Is(HttpStatusCode.Forbidden, owner);
    }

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
