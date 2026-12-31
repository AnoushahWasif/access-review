using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AccessReview.Core.Accounts;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using static AccessReview.Tests.Audit.AuditDb;
using static AccessReview.Tests.Reviews.ReviewSetup;

namespace AccessReview.Tests.Reviews;

public sealed class ReassignTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<HttpResponseMessage> ReassignAsync(ReviewSetup s, Guid item, Guid? reviewerUserId, string? reason)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, Browsing.Url($"/api/v1/campaigns/{s.Campaign}/items/{item}/reviewer"))
        {
            Content = JsonContent.Create(new { reviewerUserId, reason }),
        };
        request.Headers.Add("X-XSRF-TOKEN", await s.Admin.SignedInCsrfAsync());
        return await s.Admin.SendAsync(request, Ct);
    }

    private static async Task<int> ReassignedEventsAsync(ReviewSetup s) =>
        (await ChainAsync(s.App.Db)).Count(e => e.Action == "campaign_item.reassigned");

    [Fact]
    public async Task AnItemMovesToTheNewReviewerAndTheMoveIsAudited()
    {
        await using var s = await CreateAsync(postgres);
        var oldETag = await ETagAsync(s.Lead, s.Plain);

        using var response = await ReassignAsync(s, s.Plain, s.OtherId, " Lead is on leave ");

        Is(HttpStatusCode.OK, response);
        Assert.Equal(s.OtherId, (await response.JsonAsync()).GetProperty("reviewerUserId").GetGuid());
        await MyItemAsync(s.Other, s.Plain);
        using (var lead = await DecideAsync(s.Lead, s.Plain, oldETag, "keep"))
        {
            Is(HttpStatusCode.NotFound, lead);
        }
        // The move changed the row, so a page loaded before it is stale.
        using (var stale = await DecideAsync(s.Other, s.Plain, oldETag, "keep"))
        {
            Is(HttpStatusCode.Conflict, stale);
        }
        using (var fresh = await DecideAsync(s.Other, s.Plain, await ETagAsync(s.Other, s.Plain), "keep"))
        {
            Is(HttpStatusCode.OK, fresh);
        }

        var moved = Assert.Single(await ChainAsync(s.App.Db), e => e.Action == "campaign_item.reassigned");
        Assert.Equal((s.AdminId, s.Plain), (moved.ActorUserId, moved.TargetId));
        using var data = JsonDocument.Parse(moved.Data);
        Assert.Equal((s.LeadId, s.OtherId, "Lead is on leave"), (
            data.RootElement.GetProperty("from").GetGuid(), data.RootElement.GetProperty("to").GetGuid(),
            data.RootElement.GetProperty("reason").GetString()));
    }

    [Fact]
    public async Task TheSameReviewerAgainChangesNothing()
    {
        await using var s = await CreateAsync(postgres);

        using var response = await ReassignAsync(s, s.Plain, s.LeadId, "No change");

        Is(HttpStatusCode.OK, response);
        Assert.Equal(0, await ReassignedEventsAsync(s));
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(true, "   ")]
    [InlineData(true, "long")]
    [InlineData(false, "Lead left")]
    public async Task AReasonAndAReviewerAreRequired(bool withReviewer, string? reason)
    {
        await using var s = await CreateAsync(postgres);

        using var response = await ReassignAsync(s, s.Plain, withReviewer ? s.OtherId : null, reason == "long" ? new string('x', 2001) : reason);

        Is(HttpStatusCode.BadRequest, response);
        Assert.Equal(0, await ReassignedEventsAsync(s));
    }

    [Theory]
    [InlineData("auditor")]
    [InlineData("disabled")]
    [InlineData("unknown")]
    public async Task TheNewReviewerMustBeAnEnabledAdminOrMember(string who)
    {
        await using var s = await CreateAsync(postgres);
        var to = who switch
        {
            "auditor" => (await s.App.CreateUserAsync("auditor@example.test", Roles.Auditor)).User.Id,
            "disabled" => s.OtherId,
            _ => Guid.CreateVersion7(),
        };
        if (who == "disabled")
        {
            await s.App.WithUserAsync(s.OtherId, (users, u) => { u.DisabledAt = DateTimeOffset.UtcNow; return users.UpdateAsync(u); });
        }

        using var response = await ReassignAsync(s, s.Plain, to, "Lead left");

        Is(HttpStatusCode.BadRequest, response);
        Assert.Equal(0, await ReassignedEventsAsync(s));
    }

    [Fact]
    public async Task NobodyIsGivenTheirOwnAccess()
    {
        await using var s = await CreateAsync(postgres);
        await using (var db = await s.DbAsync())
        {
            await Sql.ExecAsync(db, "UPDATE people SET user_id = $2 WHERE id = $1", s.Sam, s.OtherId);
        }

        using var response = await ReassignAsync(s, s.Plain, s.OtherId, "Lead left");

        Is(HttpStatusCode.Conflict, response);
        Assert.Equal(0, await ReassignedEventsAsync(s));
    }

    [Theory]
    [InlineData("active")]
    [InlineData("draft")]
    public async Task SomeoneWithNoKnownPersonIsGivenNothingUntilTheyAreLinked(string status)
    {
        await using var s = await CreateAsync(postgres, status);
        await using (var db = await s.DbAsync())
        {
            await Sql.ExecAsync(db, "UPDATE users SET no_person = false WHERE id = $1", s.OtherId);
        }

        using (var one = await ReassignAsync(s, s.Plain, s.OtherId, "Lead left"))
        {
            Is(HttpStatusCode.Conflict, one);
        }
        using (var all = await PostAsync(s.Admin, $"/api/v1/campaigns/{s.Campaign}/reassign",
            new { fromUserId = s.LeadId, reviewerUserId = s.OtherId, reason = "Lead left" }))
        {
            Is(HttpStatusCode.Conflict, all);
        }
        Assert.Equal(0, await ReassignedEventsAsync(s));

        await using (var db = await s.DbAsync())
        {
            await Sql.ExecAsync(db, "UPDATE people SET user_id = $1 WHERE employee_id = 'E2'", s.OtherId);
        }
        // Linked to Kim, so Sam's access is fine to give them.
        using var linked = await ReassignAsync(s, s.Plain, s.OtherId, "Lead left");
        Is(HttpStatusCode.OK, linked);
    }

    [Fact]
    public async Task ADraftStartsOnceItsUnknownReviewerIsLinkedOrTheirItemsMove()
    {
        await using var linked = await CreateAsync(postgres, status: "draft");
        await using var moved = await CreateAsync(postgres, status: "draft");
        foreach (var s in new[] { linked, moved })
        {
            using var blocked = await PostAsync(s.Admin, $"/api/v1/campaigns/{s.Campaign}/activate", new { });
            Is(HttpStatusCode.Conflict, blocked);
        }

        await using (var db = await linked.DbAsync())
        {
            await Sql.ExecAsync(db, "INSERT INTO people (id, employee_id, email, display_name, status, user_id) VALUES (gen_random_uuid(), 'E3', 'lee@example.test', 'Lee', 'active', $1)", linked.LeadId);
        }
        using (var move = await PostAsync(moved.Admin, $"/api/v1/campaigns/{moved.Campaign}/reassign",
            new { fromUserId = moved.LeadId, reviewerUserId = moved.OtherId, reason = "No HR record" }))
        {
            Is(HttpStatusCode.OK, move);
        }

        foreach (var s in new[] { linked, moved })
        {
            using var activated = await PostAsync(s.Admin, $"/api/v1/campaigns/{s.Campaign}/activate", new { });
            Is(HttpStatusCode.OK, activated);
        }
    }

    [Fact]
    public async Task AClosedCampaignIs409()
    {
        await using var s = await CreateAsync(postgres);
        await using (var db = await s.DbAsync())
        {
            await Sql.ExecAsync(db, "UPDATE campaign_items SET decision = 'not_reviewed', decided_at = now() WHERE campaign_id = $1", s.Campaign);
            await Sql.ExecAsync(db, "UPDATE campaigns SET status = 'closed', closed_at = now(), closed_by = $2 WHERE id = $1", s.Campaign, s.AdminId);
        }

        using var response = await ReassignAsync(s, s.Plain, s.OtherId, "Lead left");

        Is(HttpStatusCode.Conflict, response);
    }

    [Fact]
    public async Task AnItemOutsideTheCampaignIs404()
    {
        await using var s = await CreateAsync(postgres);

        using var response = await ReassignAsync(s, Guid.CreateVersion7(), s.OtherId, "Lead left");

        Is(HttpStatusCode.NotFound, response);
    }

    [Fact]
    public async Task ReassigningADisabledReviewersItemsLetsTheDraftActivate()
    {
        await using var s = await CreateAsync(postgres, status: "draft");
        await s.App.WithUserAsync(s.LeadId, (users, u) => { u.DisabledAt = DateTimeOffset.UtcNow; return users.UpdateAsync(u); });
        using (var blocked = await PostAsync(s.Admin, $"/api/v1/campaigns/{s.Campaign}/activate", new { }))
        {
            Is(HttpStatusCode.Conflict, blocked);
        }

        foreach (var item in new[] { s.Plain, s.Plain2, s.Flagged, s.Privileged })
        {
            using var moved = await ReassignAsync(s, item, s.OtherId, "Lead left the company");
            Is(HttpStatusCode.OK, moved);
        }

        using var activated = await PostAsync(s.Admin, $"/api/v1/campaigns/{s.Campaign}/activate", new { });
        Is(HttpStatusCode.OK, activated);
        Assert.Equal(4, (await s.Other.GetFromJsonAsync<JsonElement>(Browsing.Url("/api/v1/reviews/items"), Ct)).GetProperty("total").GetInt32());
    }
}
