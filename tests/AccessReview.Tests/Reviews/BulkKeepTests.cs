using System.Net;
using System.Text.Json;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using Microsoft.EntityFrameworkCore;
using static AccessReview.Tests.Audit.AuditDb;
using static AccessReview.Tests.Reviews.ReviewSetup;

namespace AccessReview.Tests.Reviews;

public sealed class BulkKeepTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<HttpResponseMessage> BulkAsync(HttpClient browser, params Guid[] itemIds) =>
        PostAsync(browser, "/api/v1/reviews/items/bulk-keep", new { itemIds });

    private static async Task<string> DecisionsAsync(ReviewSetup s)
    {
        await using var context = Context(s.App.Db);
        var items = await context.CampaignItems.AsNoTracking().OrderBy(i => i.AccountLogin).ThenBy(i => i.EntitlementKey)
            .Select(i => $"{i.AccountLogin}:{i.EntitlementKey}={i.Decision ?? "open"}").ToListAsync(Ct);
        return string.Join(' ', items);
    }

    private static async Task<int> DecidedEventsAsync(ReviewSetup s) =>
        (await ChainAsync(s.App.Db)).Count(e => e.Action == "campaign_item.decided");

    private static List<Guid> Ids(JsonElement body, string name) =>
        body.GetProperty(name).EnumerateArray().Select(e => e.GetGuid()).ToList();

    [Fact]
    public async Task OpenUnflaggedItemsAreKeptTogether()
    {
        await using var s = await CreateAsync(postgres);

        // A repeated id counts once.
        using var response = await BulkAsync(s.Lead, s.Plain, s.Plain2, s.Plain);

        Is(HttpStatusCode.OK, response);
        Assert.Equal("kim:ReadOnly=keep old-bot:ReadOnly=open sam:Admin=open sam:ReadOnly=keep", await DecisionsAsync(s));
        var kept = (await response.JsonAsync()).GetProperty("items");
        Assert.Equal(2, kept.GetArrayLength());
        foreach (var item in kept.EnumerateArray())
        {
            Assert.Equal(await ETagAsync(s.Lead, item.GetProperty("id").GetGuid()), item.GetProperty("etag").GetString());
        }
        var events = (await ChainAsync(s.App.Db)).Where(e => e.Action == "campaign_item.decided").ToList();
        Assert.Equal(2, events.Count);
        Assert.All(events, e =>
        {
            using var data = JsonDocument.Parse(e.Data);
            Assert.True(data.RootElement.GetProperty("bulk").GetBoolean());
            Assert.Equal(s.LeadId, e.ActorUserId);
        });
    }

    [Fact]
    public async Task OneFlaggedItemFailsTheWholeRequestAndIsNamed()
    {
        await using var s = await CreateAsync(postgres);

        using var response = await BulkAsync(s.Lead, s.Plain, s.Flagged, s.Privileged);

        Is(HttpStatusCode.UnprocessableEntity, response);
        Assert.Equal(
            string.Join(' ', new[] { s.Flagged, s.Privileged }.Order()),
            string.Join(' ', Ids(await response.JsonAsync(), "flaggedItems").Order()));
        Assert.Equal("kim:ReadOnly=open old-bot:ReadOnly=open sam:Admin=open sam:ReadOnly=open", await DecisionsAsync(s));
        Assert.Equal(0, await DecidedEventsAsync(s));
    }

    [Fact]
    public async Task ADecidedItemIsNamedAndKeepsItsDecision()
    {
        await using var s = await CreateAsync(postgres);
        using (var revoked = await DecideAsync(s.Lead, s.Plain, await ETagAsync(s.Lead, s.Plain), "revoke"))
        {
            Is(HttpStatusCode.OK, revoked);
        }

        using var response = await BulkAsync(s.Lead, s.Plain, s.Plain2);

        Is(HttpStatusCode.Conflict, response);
        Assert.Equal(s.Plain, Assert.Single(Ids(await response.JsonAsync(), "decidedItems")));
        Assert.Equal("kim:ReadOnly=open old-bot:ReadOnly=open sam:Admin=open sam:ReadOnly=revoke", await DecisionsAsync(s));
    }

    [Fact]
    public async Task AnyItemThatIsntMineIs404AndNothingChanges()
    {
        await using var s = await CreateAsync(postgres);

        using var other = await BulkAsync(s.Other, s.Plain);
        using var mixed = await BulkAsync(s.Lead, s.Plain, Guid.CreateVersion7());

        Is(HttpStatusCode.NotFound, other);
        Is(HttpStatusCode.NotFound, mixed);
        Assert.Equal(0, await DecidedEventsAsync(s));
    }

    [Fact]
    public async Task ADraftsItemsAre404()
    {
        await using var s = await CreateAsync(postgres, status: "draft");

        using var response = await BulkAsync(s.Lead, s.Plain);

        Is(HttpStatusCode.NotFound, response);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(201)]
    public async Task TooFewOrTooManyIdsAre400(int count)
    {
        await using var s = await CreateAsync(postgres);

        using var response = await BulkAsync(s.Lead, [.. Enumerable.Range(0, count).Select(_ => Guid.CreateVersion7())]);

        Is(HttpStatusCode.BadRequest, response);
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

        using var response = await BulkAsync(s.Lead, s.Plain);

        Is(HttpStatusCode.Conflict, response);
    }

    [Fact]
    public async Task MyOwnAccessIsNamedAndNothingIsKept()
    {
        await using var s = await CreateAsync(postgres);
        await using (var db = await s.DbAsync())
        {
            await Sql.ExecAsync(db, "UPDATE people SET user_id = $2 WHERE id = $1", s.Sam, s.LeadId);
        }

        using var response = await BulkAsync(s.Lead, s.Plain, s.Plain2);

        Is(HttpStatusCode.Conflict, response);
        Assert.Equal(s.Plain, Assert.Single(Ids(await response.JsonAsync(), "ownItems")));
        Assert.Equal(0, await DecidedEventsAsync(s));
    }
}
