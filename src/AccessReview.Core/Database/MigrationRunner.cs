using System.Data;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Npgsql;

namespace AccessReview.Core.Database;

public static class MigrationRunner
{
    // The key can be any number, as long as every copy of the app uses the same one.
    internal const long LockKey = 7301946207215313;
    private const string TryLock = "SELECT pg_try_advisory_lock(7301946207215313)";
    private const string Unlock = "SELECT pg_advisory_unlock(7301946207215313)";
    private static readonly TimeSpan LockPoll = TimeSpan.FromMilliseconds(250);

    /// <summary>How long a runner waits for another one to finish before giving up.</summary>
    public static readonly TimeSpan DefaultLockWait = TimeSpan.FromMinutes(2);

    private const string CreateHistoryTable = """
        CREATE TABLE IF NOT EXISTS schema_migrations (
            version    integer     PRIMARY KEY,
            name       text        NOT NULL,
            sha256     text        NOT NULL,
            applied_at timestamptz NOT NULL DEFAULT now()
        )
        """;

    /// <summary>Applies every migration the database doesn't have yet, oldest first, and returns them.</summary>
    public static Task<IReadOnlyList<Migration>> ApplyAsync(
        NpgsqlConnection connection, IReadOnlyList<Migration> migrations, CancellationToken cancellationToken) =>
        ApplyAsync(connection, migrations, DefaultLockWait, cancellationToken);

    /// <summary>
    /// Applies every migration the database doesn't have yet, oldest first, and returns them. Waits up to
    /// <paramref name="lockWait"/> for another runner to finish, then fails rather than hanging the deploy.
    /// </summary>
    public static async Task<IReadOnlyList<Migration>> ApplyAsync(
        NpgsqlConnection connection, IReadOnlyList<Migration> migrations, TimeSpan lockWait,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(migrations);
        ArgumentOutOfRangeException.ThrowIfLessThan(lockWait, TimeSpan.Zero);

        // Session-level lock: a second runner (another deploy, a retry) waits here instead of
        // applying the same file twice.
        await TakeLockAsync(connection, lockWait, cancellationToken);
        try
        {
            await ExecuteAsync(connection, CreateHistoryTable, cancellationToken);
            var applied = await ReadAppliedAsync(connection, cancellationToken);
            CheckHistory(applied, migrations);

            var pending = migrations.Where(m => !applied.ContainsKey(m.Version)).ToList();
            foreach (var migration in pending)
            {
                await ApplyOneAsync(connection, migration, cancellationToken);
            }
            return pending;
        }
        finally
        {
            if (connection.State == ConnectionState.Open)
            {
                await ExecuteAsync(connection, Unlock, CancellationToken.None);
            }
        }
    }

    // pg_try_advisory_lock in a loop rather than pg_advisory_lock: the blocking call has no time limit,
    // so a hung migration (or a killed client whose session Postgres hasn't reaped yet) would leave the
    // next deploy waiting forever with no message.
    private static async Task TakeLockAsync(
        NpgsqlConnection connection, TimeSpan lockWait, CancellationToken cancellationToken)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            await using (var command = new NpgsqlCommand(TryLock, connection))
            {
                if (await command.ExecuteScalarAsync(cancellationToken) is true)
                {
                    return;
                }
            }
            if (waited.Elapsed >= lockWait)
            {
                throw new MigrationException(
                    $"Another migration is running: gave up waiting for its lock after {(int)lockWait.TotalSeconds} s. " +
                    "If none should be, a crashed run's session may still be open; look for it in pg_stat_activity.");
            }
            await Task.Delay(LockPoll, cancellationToken);
        }
    }

    private static void CheckHistory(
        Dictionary<int, (string Name, string Sha256)> applied, IReadOnlyList<Migration> migrations)
    {
        var known = migrations.ToDictionary(m => m.Version);
        foreach (var (version, (name, sha256)) in applied.OrderBy(a => a.Key))
        {
            if (!known.TryGetValue(version, out var migration))
            {
                throw new MigrationException(
                    $"The database has migration {version:D4}_{name}, which this build doesn't include. Is this an older build?");
            }
            if (migration.Name != name || migration.Sha256 != sha256)
            {
                throw new MigrationException(
                    $"{migration.FileName} was changed after it was applied. Add a new migration instead of editing an applied one.");
            }
        }
        if (applied.Count > 0 && applied.Keys.Max() != applied.Count)
        {
            throw new MigrationException(
                "The database's migration history has gaps, so this runner didn't build it. Refusing to continue.");
        }
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Migration SQL is embedded in the assembly at build time; no outside input reaches it.")]
    private static async Task ApplyOneAsync(
        NpgsqlConnection connection, Migration migration, CancellationToken cancellationToken)
    {
        // A failing file rolls back whole and isn't recorded, so the next run starts it again cleanly.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var script = new NpgsqlCommand(migration.Sql, connection, transaction))
        {
            await script.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var record = new NpgsqlCommand(
            "INSERT INTO schema_migrations (version, name, sha256) VALUES ($1, $2, $3)", connection, transaction))
        {
            record.Parameters.Add(new NpgsqlParameter { Value = migration.Version });
            record.Parameters.Add(new NpgsqlParameter { Value = migration.Name });
            record.Parameters.Add(new NpgsqlParameter { Value = migration.Sha256 });
            await record.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<Dictionary<int, (string Name, string Sha256)>> ReadAppliedAsync(
        NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var applied = new Dictionary<int, (string Name, string Sha256)>();
        await using var command = new NpgsqlCommand("SELECT version, name, sha256 FROM schema_migrations", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            applied[reader.GetInt32(0)] = (reader.GetString(1), reader.GetString(2));
        }
        return applied;
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Only called with constants from this class.")]
    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
