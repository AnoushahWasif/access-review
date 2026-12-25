using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AccessReview.Core.Accounts;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using static AccessReview.Tests.Audit.AuditDb;
using static AccessReview.Tests.Reviews.ReviewSetup;

namespace AccessReview.Tests.Reviews;

// #102: a reviewer leaves mid-campaign, and an Admin hands on everything they hadn't decided.
public sealed class ReassignAllTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<HttpResponseMessage> MoveAsync(ReviewSetup s, Guid? from, Guid? to, string? reason = "Lead left") =>
        PostAsync(s.Admin, $"/api/v1/campaigns/{s.Campaign}/reassign", new { fromUserId = from, reviewerUserId = to, reason });

    private static async Task<int> HeldByAsync(ReviewSetup s, Guid user)
    {
        var page = await s.Admin.GetFromJsonAsync<JsonElement>(Browsing.Url($"/api/v1/campaigns/{s.Campaign}/items?reviewerUserId={user}"), Ct);
        return page.GetProperty("total").GetInt32();
    }

    private static async Task NothingMovedAsync(ReviewSetup s)
    {
        Assert.Equal(4, await HeldByAsync(s, s.LeadId));
        Assert.DoesNotContain(await ChainAsync(s.App.Db), e => e.Action == "campaign_item.reassigned");
    }

    [Fact]
    public async Task OpenItemsMoveWithAnEventEachAndDecidedOnesStay()
    {
        await using var s = await CreateAsync(postgres);
        using (var decided = await DecideAsync(s.Lead, s.Plain2, await ETagAsync(s.Lead, s.Plain2), "keep"))
        {
            Is(HttpStatusCode.OK, decided);
        }

        using var response = await MoveAsync(s, s.LeadId, s.OtherId, " Lead left ");

        Is(HttpStatusCode.OK, response);
        Assert.Equal(3, (await response.JsonAsync()).GetProperty("moved").GetInt32());
        Assert.Equal((1, 3), (await HeldByAsync(s, s.LeadId), await HeldByAsync(s, s.OtherId)));
        var events = (await ChainAsync(s.App.Db)).Where(e => e.Action == "campaign_item.reassigned").ToList();
        Assert.Equal(new[] { s.Plain, s.Flagged, s.Privileged }.Order(), events.Select(e => e.TargetId!.Value).Order());
        Assert.All(events, e =>
        {
            using var data = JsonDocument.Parse(e.Data);
            Assert.Equal((s.AdminId, s.LeadId, s.OtherId, "Lead left"), (
                e.ActorUserId, data.RootElement.GetProperty("from").GetGuid(), data.RootElement.GetProperty("to").GetGuid(),
                data.RootElement.GetProperty("reason").GetString()));
        });
        var verified = await s.Admin.GetFromJsonAsync<JsonElement>(Browsing.Url("/api/v1/audit-events/verify"), Ct);
        Assert.True(verified.GetProperty("valid").GetBoolean());

        // The new reviewer can decide them, and a second click finds nothing left.
        using var theirs = await DecideAsync(s.Other, s.Plain, await ETagAsync(s.Other, s.Plain), "keep");
        Is(HttpStatusCode.OK, theirs);
        using var again = await MoveAsync(s, s.LeadId, s.OtherId);
        Is(HttpStatusCode.OK, again);
        Assert.Equal(0, (await again.JsonAsync()).GetProperty("moved").GetInt32());
    }

    [Fact]
    public async Task OneItemAboutTheNewReviewerStopsTheWholeMove()
    {
        await using var s = await CreateAsync(postgres);
        await using (var db = await s.DbAsync())
        {
            await Sql.ExecAsync(db, "UPDATE people SET user_id = $2 WHERE id = $1", s.Sam, s.OtherId);
        }

        using var response = await MoveAsync(s, s.LeadId, s.OtherId);

        Is(HttpStatusCode.Conflict, response);
        Assert.Equal(2, (await response.JsonAsync()).GetProperty("ownItems").GetInt32());
        await NothingMovedAsync(s);
    }

    [Fact]
    public async Task BadRequestsMoveNothing()
    {
        await using var s = await CreateAsync(postgres);
        var auditor = (await s.App.CreateUserAsync("auditor@example.test", Roles.Auditor)).User.Id;
        await s.App.WithUserAsync(s.OtherId, (users, u) => { u.DisabledAt = DateTimeOffset.UtcNow; return users.UpdateAsync(u); });

        (Guid? From, Guid? To, string? Reason)[] bad =
        [
            (null, s.AdminId, "Lead left"),
            (s.LeadId, null, "Lead left"),
            (s.LeadId, s.LeadId, "Lead left"),
            (s.LeadId, s.AdminId, "  "),
            (s.LeadId, s.AdminId, new string('x', 2001)),
            (s.LeadId, auditor, "Lead left"),
            (s.LeadId, s.OtherId, "Lead left"),
            (s.LeadId, Guid.CreateVersion7(), "Lead left"),
        ];
        foreach (var (from, to, reason) in bad)
        {
            using var response = await MoveAsync(s, from, to, reason);
            Is(HttpStatusCode.BadRequest, response);
        }
        await NothingMovedAsync(s);
    }

    [Fact]
    public async Task ADraftCanActivateOnceADisabledReviewersItemsMove()
    {
        await using var s = await CreateAsync(postgres, status: "draft");
        await s.App.WithUserAsync(s.LeadId, (users, u) => { u.DisabledAt = DateTimeOffset.UtcNow; return users.UpdateAsync(u); });

        using var moved = await MoveAsync(s, s.LeadId, s.OtherId);
        using var activated = await PostAsync(s.Admin, $"/api/v1/campaigns/{s.Campaign}/activate", new { });

        Is(HttpStatusCode.OK, moved);
        Is(HttpStatusCode.OK, activated);
    }

    [Fact]
    public async Task AClosedCampaignIs409AndAnUnknownOne404()
    {
        await using var s = await CreateAsync(postgres);
        using (var closed = await PostAsync(s.Admin, $"/api/v1/campaigns/{s.Campaign}/close", new { reason = "Done" }))
        {
            Is(HttpStatusCode.OK, closed);
        }

        using var response = await MoveAsync(s, s.LeadId, s.OtherId);
        using var unknown = await PostAsync(s.Admin, $"/api/v1/campaigns/{Guid.CreateVersion7()}/reassign",
            new { fromUserId = s.LeadId, reviewerUserId = s.OtherId, reason = "Lead left" });

        Is(HttpStatusCode.Conflict, response);
        Is(HttpStatusCode.NotFound, unknown);
    }
}
