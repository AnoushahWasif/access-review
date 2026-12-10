using System.Net;
using System.Text.Json;
using AccessReview.Core.Accounts;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using Microsoft.EntityFrameworkCore;
using static AccessReview.Tests.Audit.AuditDb;
using static AccessReview.Tests.Reviews.ReviewSetup;

namespace AccessReview.Tests.Reviews;

public sealed class DecisionTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<JsonElement> ListAsync(HttpClient browser, string query = "")
    {
        using var response = await browser.GetAsync(Browsing.Url($"/api/v1/reviews/items{query}"), Ct);
        Is(HttpStatusCode.OK, response);
        return await response.JsonAsync();
    }

    private static string Logins(JsonElement page) =>
        string.Join(' ', page.GetProperty("items").EnumerateArray()
            .Select(i => $"{i.GetProperty("accountLogin").GetString()}:{i.GetProperty("entitlement").GetString()}"));

    [Fact]
    public async Task AReviewerSeesOnlyTheirOwnItems()
    {
        await using var s = await CreateAsync(postgres);

        var mine = await ListAsync(s.Lead);

        Assert.Equal(4, mine.GetProperty("total").GetInt32());
        Assert.Equal("kim:ReadOnly sam:Admin sam:ReadOnly old-bot:ReadOnly", Logins(mine));
        var first = mine.GetProperty("items")[0];
        Assert.Equal(("Q1 review", "active", false), (
            first.GetProperty("campaignName").GetString(), first.GetProperty("campaignStatus").GetString(), first.GetProperty("overdue").GetBoolean()));
        Assert.StartsWith("\"", first.GetProperty("etag").GetString(), StringComparison.Ordinal);
        Assert.Equal(0, (await ListAsync(s.Other)).GetProperty("total").GetInt32());
        Assert.Equal(0, (await ListAsync(s.Admin)).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task TheListFiltersByStateAndCampaign()
    {
        await using var s = await CreateAsync(postgres);
        using (var kept = await DecideAsync(s.Lead, s.Plain, await ETagAsync(s.Lead, s.Plain), "keep"))
        {
            Is(HttpStatusCode.OK, kept);
        }

        Assert.Equal("sam:ReadOnly", Logins(await ListAsync(s.Lead, "?state=decided")));
        Assert.Equal(3, (await ListAsync(s.Lead, "?state=open")).GetProperty("total").GetInt32());
        Assert.Equal(4, (await ListAsync(s.Lead, $"?campaignId={s.Campaign}")).GetProperty("total").GetInt32());
        Assert.Equal(0, (await ListAsync(s.Lead, $"?campaignId={Guid.CreateVersion7()}")).GetProperty("total").GetInt32());
        Assert.Equal(1, (await ListAsync(s.Lead, "?pageSize=1&page=2")).GetProperty("items").GetArrayLength());
    }

    [Theory]
    [InlineData("?pageSize=0")]
    [InlineData("?pageSize=201")]
    [InlineData("?page=0")]
    [InlineData("?state=maybe")]
    public async Task BadListQueriesAre400(string query)
    {
        await using var s = await CreateAsync(postgres);

        using var response = await s.Lead.GetAsync(Browsing.Url($"/api/v1/reviews/items{query}"), Ct);

        Is(HttpStatusCode.BadRequest, response);
    }

    [Fact]
    public async Task OpenItemsPastTheDueDateAreOverdue()
    {
        await using var s = await CreateAsync(postgres, dueInDays: -1);
        using (var kept = await DecideAsync(s.Lead, s.Plain, await ETagAsync(s.Lead, s.Plain), "keep"))
        {
            Is(HttpStatusCode.OK, kept);
        }

        Assert.False((await MyItemAsync(s.Lead, s.Plain)).GetProperty("overdue").GetBoolean());
        Assert.True((await MyItemAsync(s.Lead, s.Plain2)).GetProperty("overdue").GetBoolean());
    }

    [Fact]
    public async Task ADraftsItemsAreHiddenAndCantBeDecided()
    {
        await using var s = await CreateAsync(postgres, status: "draft");

        Assert.Equal(0, (await ListAsync(s.Lead)).GetProperty("total").GetInt32());
        using var response = await DecideAsync(s.Lead, s.Plain, "\"1\"", "keep");
        Is(HttpStatusCode.NotFound, response);
    }

    [Fact]
    public async Task ADecisionIsSavedAuditedAndGivesANewETag()
    {
        await using var s = await CreateAsync(postgres);
        var etag = await ETagAsync(s.Lead, s.Plain);

        using var kept = await DecideAsync(s.Lead, s.Plain, etag, "keep");
        Is(HttpStatusCode.OK, kept);
        var newETag = kept.Headers.ETag!.ToString();
        Assert.NotEqual(etag, newETag);
        Assert.Equal(newETag, await ETagAsync(s.Lead, s.Plain));
        var body = await kept.JsonAsync();
        Assert.Equal(("keep", s.LeadId), (body.GetProperty("decision").GetString(), body.GetProperty("decidedBy").GetGuid()));

        // A change of mind, from the new ETag.
        using var revoked = await DecideAsync(s.Lead, s.Plain, newETag, "revoke", "  Moved to another team  ");
        Is(HttpStatusCode.OK, revoked);

        await using var context = Context(s.App.Db);
        var item = await context.CampaignItems.AsNoTracking().SingleAsync(i => i.Id == s.Plain, Ct);
        Assert.Equal(("revoke", "Moved to another team", s.LeadId), (item.Decision, item.Reason, item.DecidedBy));
        var events = (await ChainAsync(s.App.Db)).Where(e => e.Action == "campaign_item.decided").ToList();
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal((s.LeadId, s.Plain), (e.ActorUserId, e.TargetId)));
        using var last = JsonDocument.Parse(events[1].Data);
        Assert.Equal(("revoke", "keep"), (last.RootElement.GetProperty("decision").GetString(), last.RootElement.GetProperty("previous").GetString()));
    }

    [Fact]
    public async Task ASecondTabWithTheSameETagGets409AndTheCurrentDecision()
    {
        await using var s = await CreateAsync(postgres);
        var etag = await ETagAsync(s.Lead, s.Plain);

        using var first = await DecideAsync(s.Lead, s.Plain, etag, "keep");
        using var second = await DecideAsync(s.Lead, s.Plain, etag, "revoke");

        Is(HttpStatusCode.OK, first);
        Is(HttpStatusCode.Conflict, second);
        var current = (await second.JsonAsync()).GetProperty("current");
        Assert.Equal(("keep", first.Headers.ETag!.ToString()), (current.GetProperty("decision").GetString(), current.GetProperty("etag").GetString()));
        await using var context = Context(s.App.Db);
        Assert.Equal("keep", (await context.CampaignItems.SingleAsync(i => i.Id == s.Plain, Ct)).Decision);
    }

    [Fact]
    public async Task TwoDecisionsAtTheSameMomentLetExactlyOneThrough()
    {
        await using var s = await CreateAsync(postgres);
        var etag = await ETagAsync(s.Lead, s.Plain);

        var responses = await Task.WhenAll(
            DecideAsync(s.Lead, s.Plain, etag, "keep"),
            DecideAsync(s.Lead, s.Plain, etag, "revoke"));

        Assert.Equal("Conflict OK", string.Join(' ', responses.Select(r => r.StatusCode.ToString()).Order(StringComparer.Ordinal)));
        foreach (var response in responses)
        {
            response.Dispose();
        }
        Assert.Single(await ChainAsync(s.App.Db), e => e.Action == "campaign_item.decided");
    }

    [Fact]
    public async Task SomeoneElsesItemIs404()
    {
        await using var s = await CreateAsync(postgres);
        var etag = await ETagAsync(s.Lead, s.Plain);

        using var other = await DecideAsync(s.Other, s.Plain, etag, "revoke");
        using var admin = await DecideAsync(s.Admin, s.Plain, etag, "revoke");
        using var unknown = await DecideAsync(s.Lead, Guid.CreateVersion7(), etag, "revoke");

        Is(HttpStatusCode.NotFound, other);
        Is(HttpStatusCode.NotFound, admin);
        Is(HttpStatusCode.NotFound, unknown);
        await using var context = Context(s.App.Db);
        Assert.Null((await context.CampaignItems.SingleAsync(i => i.Id == s.Plain, Ct)).Decision);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("*")]
    [InlineData("W/\"1\"")]
    [InlineData("1")]
    [InlineData("\"-1\"")]
    public async Task WithoutAUsableIfMatchIs428(string? ifMatch)
    {
        await using var s = await CreateAsync(postgres);

        using var response = await DecideAsync(s.Lead, s.Plain, ifMatch, "keep");

        Is(HttpStatusCode.PreconditionRequired, response);
    }

    [Theory]
    [InlineData(nameof(ReviewSetup.Flagged), null)]
    [InlineData(nameof(ReviewSetup.Privileged), null)]
    [InlineData(nameof(ReviewSetup.Privileged), "   ")]
    public async Task KeepingFlaggedOrPrivilegedAccessWithoutAReasonIs422(string which, string? reason)
    {
        await using var s = await CreateAsync(postgres);
        var id = which == nameof(ReviewSetup.Flagged) ? s.Flagged : s.Privileged;

        using var response = await DecideAsync(s.Lead, id, await ETagAsync(s.Lead, id), "keep", reason);

        Is(HttpStatusCode.UnprocessableEntity, response);
        Assert.DoesNotContain(await ChainAsync(s.App.Db), e => e.Action == "campaign_item.decided");
    }

    [Fact]
    public async Task FlaggedAccessCanBeKeptWithAReasonOrRevokedWithout()
    {
        await using var s = await CreateAsync(postgres);

        using var kept = await DecideAsync(s.Lead, s.Privileged, await ETagAsync(s.Lead, s.Privileged), "keep", "On-call admin");
        using var revoked = await DecideAsync(s.Lead, s.Flagged, await ETagAsync(s.Lead, s.Flagged), "revoke");

        Is(HttpStatusCode.OK, kept);
        Is(HttpStatusCode.OK, revoked);
    }

    [Theory]
    [InlineData("maybe", null)]
    [InlineData("not_reviewed", null)]
    [InlineData("keep", "long")]
    [InlineData("revoke", "bad\0byte")]
    public async Task BadDecisionsAre400(string decision, string? reason)
    {
        await using var s = await CreateAsync(postgres);

        using var response = await DecideAsync(s.Lead, s.Plain, await ETagAsync(s.Lead, s.Plain), decision,
            reason == "long" ? new string('x', 2001) : reason);

        Is(HttpStatusCode.BadRequest, response);
    }

    [Fact]
    public async Task AClosedCampaignIs409()
    {
        await using var s = await CreateAsync(postgres);
        var etag = await ETagAsync(s.Lead, s.Plain);
        await using (var db = await s.DbAsync())
        {
            await Sql.ExecAsync(db, "UPDATE campaign_items SET decision = 'not_reviewed', decided_at = now() WHERE campaign_id = $1", s.Campaign);
            await Sql.ExecAsync(db, "UPDATE campaigns SET status = 'closed', closed_at = now(), closed_by = $2 WHERE id = $1", s.Campaign, s.AdminId);
        }

        using var response = await DecideAsync(s.Lead, s.Plain, etag, "revoke");

        Is(HttpStatusCode.Conflict, response);
        Assert.Equal("closed", (await MyItemAsync(s.Lead, s.Plain)).GetProperty("campaignStatus").GetString());
    }

    [Fact]
    public async Task AnItemAboutTheReviewersOwnAccessIs409()
    {
        await using var s = await CreateAsync(postgres);
        var etag = await ETagAsync(s.Lead, s.Plain);
        // Sam turns out to be the lead's own login, linked after the snapshot.
        await using (var db = await s.DbAsync())
        {
            await Sql.ExecAsync(db, "UPDATE people SET user_id = $2 WHERE id = $1", s.Sam, s.LeadId);
        }

        using var response = await DecideAsync(s.Lead, s.Plain, etag, "keep");

        Is(HttpStatusCode.Conflict, response);
        Assert.Contains("own access", (await response.JsonAsync()).GetProperty("title").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAuditorCantDecideItemsTheyStillHold()
    {
        await using var s = await CreateAsync(postgres);
        var etag = await ETagAsync(s.Lead, s.Plain);
        // Made an Auditor after the snapshot assigned them items, then signed in again.
        await s.App.WithUserAsync(s.LeadId, (users, u) => { u.Role = Roles.Auditor; return users.UpdateAsync(u); });
        using var auditor = s.App.Browser();
        await auditor.SignInAsync("lead@example.test");

        using var decided = await DecideAsync(auditor, s.Plain, etag, "keep");
        using var bulk = await PostAsync(auditor, "/api/v1/reviews/items/bulk-keep", new { itemIds = new[] { s.Plain2 } });

        Is(HttpStatusCode.Forbidden, decided);
        Is(HttpStatusCode.Forbidden, bulk);
        await using var context = Context(s.App.Db);
        Assert.False(await context.CampaignItems.AnyAsync(i => i.CampaignId == s.Campaign && i.Decision != null, Ct));
        Assert.DoesNotContain(await ChainAsync(s.App.Db), e => e.Action == "campaign_item.decided");
    }
}
