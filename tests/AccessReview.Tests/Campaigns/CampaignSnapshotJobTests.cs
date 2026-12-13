using System.Text.Json;
using AccessReview.Core;
using AccessReview.Core.Audit;
using AccessReview.Core.Campaigns;
using AccessReview.Core.Jobs;
using AccessReview.Tests.Database;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.Campaigns;

public sealed class CampaignSnapshotJobTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Guid _admin = Guid.CreateVersion7();
    private readonly Guid _secondAdmin = Guid.CreateVersion7();
    private readonly Guid _owner = Guid.CreateVersion7();
    private readonly Guid _manager = Guid.CreateVersion7();
    private readonly Guid _aws = Guid.CreateVersion7();
    private readonly Guid _awsSync = Guid.CreateVersion7();

    /// <summary>
    /// A small company: Mia manages six engineers (one of them a leaver), Olu owns the AWS
    /// system and holds access there too, and a CI bot has no person. Mia's and Olu's logins
    /// aren't linked to their people yet; the snapshot links them by email.
    /// </summary>
    private async Task<TestDatabase> OrgAsync()
    {
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();
        await using var app = await db.OpenAsAppAsync();
        await Sql.ExecAsync(app, """
            INSERT INTO users (id, email, normalized_email, role) VALUES
                ($1, 'admin@x.test', 'ADMIN@X.TEST', 'admin'),
                ($2, 'admin2@x.test', 'ADMIN2@X.TEST', 'admin'),
                ($3, 'olu@x.test', 'OLU@X.TEST', 'member'),
                ($4, 'mia@x.test', 'MIA@X.TEST', 'member')
            """, _admin, _secondAdmin, _owner, _manager);
        await Sql.ExecAsync(app, """
            INSERT INTO people (id, employee_id, email, display_name, department, status) VALUES
                (gen_random_uuid(), 'E1', 'Mia@X.test', 'Mia', 'Engineering', 'active'),
                (gen_random_uuid(), 'E9', 'olu@x.test', 'Olu', 'Platform', 'active')
            """);
        await Sql.ExecAsync(app, """
            INSERT INTO people (id, employee_id, email, display_name, department, manager_id, status, ended_on)
            SELECT gen_random_uuid(), 'E' || n, 'dev' || n || '@x.test', 'Dev ' || n, 'Engineering',
                   (SELECT id FROM people WHERE employee_id = 'E1'),
                   CASE WHEN n = 7 THEN 'left' ELSE 'active' END,
                   CASE WHEN n = 7 THEN DATE '2026-11-30' END
            FROM generate_series(2, 7) AS n
            """);
        await Sql.ExecAsync(app, "INSERT INTO systems (id, name, kind, owner_user_id) VALUES ($1, 'AWS', 'csv', $2)", _aws, _owner);
        await Sql.ExecAsync(app, """
            INSERT INTO sync_runs (id, system_id, source, status, started_at, finished_at, uploaded_file_sha256)
            VALUES ($1, $2, 'csv_upload', 'succeeded', now() - interval '1 day', now() - interval '1 day', repeat('a', 64))
            """, _awsSync, _aws);
        await Sql.ExecAsync(app, """
            INSERT INTO entitlements (id, system_id, key, display_name, privileged) VALUES
                (gen_random_uuid(), $1, 'ReadOnly', 'Read only', false),
                (gen_random_uuid(), $1, 'AdministratorAccess', 'Administrator', true)
            """, _aws);
        // One account per person plus the bot, all with ReadOnly. Dev 2 is also an administrator:
        // 1 of the 6 active engineers, under 20%.
        await Sql.ExecAsync(app, """
            INSERT INTO accounts (id, system_id, external_id, login, person_id, link_source)
            SELECT gen_random_uuid(), $1, employee_id, lower(display_name), id, 'manual' FROM people
            """, _aws);
        await Sql.ExecAsync(app, """
            INSERT INTO accounts (id, system_id, external_id, login, last_login_at)
            VALUES (gen_random_uuid(), $1, 'bot', 'ci-bot', now() - interval '200 days')
            """, _aws);
        await Sql.ExecAsync(app, """
            INSERT INTO grants (id, account_id, entitlement_id, first_seen_sync_id, last_seen_sync_id)
            SELECT gen_random_uuid(), a.id, e.id, $1, $1 FROM accounts a, entitlements e WHERE e.key = 'ReadOnly'
            """, _awsSync);
        await Sql.ExecAsync(app, """
            INSERT INTO grants (id, account_id, entitlement_id, first_seen_sync_id, last_seen_sync_id)
            SELECT gen_random_uuid(), a.id, e.id, $1, $1 FROM accounts a, entitlements e
            WHERE a.external_id = 'E2' AND e.key = 'AdministratorAccess'
            """, _awsSync);
        // A grant removed by the last sync isn't access any more and isn't reviewed.
        await Sql.ExecAsync(app, """
            INSERT INTO grants (id, account_id, entitlement_id, first_seen_sync_id, last_seen_sync_id, removed_at, removed_by_sync_id)
            SELECT gen_random_uuid(), a.id, e.id, $1, $1, now(), $1 FROM accounts a, entitlements e
            WHERE a.external_id = 'E3' AND e.key = 'AdministratorAccess'
            """, _awsSync);
        return db;
    }

    private async Task<Guid> CampaignAsync(TestDatabase db, params Guid[] systems)
    {
        var campaign = Guid.CreateVersion7();
        await using var app = await db.OpenAsAppAsync();
        await Sql.ExecAsync(app, """
            INSERT INTO campaigns (id, name, status, due_on, created_by, system_ids)
            VALUES ($1, 'Q1 review', 'draft', DATE '2027-01-31', $2, $3)
            """, campaign, _admin, systems);
        return campaign;
    }

    private static async Task SnapshotAsync(TestDatabase db, Guid campaign)
    {
        await using var context = Context(db);
        var job = new Job { Kind = CampaignSnapshotJob.JobKind, Payload = JsonSerializer.Serialize(new { campaignId = campaign }) };
        await new CampaignSnapshotJob(context, new AuditLog(context, TimeProvider.System), new OrgCalendar(TimeZoneInfo.Utc, TimeProvider.System)).RunAsync(job, Ct);
    }

    private static async Task<Campaign> ReadCampaignAsync(TestDatabase db, Guid campaign)
    {
        await using var context = Context(db);
        return await context.Campaigns.AsNoTracking().SingleAsync(c => c.Id == campaign, Ct);
    }

    private static async Task<Dictionary<string, CampaignItem>> ItemsAsync(TestDatabase db, Guid campaign)
    {
        await using var context = Context(db);
        var items = await context.CampaignItems.AsNoTracking().Where(i => i.CampaignId == campaign).ToListAsync(Ct);
        return items.ToDictionary(i => $"{i.AccountLogin} {i.EntitlementKey}");
    }

    private static string Names(CampaignItem item) => string.Join(' ', item.Hints);

    private static string Problems(Campaign campaign) =>
        string.Join(" | ", JsonSerializer.Deserialize<string[]>(campaign.SnapshotProblems)!);

    [Fact]
    public async Task EveryActiveGrantBecomesOneItem()
    {
        var db = await OrgAsync();
        var campaign = await CampaignAsync(db, _aws);

        await SnapshotAsync(db, campaign);

        var items = await ItemsAsync(db, campaign);
        await using var app = await db.OpenAsAppAsync();
        var activeGrants = await Sql.ScalarAsync(app, "SELECT count(*) FROM grants WHERE removed_at IS NULL");
        Assert.Equal(Convert.ToInt32(activeGrants, System.Globalization.CultureInfo.InvariantCulture), items.Count);
        Assert.Equal(10, items.Count);
        Assert.DoesNotContain("dev 3 AdministratorAccess", items.Keys);

        var read = await ReadCampaignAsync(db, campaign);
        Assert.Equal((Snapshot.Ready, "[]"), (read.SnapshotStatus, read.SnapshotProblems));
        Assert.NotNull(read.SnapshotAt);
        Assert.Equal(_awsSync, await Sql.ScalarAsync(app, "SELECT snapshot_sync_id FROM campaign_systems WHERE campaign_id = $1", campaign));
        var events = await ChainAsync(db);
        Assert.Equal(("campaign.snapshot_taken", _admin), (events[^1].Action, events[^1].ActorUserId));
    }

    [Fact]
    public async Task ReviewersFollowTheRule()
    {
        var db = await OrgAsync();
        var campaign = await CampaignAsync(db, _aws);

        await SnapshotAsync(db, campaign);

        var items = await ItemsAsync(db, campaign);
        // Engineers go to Mia, whose login was linked by email despite the different case.
        Assert.Equal(_manager, items["dev 2 AdministratorAccess"].ReviewerUserId);
        Assert.Equal(_manager, items["dev 7 ReadOnly"].ReviewerUserId);
        // Mia has no manager, and the bot has no person: both go to the system owner.
        Assert.Equal(_owner, items["mia ReadOnly"].ReviewerUserId);
        Assert.Equal(_owner, items["ci-bot ReadOnly"].ReviewerUserId);
        // The owner's own access goes to the Admin who made the campaign, never to the owner.
        Assert.Equal(_admin, items["olu ReadOnly"].ReviewerUserId);
    }

    [Fact]
    public async Task AuditorsAreNeverReviewers()
    {
        var db = await OrgAsync();
        await using (var app = await db.OpenAsAppAsync())
        {
            // Mia manages the engineers and Olu owns the system, but Auditors change nothing.
            await Sql.ExecAsync(app, "UPDATE users SET role = 'auditor' WHERE id IN ($1, $2)", _manager, _owner);
        }
        var campaign = await CampaignAsync(db, _aws);

        await SnapshotAsync(db, campaign);

        var items = await ItemsAsync(db, campaign);
        Assert.Equal(Snapshot.Ready, (await ReadCampaignAsync(db, campaign)).SnapshotStatus);
        Assert.All(items.Values, i => Assert.Equal(_admin, i.ReviewerUserId));
    }

    [Fact]
    public async Task ItemsCarryTheirHintsAndReasons()
    {
        var db = await OrgAsync();
        var campaign = await CampaignAsync(db, _aws);

        await SnapshotAsync(db, campaign);

        var items = await ItemsAsync(db, campaign);
        Assert.Equal("privileged rare_for_team", Names(items["dev 2 AdministratorAccess"]));
        Assert.Contains("\"holders\": 1", items["dev 2 AdministratorAccess"].HintDetails, StringComparison.Ordinal);
        Assert.Contains("\"size\": 6", items["dev 2 AdministratorAccess"].HintDetails, StringComparison.Ordinal);
        Assert.Equal("leaver", Names(items["dev 7 ReadOnly"]));
        Assert.Equal("unlinked dormant", Names(items["ci-bot ReadOnly"]));
        Assert.Empty(items["dev 3 ReadOnly"].Hints);
        Assert.Equal(("Dev 7", "left", "Engineering"), (items["dev 7 ReadOnly"].PersonDisplayName, items["dev 7 ReadOnly"].PersonStatus, items["dev 7 ReadOnly"].PersonDepartment));
    }

    [Fact]
    public async Task TheItemKeepsWhatWasTrueAtSnapshotTime()
    {
        var db = await OrgAsync();
        var campaign = await CampaignAsync(db, _aws);
        await SnapshotAsync(db, campaign);

        await using (var app = await db.OpenAsAppAsync())
        {
            await Sql.ExecAsync(app, "UPDATE people SET display_name = 'Renamed', status = 'left', ended_on = DATE '2026-12-01' WHERE employee_id = 'E2'");
            await Sql.ExecAsync(app, "UPDATE accounts SET login = 'renamed' WHERE external_id = 'E2'");
            await Sql.ExecAsync(app, "UPDATE entitlements SET privileged = false, display_name = 'Admin' WHERE key = 'AdministratorAccess'");
            await Sql.ExecAsync(app, "UPDATE grants SET removed_at = now(), removed_by_sync_id = $1 WHERE removed_at IS NULL", _awsSync);
        }

        var item = (await ItemsAsync(db, campaign))["dev 2 AdministratorAccess"];
        Assert.Equal(("Dev 2", "active", "Administrator", true), (item.PersonDisplayName, item.PersonStatus, item.EntitlementDisplayName, item.Privileged));
    }

    [Fact]
    public async Task RunningTwiceMakesTheItemsOnce()
    {
        var db = await OrgAsync();
        var campaign = await CampaignAsync(db, _aws);

        await SnapshotAsync(db, campaign);
        await SnapshotAsync(db, campaign);

        Assert.Equal(10, (await ItemsAsync(db, campaign)).Count);
        Assert.Single(await ChainAsync(db), e => e.Action == "campaign.snapshot_taken");
    }

    [Fact]
    public async Task ASystemWithoutARecentSuccessfulSyncIsNamed()
    {
        var db = await OrgAsync();
        await using (var app = await db.OpenAsAppAsync())
        {
            await Sql.ExecAsync(app, "UPDATE sync_runs SET started_at = now() - interval '8 days', finished_at = now() - interval '8 days'");
        }
        var campaign = await CampaignAsync(db, _aws);

        await SnapshotAsync(db, campaign);

        var read = await ReadCampaignAsync(db, campaign);
        Assert.Equal(Snapshot.Failed, read.SnapshotStatus);
        Assert.Equal("AWS: no successful sync in the last 7 days.", Problems(read));
        Assert.Empty(await ItemsAsync(db, campaign));
        Assert.Equal("campaign.snapshot_failed", (await ChainAsync(db))[^1].Action);
    }

    [Fact]
    public async Task AFailedSyncAfterARecentSuccessChangesNothing()
    {
        var db = await OrgAsync();
        await using (var app = await db.OpenAsAppAsync())
        {
            await Sql.ExecAsync(app, """
                INSERT INTO sync_runs (id, system_id, source, status, finished_at, error, uploaded_file_sha256)
                VALUES (gen_random_uuid(), $1, 'csv_upload', 'failed', now(), 'bad file', repeat('b', 64))
                """, _aws);
        }
        var campaign = await CampaignAsync(db, _aws);

        await SnapshotAsync(db, campaign);

        Assert.Equal(Snapshot.Ready, (await ReadCampaignAsync(db, campaign)).SnapshotStatus);
    }

    [Fact]
    public async Task ASystemWithNoAccessIsRefused()
    {
        var db = await OrgAsync();
        var empty = Guid.CreateVersion7();
        await using (var app = await db.OpenAsAppAsync())
        {
            await Sql.ExecAsync(app, "INSERT INTO systems (id, name, kind) VALUES ($1, 'Slack', 'csv')", empty);
            await Sql.ExecAsync(app, """
                INSERT INTO sync_runs (id, system_id, source, status, finished_at, uploaded_file_sha256)
                VALUES (gen_random_uuid(), $1, 'csv_upload', 'succeeded', now(), repeat('c', 64))
                """, empty);
        }
        var campaign = await CampaignAsync(db, empty);

        await SnapshotAsync(db, campaign);

        var read = await ReadCampaignAsync(db, campaign);
        Assert.Equal((Snapshot.Failed, "None of the chosen systems has any access to review."), (read.SnapshotStatus, Problems(read)));
    }

    [Fact]
    public async Task AnItemNobodyCanReviewFailsTheSnapshotAndIsListed()
    {
        var db = await OrgAsync();
        await using (var app = await db.OpenAsAppAsync())
        {
            // Olu's person now matches the only enabled Admin's login, and the owner is disabled:
            // nobody is left who may review Olu's own access.
            await Sql.ExecAsync(app, "UPDATE users SET disabled_at = now() WHERE id IN ($1, $2)", _secondAdmin, _owner);
            await Sql.ExecAsync(app, "UPDATE people SET email = 'admin@x.test' WHERE employee_id = 'E9'");
        }
        var campaign = await CampaignAsync(db, _aws);

        await SnapshotAsync(db, campaign);

        var read = await ReadCampaignAsync(db, campaign);
        Assert.Equal(Snapshot.Failed, read.SnapshotStatus);
        Assert.Equal("AWS: olu (ReadOnly) has nobody who can review it.", Problems(read));
        Assert.Empty(await ItemsAsync(db, campaign));
    }

    [Fact]
    public async Task OnlyADraftWaitingForItsSnapshotIsTaken()
    {
        var db = await OrgAsync();
        var campaign = await CampaignAsync(db, _aws);
        await using (var app = await db.OpenAsAppAsync())
        {
            await Sql.ExecAsync(app, "UPDATE campaigns SET snapshot_status = 'failed', snapshot_at = now() WHERE id = $1", campaign);
        }

        await SnapshotAsync(db, campaign);

        Assert.Empty(await ItemsAsync(db, campaign));
    }

    [Fact]
    public async Task ADraftCannotGoLiveWithoutItsItems()
    {
        var db = await OrgAsync();
        var campaign = await CampaignAsync(db, _aws);
        await using var app = await db.OpenAsAppAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => Sql.ExecAsync(app,
            "UPDATE campaigns SET status = 'active', activated_at = now() WHERE id = $1", campaign));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
    }
}
