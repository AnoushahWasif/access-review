using System.Net;
using System.Text.Json;
using AccessReview.Core;
using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Core.Campaigns;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using Microsoft.EntityFrameworkCore;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.Campaigns;

public sealed class CampaignEndpointTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string DueOn = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private readonly Guid _system = Guid.CreateVersion7();

    private async Task<AuthTestApp> StartAsync() => new(await (await postgres.CreateDatabaseAsync()).MigrateAsync());

    private static async Task<(HttpClient Browser, Guid Id)> SignedInAsync(AuthTestApp app, string email, string role)
    {
        var (user, key) = await app.CreateUserAsync(email, role, totp: role == Roles.Admin);
        var browser = app.Browser();
        await browser.SignInAsync(email, key);
        return (browser, user.Id);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient browser, string path, object body) =>
        await browser.PostJsonAsync(path, body, await browser.SignedInCsrfAsync());

    private static async Task<JsonElement> GetJsonAsync(HttpClient browser, string path)
    {
        using var response = await browser.GetAsync(Browsing.Url(path), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.JsonAsync();
    }

    /// <summary>A CSV system owned by <paramref name="owner"/>, synced <paramref name="syncedDaysAgo"/> ago, with two unlinked accounts.</summary>
    private async Task SystemAsync(TestDatabase db, Guid owner, int syncedDaysAgo = 1)
    {
        var sync = Guid.CreateVersion7();
        await using var app = await db.OpenAsAppAsync();
        await Sql.ExecAsync(app, "INSERT INTO systems (id, name, kind, owner_user_id) VALUES ($1, 'AWS', 'csv', $2)", _system, owner);
        await Sql.ExecAsync(app, """
            INSERT INTO sync_runs (id, system_id, source, status, started_at, finished_at, uploaded_file_sha256)
            VALUES ($1, $2, 'csv_upload', 'succeeded', now() - make_interval(days => $3), now() - make_interval(days => $3), repeat('a', 64))
            """, sync, _system, syncedDaysAgo);
        await Sql.ExecAsync(app, """
            INSERT INTO entitlements (id, system_id, key, display_name, privileged) VALUES
                (gen_random_uuid(), $1, 'ReadOnly', 'Read only', false),
                (gen_random_uuid(), $1, 'Admin', 'Administrator', true)
            """, _system);
        await Sql.ExecAsync(app, """
            INSERT INTO accounts (id, system_id, external_id, login) VALUES
                (gen_random_uuid(), $1, 'A1', 'ci-bot'),
                (gen_random_uuid(), $1, 'A2', 'deploy-bot')
            """, _system);
        await Sql.ExecAsync(app, """
            INSERT INTO grants (id, account_id, entitlement_id, first_seen_sync_id, last_seen_sync_id)
            SELECT gen_random_uuid(), a.id, e.id, $1, $1 FROM accounts a JOIN entitlements e
                ON (a.external_id = 'A1' AND e.key = 'ReadOnly') OR (a.external_id = 'A2' AND e.key = 'Admin')
            """, sync);
    }

    private static async Task SnapshotAsync(AuthTestApp app)
    {
        await using var context = Context(app.Db);
        var job = await context.Jobs.SingleAsync(j => j.Kind == CampaignSnapshotJob.JobKind, Ct);
        await new CampaignSnapshotJob(context, new AuditLog(context, TimeProvider.System), new OrgCalendar(TimeZoneInfo.Utc, TimeProvider.System)).RunAsync(job, Ct);
    }

    private async Task<Guid> CreateAsync(HttpClient admin)
    {
        using var response = await PostAsync(admin, "/api/v1/campaigns", new { name = "Q1 review", systemIds = new[] { _system }, dueOn = DueOn });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.JsonAsync()).GetProperty("campaignId").GetGuid();
    }

    [Fact]
    public async Task ACampaignIsCreatedSnapshottedAndActivated()
    {
        await using var app = await StartAsync();
        var (admin, adminId) = await SignedInAsync(app, "admin@example.test", Roles.Admin);
        var (auditor, _) = await SignedInAsync(app, "auditor@example.test", Roles.Auditor);
        var (_, ownerId) = await SignedInAsync(app, "owner@example.test", Roles.Member);
        await SystemAsync(app.Db, ownerId);

        var campaign = await CreateAsync(admin);
        Assert.Equal("pending", (await GetJsonAsync(auditor, $"/api/v1/campaigns/{campaign}")).GetProperty("campaign").GetProperty("snapshotStatus").GetString());
        using (var early = await PostAsync(admin, $"/api/v1/campaigns/{campaign}/activate", new { }))
        {
            Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        }

        await SnapshotAsync(app);

        var detail = await GetJsonAsync(auditor, $"/api/v1/campaigns/{campaign}");
        Assert.Equal(("ready", 2, 0), (
            detail.GetProperty("campaign").GetProperty("snapshotStatus").GetString(),
            detail.GetProperty("campaign").GetProperty("items").GetInt32(),
            detail.GetProperty("campaign").GetProperty("decided").GetInt32()));
        var reviewer = detail.GetProperty("reviewers")[0];
        Assert.Equal((ownerId, "owner@example.test", 2), (reviewer.GetProperty("userId").GetGuid(), reviewer.GetProperty("email").GetString(), reviewer.GetProperty("open").GetInt32()));
        Assert.Equal("AWS", detail.GetProperty("systems")[0].GetProperty("name").GetString());

        // The owner has no HR record yet, so nobody could tell which grants are theirs (SR6).
        using (var unknown = await PostAsync(admin, $"/api/v1/campaigns/{campaign}/activate", new { }))
        {
            Assert.Equal(HttpStatusCode.Conflict, unknown.StatusCode);
            Assert.Equal(1, (await unknown.JsonAsync()).GetProperty("unknownReviewers").GetInt32());
        }
        await using (var db = await app.Db.OpenAsAppAsync())
        {
            await Sql.ExecAsync(db, "UPDATE users SET no_person = true WHERE id = $1", ownerId);
        }

        using var activated = await PostAsync(admin, $"/api/v1/campaigns/{campaign}/activate", new { });
        Assert.Equal(HttpStatusCode.OK, activated.StatusCode);
        Assert.Equal("active", (await activated.JsonAsync()).GetProperty("status").GetString());
        using var again = await PostAsync(admin, $"/api/v1/campaigns/{campaign}/activate", new { });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);

        var list = await GetJsonAsync(auditor, "/api/v1/campaigns");
        Assert.Equal(("active", 2), (list[0].GetProperty("status").GetString(), list[0].GetProperty("items").GetInt32()));
        var events = await ChainAsync(app.Db);
        Assert.Equal("campaign.created campaign.snapshot_taken campaign.activated",
            string.Join(' ', events.Where(e => e.TargetType == "campaign").Select(e => e.Action)));
        Assert.All(events.Where(e => e.TargetType == "campaign"), e => Assert.Equal(adminId, e.ActorUserId));
    }

    [Fact]
    public async Task ItemsArePagedAndFiltered()
    {
        await using var app = await StartAsync();
        var (admin, _) = await SignedInAsync(app, "admin@example.test", Roles.Admin);
        var (_, ownerId) = await SignedInAsync(app, "owner@example.test", Roles.Member);
        await SystemAsync(app.Db, ownerId);
        var campaign = await CreateAsync(admin);
        await SnapshotAsync(app);

        var all = await GetJsonAsync(admin, $"/api/v1/campaigns/{campaign}/items");
        var privileged = await GetJsonAsync(admin, $"/api/v1/campaigns/{campaign}/items?hint=privileged");
        var page2 = await GetJsonAsync(admin, $"/api/v1/campaigns/{campaign}/items?pageSize=1&page=2");
        var decided = await GetJsonAsync(admin, $"/api/v1/campaigns/{campaign}/items?state=decided");

        Assert.Equal(2, all.GetProperty("total").GetInt32());
        var item = privileged.GetProperty("items").EnumerateArray().Single();
        Assert.Equal(("deploy-bot", "Admin"), (item.GetProperty("accountLogin").GetString(), item.GetProperty("entitlement").GetString()));
        Assert.Equal("unlinked privileged", string.Join(' ', item.GetProperty("hints").EnumerateArray().Select(h => h.GetString())));
        Assert.Equal((2, 1), (page2.GetProperty("total").GetInt32(), page2.GetProperty("items").GetArrayLength()));
        Assert.Equal(0, decided.GetProperty("total").GetInt32());
    }

    [Theory]
    [InlineData("?pageSize=0")]
    [InlineData("?pageSize=201")]
    [InlineData("?page=0")]
    [InlineData("?state=maybe")]
    public async Task BadItemQueriesAre400(string query)
    {
        await using var app = await StartAsync();
        var (admin, _) = await SignedInAsync(app, "admin@example.test", Roles.Admin);

        using var response = await admin.GetAsync(Browsing.Url($"/api/v1/campaigns/{Guid.CreateVersion7()}/items{query}"), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("", 30, true)]
    [InlineData("Q1", 0, true)]
    [InlineData("Q1", 400, true)]
    [InlineData("Q1", 30, false)]
    public async Task BadCreateRequestsAre400(string name, int dueInDays, bool knownSystem)
    {
        await using var app = await StartAsync();
        var (admin, adminId) = await SignedInAsync(app, "admin@example.test", Roles.Admin);
        await SystemAsync(app.Db, adminId);
        var dueOn = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(dueInDays);

        using var response = await PostAsync(admin, "/api/v1/campaigns",
            new { name, systemIds = new[] { knownSystem ? _system : Guid.CreateVersion7() }, dueOn });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await using var context = Context(app.Db);
        Assert.False(await context.Campaigns.AnyAsync(Ct));
    }

    [Fact]
    public async Task NoSystemsIs400()
    {
        await using var app = await StartAsync();
        var (admin, _) = await SignedInAsync(app, "admin@example.test", Roles.Admin);

        using var response = await PostAsync(admin, "/api/v1/campaigns", new { name = "Q1", systemIds = Array.Empty<Guid>(), dueOn = DueOn });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task AStaleSystemIsNamedAndNothingIsCreated()
    {
        await using var app = await StartAsync();
        var (admin, adminId) = await SignedInAsync(app, "admin@example.test", Roles.Admin);
        await SystemAsync(app.Db, adminId, syncedDaysAgo: 8);

        using var response = await PostAsync(admin, "/api/v1/campaigns", new { name = "Q1", systemIds = new[] { _system }, dueOn = DueOn });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("AWS", (await response.JsonAsync()).GetProperty("staleSystems")[0].GetString());
        await using var context = Context(app.Db);
        Assert.False(await context.Campaigns.AnyAsync(Ct));
        Assert.False(await context.Jobs.AnyAsync(Ct));
    }

    [Fact]
    public async Task AFailedSnapshotCannotBeActivated()
    {
        await using var app = await StartAsync();
        var (admin, adminId) = await SignedInAsync(app, "admin@example.test", Roles.Admin);
        await SystemAsync(app.Db, adminId);
        var campaign = await CreateAsync(admin);
        // The only sync goes stale between creating the campaign and taking the snapshot.
        await using (var db = await app.Db.OpenAsAppAsync())
        {
            await Sql.ExecAsync(db, "UPDATE sync_runs SET started_at = now() - interval '9 days', finished_at = now() - interval '9 days'");
        }
        await SnapshotAsync(app);

        var detail = await GetJsonAsync(admin, $"/api/v1/campaigns/{campaign}");
        using var activate = await PostAsync(admin, $"/api/v1/campaigns/{campaign}/activate", new { });

        Assert.Equal("failed", detail.GetProperty("campaign").GetProperty("snapshotStatus").GetString());
        Assert.Equal("AWS: no successful sync in the last 7 days.", detail.GetProperty("snapshotProblems")[0].GetString());
        Assert.Equal(HttpStatusCode.Conflict, activate.StatusCode);
    }

    [Fact]
    public async Task ADisabledReviewerBlocksActivation()
    {
        await using var app = await StartAsync();
        var (admin, _) = await SignedInAsync(app, "admin@example.test", Roles.Admin);
        var (_, ownerId) = await SignedInAsync(app, "owner@example.test", Roles.Member);
        await SystemAsync(app.Db, ownerId);
        var campaign = await CreateAsync(admin);
        await SnapshotAsync(app);
        await using (var db = await app.Db.OpenAsAppAsync())
        {
            await Sql.ExecAsync(db, "UPDATE users SET disabled_at = now() WHERE id = $1", ownerId);
        }

        using var activate = await PostAsync(admin, $"/api/v1/campaigns/{campaign}/activate", new { });

        Assert.Equal(HttpStatusCode.Conflict, activate.StatusCode);
        Assert.Equal(2, (await activate.JsonAsync()).GetProperty("items").GetInt32());
    }
}
