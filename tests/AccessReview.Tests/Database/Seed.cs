using AccessReview.Core.Database;
using Npgsql;

namespace AccessReview.Tests.Database;

/// <summary>
/// One small review, written through the app role: an admin, a reviewer, a person under review
/// who also has a login, a GitHub system with one succeeded sync, one grant and an active
/// campaign with a single undecided item.
/// </summary>
public sealed record Seed(
    Guid Admin, Guid Reviewer, Guid Subject, Guid Person, Guid System, Guid Sync,
    Guid Account, Guid Entitlement, Guid Grant, Guid Campaign, Guid Item)
{
    public static async Task<(TestDatabase Db, Seed Seed)> CreateAsync(
        PostgresFixture postgres, bool privileged = false)
    {
        var db = await postgres.CreateDatabaseAsync();
        await using (var migrator = await db.OpenAsMigratorAsync())
        {
            await MigrationRunner.ApplyAsync(migrator, MigrationScripts.Embedded(), TestContext.Current.CancellationToken);
        }
        await using var app = await db.OpenAsAppAsync();

        var s = new Seed(
            Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(),
            Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(),
            Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());

        await Sql.ExecAsync(app, """
            INSERT INTO users (id, email, normalized_email, role) VALUES
                ($1, 'admin@example.test', 'ADMIN@EXAMPLE.TEST', 'admin'),
                ($2, 'lead@example.test', 'LEAD@EXAMPLE.TEST', 'member'),
                ($3, 'dev@example.test', 'DEV@EXAMPLE.TEST', 'member')
            """, s.Admin, s.Reviewer, s.Subject);
        await Sql.ExecAsync(app, """
            INSERT INTO people (id, employee_id, email, display_name, department, status, user_id)
            VALUES ($1, 'E100', 'dev@example.test', 'Dev One', 'Engineering', 'active', $2)
            """, s.Person, s.Subject);
        await Sql.ExecAsync(app, "INSERT INTO systems (id, name, kind, owner_user_id) VALUES ($1, 'GitHub', 'github', $2)",
            s.System, s.Admin);
        await Sql.ExecAsync(app, """
            INSERT INTO sync_runs (id, system_id, source, status, finished_at)
            VALUES ($1, $2, 'github_fetch', 'succeeded', now())
            """, s.Sync, s.System);
        await Sql.ExecAsync(app, """
            INSERT INTO accounts (id, system_id, external_id, login, person_id, link_source)
            VALUES ($1, $2, '583231', 'dev-one', $3, 'email')
            """, s.Account, s.System, s.Person);
        await Sql.ExecAsync(app, """
            INSERT INTO entitlements (id, system_id, key, display_name, privileged)
            VALUES ($1, $2, 'org:admin', 'Organisation owner', $3)
            """, s.Entitlement, s.System, privileged);
        await Sql.ExecAsync(app, """
            INSERT INTO grants (id, account_id, entitlement_id, first_seen_sync_id, last_seen_sync_id)
            VALUES ($1, $2, $3, $4, $4)
            """, s.Grant, s.Account, s.Entitlement, s.Sync);
        await Sql.ExecAsync(app, """
            INSERT INTO campaigns (id, name, status, due_on, created_by, activated_at, system_ids, snapshot_status, snapshot_at)
            VALUES ($1, 'Q1 review', 'active', DATE '2027-01-31', $2, now(), ARRAY[$3], 'ready', now())
            """, s.Campaign, s.Admin, s.System);
        await Sql.ExecAsync(app, "INSERT INTO campaign_systems VALUES ($1, $2, $3)", s.Campaign, s.System, s.Sync);
        await s.InsertItemAsync(app, s.Item, s.Reviewer, privileged);
        return (db, s);
    }

    public Task InsertItemAsync(NpgsqlConnection app, Guid itemId, Guid reviewer, bool privileged = false) =>
        Sql.ExecAsync(app, """
            INSERT INTO campaign_items (id, campaign_id, grant_id, system_name, account_login, account_external_id,
                person_id, person_display_name, person_status, entitlement_key, entitlement_display_name,
                privileged, reviewer_user_id)
            VALUES ($1, $2, $3, 'GitHub', 'dev-one', '583231', $4, 'Dev One', 'active', 'org:admin',
                'Organisation owner', $5, $6)
            """, itemId, Campaign, Grant, Person, privileged, reviewer);

    /// <summary>Closes the campaign the way decision 8 says: items first, status last, one transaction.</summary>
    public async Task CloseAsync(NpgsqlConnection app)
    {
        await using var transaction = await app.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await Sql.ExecAsync(app, """
            UPDATE campaign_items SET decision = 'not_reviewed', decided_at = now()
            WHERE campaign_id = $1 AND decision IS NULL
            """, Campaign);
        await Sql.ExecAsync(app, """
            UPDATE campaigns SET status = 'closed', closed_at = now(), closed_by = $2 WHERE id = $1
            """, Campaign, Admin);
        await transaction.CommitAsync(TestContext.Current.CancellationToken);
    }
}

internal static class Sql
{
    public static async Task ExecAsync(NpgsqlConnection connection, string sql, params object?[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });
        }
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    public static async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql, params object?[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });
        }
        return await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Runs the statement, expects Postgres to refuse it, and returns the SQLSTATE.</summary>
    public static async Task<string> RefusedAsync(NpgsqlConnection connection, string sql, params object?[] values)
    {
        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(connection, sql, values));
        return error.SqlState;
    }
}
