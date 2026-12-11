using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AccessReview.Core.Campaigns;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using Microsoft.EntityFrameworkCore;
using static AccessReview.Tests.Audit.AuditDb;
using static AccessReview.Tests.Reviews.ReviewSetup;

namespace AccessReview.Tests.Reviews;

public sealed class CloseTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<HttpResponseMessage> CloseAsync(ReviewSetup s, string? reason = null) =>
        PostAsync(s.Admin, $"/api/v1/campaigns/{s.Campaign}/close", new { reason });

    private static async Task DecideAllAsync(ReviewSetup s)
    {
        foreach (var (item, decision, reason) in new[]
        {
            (s.Plain, "keep", (string?)null),
            (s.Plain2, "revoke", null),
            (s.Flagged, "revoke", null),
            (s.Privileged, "keep", "Break-glass account"),
        })
        {
            using var response = await DecideAsync(s.Lead, item, await ETagAsync(s.Lead, item), decision, reason);
            Is(HttpStatusCode.OK, response);
        }
    }

    [Fact]
    public async Task ADecidedCampaignClosesWithOneRemediationPerRevoke()
    {
        await using var s = await CreateAsync(postgres);
        await DecideAllAsync(s);

        using var response = await CloseAsync(s);

        Is(HttpStatusCode.OK, response);
        var body = await response.JsonAsync();
        Assert.Equal(("closed", 0, 2), (
            body.GetProperty("campaign").GetProperty("status").GetString(),
            body.GetProperty("notReviewed").GetInt32(), body.GetProperty("remediations").GetInt32()));
        await using var context = Context(s.App.Db);
        var remediations = await context.Remediations.AsNoTracking().ToListAsync(Ct);
        Assert.Equal(
            string.Join(' ', new[] { s.Plain2, s.Flagged }.Order()),
            string.Join(' ', remediations.Select(r => r.CampaignItemId).Order()));
        var due = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(14);
        Assert.All(remediations, r => Assert.Equal(("open", (Guid?)s.AdminId, due), (r.Status, r.OwnerUserId, r.DueOn)));
        var campaign = await context.Campaigns.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(((Guid?)s.AdminId, (string?)null), (campaign.ClosedBy, campaign.CloseReason));
        var closed = Assert.Single(await ChainAsync(s.App.Db), e => e.Action == "campaign.closed");
        Assert.Equal(s.AdminId, closed.ActorUserId);
    }

    [Fact]
    public async Task OpenItemsNeedAReasonAndAreRecordedAsNotReviewed()
    {
        await using var s = await CreateAsync(postgres);
        using (var kept = await DecideAsync(s.Lead, s.Plain, await ETagAsync(s.Lead, s.Plain), "keep"))
        {
            Is(HttpStatusCode.OK, kept);
        }

        using (var noReason = await CloseAsync(s, "  "))
        {
            Is(HttpStatusCode.UnprocessableEntity, noReason);
            Assert.Equal(3, (await noReason.JsonAsync()).GetProperty("openItems").GetInt32());
        }
        using var response = await CloseAsync(s, "Auditor visit moved forward");

        Is(HttpStatusCode.OK, response);
        Assert.Equal(3, (await response.JsonAsync()).GetProperty("notReviewed").GetInt32());
        await using var context = Context(s.App.Db);
        var items = await context.CampaignItems.AsNoTracking().ToListAsync(Ct);
        Assert.Equal("keep not_reviewed not_reviewed not_reviewed", string.Join(' ', items.Select(i => i.Decision).Order(StringComparer.Ordinal)));
        // Never recorded as kept, and nobody decided them.
        Assert.All(items.Where(i => i.Decision == CampaignItem.NotReviewed), i =>
        {
            Assert.Null(i.DecidedBy);
            Assert.Null(i.Reason);
        });
        Assert.Empty(await context.Remediations.ToListAsync(Ct));
        Assert.Equal("Auditor visit moved forward", (await context.Campaigns.SingleAsync(Ct)).CloseReason);
        using var data = JsonDocument.Parse(Assert.Single(await ChainAsync(s.App.Db), e => e.Action == "campaign.closed").Data);
        Assert.Equal(3, data.RootElement.GetProperty("notReviewed").GetInt32());
    }

    [Fact]
    public async Task AClosedCampaignIsFrozenForTheAppAndTheDatabase()
    {
        await using var s = await CreateAsync(postgres);
        await DecideAllAsync(s);
        using (var closed = await CloseAsync(s))
        {
            Is(HttpStatusCode.OK, closed);
        }

        using var again = await CloseAsync(s, "Twice");
        using var activate = await PostAsync(s.Admin, $"/api/v1/campaigns/{s.Campaign}/activate", new { });

        Is(HttpStatusCode.Conflict, again);
        Is(HttpStatusCode.Conflict, activate);
        await using var db = await s.DbAsync();
        Assert.Equal("55000", await Sql.RefusedAsync(db, "UPDATE campaign_items SET decision = 'keep' WHERE id = $1", s.Plain2));
    }

    [Fact]
    public async Task TwoClosesAtTheSameMomentMakeOneSetOfRemediations()
    {
        await using var s = await CreateAsync(postgres);
        await DecideAllAsync(s);

        var responses = await Task.WhenAll(CloseAsync(s), CloseAsync(s));

        Assert.Equal("Conflict OK", string.Join(' ', responses.Select(r => r.StatusCode.ToString()).Order(StringComparer.Ordinal)));
        foreach (var response in responses)
        {
            response.Dispose();
        }
        await using var context = Context(s.App.Db);
        Assert.Equal(2, await context.Remediations.CountAsync(Ct));
        Assert.Single(await ChainAsync(s.App.Db), e => e.Action == "campaign.closed");
    }

    [Fact]
    public async Task ADraftCantBeClosed()
    {
        await using var s = await CreateAsync(postgres, status: "draft");

        using var response = await CloseAsync(s, "Never mind");

        Is(HttpStatusCode.Conflict, response);
    }

    [Fact]
    public async Task AnUnknownCampaignIs404()
    {
        await using var s = await CreateAsync(postgres);

        using var response = await PostAsync(s.Admin, $"/api/v1/campaigns/{Guid.CreateVersion7()}/close", new { reason = "x" });

        Is(HttpStatusCode.NotFound, response);
    }

    [Theory]
    [InlineData("long")]
    [InlineData("bad\0byte")]
    public async Task ABadReasonIs400(string reason)
    {
        await using var s = await CreateAsync(postgres);

        using var response = await CloseAsync(s, reason == "long" ? new string('x', 2001) : reason);

        Is(HttpStatusCode.BadRequest, response);
        await using var context = Context(s.App.Db);
        Assert.Equal("active", (await context.Campaigns.SingleAsync(Ct)).Status);
    }

    [Fact]
    public async Task RemediationsGoToTheOwnerAtCloseAndKeepThemAfterAChange()
    {
        await using var s = await CreateAsync(postgres);
        await DecideAllAsync(s);

        using (var toLead = await ChangeOwnerAsync(s, s.LeadId))
        {
            Is(HttpStatusCode.OK, toLead);
        }
        using (var closed = await CloseAsync(s))
        {
            Is(HttpStatusCode.OK, closed);
        }
        using (var toOther = await ChangeOwnerAsync(s, s.OtherId))
        {
            Is(HttpStatusCode.OK, toOther);
        }

        await using var context = Context(s.App.Db);
        var owners = await context.Remediations.AsNoTracking().Select(r => r.OwnerUserId).ToListAsync(Ct);
        Assert.Equal(2, owners.Count);
        Assert.All(owners, o => Assert.Equal(s.LeadId, o));
    }

    private static async Task<HttpResponseMessage> ChangeOwnerAsync(ReviewSetup s, Guid owner)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, Browsing.Url($"/api/v1/systems/{s.System}"))
        {
            Content = JsonContent.Create(new { ownerUserId = owner }),
        };
        request.Headers.Add("X-XSRF-TOKEN", await s.Admin.SignedInCsrfAsync());
        return await s.Admin.SendAsync(request, Ct);
    }
}
