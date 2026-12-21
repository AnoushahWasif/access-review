using System.Diagnostics;
using AccessReview.Core.Database;
using Npgsql;

namespace AccessReview.Tests.Database;

public sealed class MigrationRunnerTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Migration CreateA = new(1, "create_a", "CREATE TABLE a (id int PRIMARY KEY);");
    private static readonly Migration FillA = new(2, "fill_a", "INSERT INTO a VALUES (1), (2);");

    [Fact]
    public async Task AppliesPendingMigrationsInOrderAndRecordsEach()
    {
        var db = await postgres.CreateDatabaseAsync();
        await using var connection = await db.OpenAsMigratorAsync();

        var applied = await MigrationRunner.ApplyAsync(connection, [CreateA, FillA], Ct);

        Assert.Equal(new[] { CreateA, FillA }, applied);
        Assert.Equal(2L, await ScalarAsync(connection, "SELECT count(*) FROM a"));
        Assert.Equal(CreateA.Sha256,
            await ScalarAsync(connection, "SELECT sha256 FROM schema_migrations WHERE version = 1"));
    }

    [Fact]
    public async Task SecondRunAppliesNothing()
    {
        var db = await postgres.CreateDatabaseAsync();
        await using var connection = await db.OpenAsMigratorAsync();
        await MigrationRunner.ApplyAsync(connection, [CreateA, FillA], Ct);

        var applied = await MigrationRunner.ApplyAsync(connection, [CreateA, FillA], Ct);

        Assert.Empty(applied);
        Assert.Equal(2L, await ScalarAsync(connection, "SELECT count(*) FROM a"));
    }

    [Fact]
    public async Task FailingMigrationLeavesNothingBehindAndCanBeRetried()
    {
        var db = await postgres.CreateDatabaseAsync();
        await using var connection = await db.OpenAsMigratorAsync();
        var broken = new Migration(2, "add_b", "CREATE TABLE b (id int); SELECT 1 / 0;");

        await Assert.ThrowsAsync<PostgresException>(() => MigrationRunner.ApplyAsync(connection, [CreateA, broken], Ct));

        Assert.Equal(1L, await ScalarAsync(connection, "SELECT count(*) FROM schema_migrations"));
        Assert.Equal(0L, await ScalarAsync(connection,
            "SELECT count(*) FROM information_schema.tables WHERE table_name = 'b'"));

        // A file that never applied may still be fixed; only applied files are frozen.
        var fixedB = new Migration(2, "add_b", "CREATE TABLE b (id int);");
        Assert.Equal(new[] { fixedB }, await MigrationRunner.ApplyAsync(connection, [CreateA, fixedB], Ct));
    }

    [Fact]
    public async Task EditedAppliedMigrationIsRefused()
    {
        var db = await postgres.CreateDatabaseAsync();
        await using var connection = await db.OpenAsMigratorAsync();
        await MigrationRunner.ApplyAsync(connection, [CreateA], Ct);
        var edited = CreateA with { Sql = "CREATE TABLE a (id bigint PRIMARY KEY);" };

        var error = await Assert.ThrowsAsync<MigrationException>(
            () => MigrationRunner.ApplyAsync(connection, [edited, FillA], Ct));

        Assert.Contains("0001_create_a.sql was changed after it was applied", error.Message, StringComparison.Ordinal);
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT count(*) FROM schema_migrations"));
    }

    [Fact]
    public async Task DatabaseAheadOfTheBuildIsRefused()
    {
        var db = await postgres.CreateDatabaseAsync();
        await using var connection = await db.OpenAsMigratorAsync();
        await MigrationRunner.ApplyAsync(connection, [CreateA, FillA], Ct);

        var error = await Assert.ThrowsAsync<MigrationException>(
            () => MigrationRunner.ApplyAsync(connection, [CreateA], Ct));

        Assert.Contains("0002_fill_a", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LineEndingsDoNotChangeTheHash()
    {
        var unix = new Migration(1, "x", "SELECT 1;\nSELECT 2;\n");
        var windows = new Migration(1, "x", "SELECT 1;\r\nSELECT 2;\r\n");

        Assert.Equal(unix.Sha256, windows.Sha256);
        Assert.NotEqual(unix.Sha256, new Migration(1, "x", "SELECT 1;\nSELECT 3;\n").Sha256);
    }

    [Fact]
    public async Task TwoRunnersAtOnceApplyEachMigrationOnce()
    {
        var db = await postgres.CreateDatabaseAsync();
        await using var first = await db.OpenAsMigratorAsync();
        await using var second = await db.OpenAsMigratorAsync();
        // Slow enough that both runners are inside ApplyAsync at the same time.
        var slow = new Migration(1, "slow_create_a", "SELECT pg_sleep(0.5); CREATE TABLE a (id int PRIMARY KEY);");

        var results = await Task.WhenAll(
            MigrationRunner.ApplyAsync(first, [slow, FillA], Ct),
            MigrationRunner.ApplyAsync(second, [slow, FillA], Ct));

        Assert.Equal(2, results.Sum(r => r.Count));
        Assert.Contains(results, r => r.Count == 0);
        Assert.Equal(2L, await ScalarAsync(first, "SELECT count(*) FROM a"));
    }

    [Fact]
    public async Task GivesUpWhenAnotherRunnerHoldsTheLockTooLong()
    {
        var db = await postgres.CreateDatabaseAsync();
        await using var holder = await db.OpenAsMigratorAsync();
        await using var runner = await db.OpenAsMigratorAsync();
        await HoldLockAsync(holder);
        var waited = Stopwatch.StartNew();

        var error = await Assert.ThrowsAsync<MigrationException>(
            () => MigrationRunner.ApplyAsync(runner, [CreateA], TimeSpan.FromSeconds(1), Ct));

        Assert.StartsWith("Another migration is running", error.Message, StringComparison.Ordinal);
        Assert.InRange(waited.Elapsed, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));
        Assert.Equal(0L, await ScalarAsync(holder,
            "SELECT count(*) FROM information_schema.tables WHERE table_name = 'schema_migrations'"));
    }

    [Fact]
    public async Task GoesAheadOnceTheOtherRunnerLetsGo()
    {
        var db = await postgres.CreateDatabaseAsync();
        await using var holder = await db.OpenAsMigratorAsync();
        await using var runner = await db.OpenAsMigratorAsync();
        await HoldLockAsync(holder);

        var apply = MigrationRunner.ApplyAsync(runner, [CreateA], TimeSpan.FromSeconds(30), Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(600), Ct);
        Assert.False(apply.IsCompleted); // still waiting, not failed and not applied around the lock
        await ScalarAsync(holder, $"SELECT pg_advisory_unlock({MigrationRunner.LockKey})");

        Assert.Equal(new[] { CreateA }, await apply);
    }

    [Fact]
    public async Task ZeroWaitTriesOnceAndANegativeWaitIsRefused()
    {
        var db = await postgres.CreateDatabaseAsync();
        await using var holder = await db.OpenAsMigratorAsync();
        await using var runner = await db.OpenAsMigratorAsync();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => MigrationRunner.ApplyAsync(runner, [CreateA], TimeSpan.FromSeconds(-1), Ct));

        // Free lock: zero wait is enough. Held lock: fails at once.
        Assert.Equal(new[] { CreateA }, await MigrationRunner.ApplyAsync(runner, [CreateA], TimeSpan.Zero, Ct));
        await HoldLockAsync(holder);
        await Assert.ThrowsAsync<MigrationException>(
            () => MigrationRunner.ApplyAsync(runner, [CreateA], TimeSpan.Zero, Ct));
    }

    [Fact]
    public async Task CancellingWhileWaitingStopsWithoutApplying()
    {
        var db = await postgres.CreateDatabaseAsync();
        await using var holder = await db.OpenAsMigratorAsync();
        await using var runner = await db.OpenAsMigratorAsync();
        await HoldLockAsync(holder);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(500));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => MigrationRunner.ApplyAsync(runner, [CreateA], TimeSpan.FromMinutes(5), cancel.Token));
    }

    private static async Task HoldLockAsync(NpgsqlConnection connection) =>
        await ScalarAsync(connection, $"SELECT pg_advisory_lock({MigrationRunner.LockKey})");

    private static async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }
}
