using AccessReview.Core.Database;
using Npgsql;

namespace AccessReview.Tests.Database;

public sealed class SchemaTests(PostgresFixture postgres)
{
    private const string NotInPrerequisiteState = "55000";
    private const string CheckViolation = "23514";
    private const string UniqueViolation = "23505";
    private const string InsufficientPrivilege = "42501";

    // Every table and exactly what the app role may do with it. A new table fails this test
    // until someone decides its grants here.
    private static readonly Dictionary<string, string> AppGrants = new()
    {
        ["schema_migrations"] = "SELECT",
        ["users"] = "INSERT,SELECT,UPDATE",
        ["people"] = "INSERT,SELECT,UPDATE",
        ["systems"] = "INSERT,SELECT,UPDATE",
        ["sync_runs"] = "INSERT,SELECT,UPDATE",
        ["accounts"] = "INSERT,SELECT,UPDATE",
        ["entitlements"] = "INSERT,SELECT,UPDATE",
        ["grants"] = "INSERT,SELECT,UPDATE",
        ["campaigns"] = "INSERT,SELECT,UPDATE",
        ["campaign_systems"] = "INSERT,SELECT",
        ["campaign_items"] = "INSERT,SELECT,UPDATE",
        ["remediations"] = "INSERT,SELECT,UPDATE",
        ["user_claims"] = "INSERT,SELECT,UPDATE",
        ["user_logins"] = "DELETE,INSERT,SELECT,UPDATE",
        ["user_tokens"] = "DELETE,INSERT,SELECT,UPDATE",
        ["data_protection_keys"] = "INSERT,SELECT",
        ["invitations"] = "INSERT,SELECT,UPDATE",
        ["audit_events"] = "INSERT,SELECT",
        ["jobs"] = "INSERT,SELECT,UPDATE",
        ["uploads"] = "INSERT,SELECT,UPDATE",
        ["reminders"] = "DELETE,INSERT,SELECT,UPDATE",
        ["approvals"] = "INSERT,SELECT,UPDATE",
    };

    [Fact]
    public async Task AppRoleHasExactlyTheDeclaredGrantsOnEveryTable()
    {
        // As the owner: information_schema only lists tables the current role can touch, so
        // asking as the app role would hide exactly the table nobody granted anything on.
        var (db, _) = await Seed.CreateAsync(postgres);
        await using var owner = await db.OpenAsMigratorAsync();

        var actual = new Dictionary<string, string>();
        await using (var command = new NpgsqlCommand("""
            SELECT t.table_name,
                   COALESCE(string_agg(g.privilege_type, ',' ORDER BY g.privilege_type), '')
            FROM information_schema.tables t
            LEFT JOIN information_schema.role_table_grants g
                   ON g.table_name = t.table_name AND g.table_schema = t.table_schema
                  AND g.grantee = 'access_review_app'
            WHERE t.table_schema = 'public' AND t.table_type = 'BASE TABLE'
            GROUP BY t.table_name
            """, owner))
        await using (var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken))
        {
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                actual[reader.GetString(0)] = reader.GetString(1);
            }
        }

        Assert.Equal(AppGrants.OrderBy(g => g.Key), actual.OrderBy(g => g.Key));
    }

    [Theory]
    [InlineData("DELETE FROM people")]
    [InlineData("DELETE FROM users")]
    [InlineData("TRUNCATE people")]
    [InlineData("CREATE TABLE extra (id int)")]
    [InlineData("ALTER TABLE campaign_items DISABLE TRIGGER campaign_items_frozen_when_closed")]
    [InlineData("DROP TRIGGER campaigns_frozen_when_closed ON campaigns")]
    public async Task AppRoleCannotDeleteOrChangeTheSchema(string sql)
    {
        var (db, _) = await Seed.CreateAsync(postgres);
        await using var app = await db.OpenAsAppAsync();

        Assert.Equal(InsufficientPrivilege, await Sql.RefusedAsync(app, sql));
    }

    [Fact]
    public async Task ClosedCampaignItemsCannotChange()
    {
        var (db, s) = await Seed.CreateAsync(postgres);
        await using var app = await db.OpenAsAppAsync();
        await s.CloseAsync(app);

        Assert.Equal("not_reviewed", await Sql.ScalarAsync(app, "SELECT decision FROM campaign_items WHERE id = $1", s.Item));
        Assert.Equal(NotInPrerequisiteState, await Sql.RefusedAsync(app,
            "UPDATE campaign_items SET decision = 'revoke', decided_by = $2 WHERE id = $1", s.Item, s.Reviewer));
        Assert.Equal(NotInPrerequisiteState, await Sql.RefusedAsync(app,
            "UPDATE campaign_items SET reviewer_user_id = $2 WHERE id = $1", s.Item, s.Admin));
    }

    [Fact]
    public async Task ClosedCampaignTakesNoNewItemsOrSystems()
    {
        var (db, s) = await Seed.CreateAsync(postgres);
        await using var app = await db.OpenAsAppAsync();
        await s.CloseAsync(app);

        var error = await Assert.ThrowsAsync<PostgresException>(
            () => s.InsertItemAsync(app, Guid.CreateVersion7(), s.Reviewer));
        Assert.Equal(NotInPrerequisiteState, error.SqlState);
        Assert.Equal(NotInPrerequisiteState, await Sql.RefusedAsync(app,
            "INSERT INTO campaign_systems VALUES ($1, $2, $3)", s.Campaign, s.System, s.Sync));
    }

    [Theory]
    [InlineData("UPDATE campaigns SET status = 'active', closed_at = NULL, closed_by = NULL WHERE id = $1")]
    [InlineData("UPDATE campaigns SET name = 'renamed' WHERE id = $1")]
    public async Task ClosedCampaignStaysClosed(string sql)
    {
        var (db, s) = await Seed.CreateAsync(postgres);
        await using var app = await db.OpenAsAppAsync();
        await s.CloseAsync(app);

        Assert.Equal(NotInPrerequisiteState, await Sql.RefusedAsync(app, sql, s.Campaign));
    }

    [Fact]
    public async Task ClosingInTheWrongOrderFails()
    {
        // Decision 8: flip the status last. Flipped first, the item updates hit the trigger.
        var (db, s) = await Seed.CreateAsync(postgres);
        await using var app = await db.OpenAsAppAsync();

        await using var transaction = await app.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await Sql.ExecAsync(app, "UPDATE campaigns SET status = 'closed', closed_at = now(), closed_by = $2 WHERE id = $1",
            s.Campaign, s.Admin);
        Assert.Equal(NotInPrerequisiteState, await Sql.RefusedAsync(app,
            "UPDATE campaign_items SET decision = 'not_reviewed', decided_at = now() WHERE id = $1", s.Item));
    }

    [Fact]
    public async Task KeepingAPrivilegedGrantNeedsAReason()
    {
        var (db, s) = await Seed.CreateAsync(postgres, privileged: true);
        await using var app = await db.OpenAsAppAsync();
        const string keep = "UPDATE campaign_items SET decision = 'keep', decided_at = now(), decided_by = $2, reason = $3 WHERE id = $1";

        Assert.Equal(CheckViolation, await Sql.RefusedAsync(app, keep, s.Item, s.Reviewer, null));
        Assert.Equal(CheckViolation, await Sql.RefusedAsync(app, keep, s.Item, s.Reviewer, "   "));
        await Sql.ExecAsync(app, keep, s.Item, s.Reviewer, "Runs the billing on-call rota");
    }

    [Fact]
    public async Task KeepingAFlaggedGrantNeedsAReason()
    {
        var (db, s) = await Seed.CreateAsync(postgres);
        await using var app = await db.OpenAsAppAsync();
        await Sql.ExecAsync(app, "UPDATE campaign_items SET hints = '{leaver}' WHERE id = $1", s.Item);

        Assert.Equal(CheckViolation, await Sql.RefusedAsync(app,
            "UPDATE campaign_items SET decision = 'keep', decided_at = now(), decided_by = $2 WHERE id = $1",
            s.Item, s.Reviewer));
    }

    [Fact]
    public async Task PlainKeepAndRevokeNeedNoReason()
    {
        var (db, s) = await Seed.CreateAsync(postgres);
        await using var app = await db.OpenAsAppAsync();
        const string decide = "UPDATE campaign_items SET decision = $3, decided_at = now(), decided_by = $2 WHERE id = $1";

        await Sql.ExecAsync(app, decide, s.Item, s.Reviewer, "keep");
        await Sql.ExecAsync(app, decide, s.Item, s.Reviewer, "revoke");
    }

    [Fact]
    public async Task ADecisionAlwaysRecordsWhoMadeIt()
    {
        var (db, s) = await Seed.CreateAsync(postgres);
        await using var app = await db.OpenAsAppAsync();

        Assert.Equal(CheckViolation, await Sql.RefusedAsync(app,
            "UPDATE campaign_items SET decision = 'revoke', decided_at = now() WHERE id = $1", s.Item));
    }

    [Fact]
    public async Task NobodyIsAssignedTheirOwnAccess()
    {
        var (db, s) = await Seed.CreateAsync(postgres);
        await using var app = await db.OpenAsAppAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(
            () => s.InsertItemAsync(app, Guid.CreateVersion7(), reviewer: s.Subject));
        Assert.Equal(CheckViolation, error.SqlState);
        Assert.Equal(CheckViolation, await Sql.RefusedAsync(app,
            "UPDATE campaign_items SET reviewer_user_id = $2 WHERE id = $1", s.Item, s.Subject));
    }

    [Fact]
    public async Task NobodyDecidesOnTheirOwnAccess()
    {
        var (db, s) = await Seed.CreateAsync(postgres);
        await using var app = await db.OpenAsAppAsync();

        Assert.Equal(CheckViolation, await Sql.RefusedAsync(app,
            "UPDATE campaign_items SET decision = 'keep', decided_at = now(), decided_by = $2 WHERE id = $1",
            s.Item, s.Subject));
    }

    [Fact]
    public async Task OnlyOneSyncRunsPerSystemAtATime()
    {
        var (db, s) = await Seed.CreateAsync(postgres);
        await using var app = await db.OpenAsAppAsync();
        const string start = "INSERT INTO sync_runs (id, system_id, source, status) VALUES ($1, $2, 'github_fetch', 'running')";

        await Sql.ExecAsync(app, start, Guid.CreateVersion7(), s.System);
        Assert.Equal(UniqueViolation, await Sql.RefusedAsync(app, start, Guid.CreateVersion7(), s.System));
    }

    [Fact]
    public async Task APersonCannotManageThemselves()
    {
        var (db, s) = await Seed.CreateAsync(postgres);
        await using var app = await db.OpenAsAppAsync();

        Assert.Equal(CheckViolation, await Sql.RefusedAsync(app,
            "UPDATE people SET manager_id = id WHERE id = $1", s.Person));
    }

    [Fact]
    public async Task AVerifiedRemediationIsFinal()
    {
        var (db, s) = await Seed.CreateAsync(postgres);
        await using var app = await db.OpenAsAppAsync();
        var remediation = Guid.CreateVersion7();
        await Sql.ExecAsync(app, """
            INSERT INTO remediations (id, campaign_item_id, grant_id, status, due_on, verified_at, verified_by_sync_id)
            VALUES ($1, $2, $3, 'verified', DATE '2027-02-14', now(), $4)
            """, remediation, s.Item, s.Grant, s.Sync);

        Assert.Equal(NotInPrerequisiteState, await Sql.RefusedAsync(app,
            "UPDATE remediations SET status = 'open', verified_at = NULL, verified_by_sync_id = NULL WHERE id = $1",
            remediation));
    }

    [Fact]
    public async Task OneGithubInstallationHasOneSystem()
    {
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();
        await using var app = await db.OpenAsAppAsync();
        const string github = "INSERT INTO systems (id, name, kind, github_installation_id) VALUES ($1, $2, 'github', 42)";
        const string csv = "INSERT INTO systems (id, name, kind) VALUES ($1, $2, 'csv')";

        await Sql.ExecAsync(app, github, Guid.CreateVersion7(), "GitHub org");
        Assert.Equal(UniqueViolation, await Sql.RefusedAsync(app, github, Guid.CreateVersion7(), "GitHub org again"));
        // CSV systems have no installation, and any number of them is fine.
        await Sql.ExecAsync(app, csv, Guid.CreateVersion7(), "Slack");
        await Sql.ExecAsync(app, csv, Guid.CreateVersion7(), "AWS IAM");
    }

    // A database that already has the duplicate #83 allowed can't take the index. The migration says which
    // installation, instead of Postgres's bare "could not create unique index".
    [Fact]
    public async Task MigrationNamesAnInstallationThatAlreadyHasTwoSystems()
    {
        var db = await postgres.CreateDatabaseAsync();
        await using var migrator = await db.OpenAsMigratorAsync();
        var ct = TestContext.Current.CancellationToken;
        var all = MigrationScripts.Embedded();
        await MigrationRunner.ApplyAsync(migrator, all.TakeWhile(m => m.FileName != "0010_one_system_per_installation.sql").ToList(), ct);
        const string github = "INSERT INTO systems (id, name, kind, github_installation_id) VALUES ($1, $2, 'github', 42)";
        await Sql.ExecAsync(migrator, github, Guid.CreateVersion7(), "GitHub org");
        await Sql.ExecAsync(migrator, github, Guid.CreateVersion7(), "GitHub org again");

        var error = await Assert.ThrowsAsync<PostgresException>(() => MigrationRunner.ApplyAsync(migrator, all, ct));

        Assert.Equal("GitHub installation 42 has more than one system", error.MessageText);
        Assert.StartsWith("Keep one system per installation", error.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmbeddedMigrationsApplyOnceAndThenAreUpToDate()
    {
        var db = await postgres.CreateDatabaseAsync();
        await using var migrator = await db.OpenAsMigratorAsync();
        var ct = TestContext.Current.CancellationToken;

        var first = await MigrationRunner.ApplyAsync(migrator, MigrationScripts.Embedded(), ct);
        var second = await MigrationRunner.ApplyAsync(migrator, MigrationScripts.Embedded(), ct);

        Assert.Equal("0001_initial.sql 0002_identity.sql 0003_data_protection_keys.sql 0004_invitations.sql 0005_audit_events.sql 0006_jobs.sql 0007_uploads.sql 0008_campaign_snapshot.sql 0009_totp_reset.sql 0010_one_system_per_installation.sql 0011_users_no_person.sql 0012_reminders.sql 0013_approvals.sql 0014_company_sign_in.sql", string.Join(' ', first.Select(m => m.FileName)));
        Assert.Empty(second);
    }
}
