using System.Diagnostics;
using AccessReview.Core.Database;
using AccessReview.Web;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace AccessReview.Tests.Database;

public sealed class MigrateCommandTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Migration[] Migrations = [new(1, "create_a", "CREATE TABLE a (id int);")];

    private static IConfiguration Config(string? migrator, string? app = null, string? lockWait = null) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Migrator"] = migrator,
                ["ConnectionStrings:App"] = app,
                ["Migrate:LockWaitSeconds"] = lockWait,
            })
            .Build();

    [Fact]
    public async Task AppliesThenReportsUpToDate()
    {
        var db = await postgres.CreateDatabaseAsync();
        using var first = new StringWriter();
        using var second = new StringWriter();

        Assert.Equal(MigrateCommand.Ok, await MigrateCommand.RunAsync(Config(db.MigratorConnectionString), Migrations, first, Ct));
        Assert.Equal(MigrateCommand.Ok, await MigrateCommand.RunAsync(Config(db.MigratorConnectionString), Migrations, second, Ct));

        Assert.Contains("Applied 1: 0001_create_a.sql", first.ToString(), StringComparison.Ordinal);
        Assert.Contains("Database is up to date.", second.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingMigratorConnectionStringIsRefusedEvenWhenTheAppOneIsSet()
    {
        var db = await postgres.CreateDatabaseAsync();
        using var output = new StringWriter();

        var exitCode = await MigrateCommand.RunAsync(Config(null, db.AppConnectionString), Migrations, output, Ct);

        Assert.Equal(MigrateCommand.NotConfigured, exitCode);
        Assert.Contains("ConnectionStrings:Migrator is not set", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnotherMigrationHoldingTheLockFailsTheDeployInsteadOfHangingIt()
    {
        var db = await postgres.CreateDatabaseAsync();
        await using var holder = await db.OpenAsMigratorAsync();
        await using (var hold = new NpgsqlCommand($"SELECT pg_advisory_lock({MigrationRunner.LockKey})", holder))
        {
            await hold.ExecuteScalarAsync(Ct);
        }
        using var output = new StringWriter();
        var waited = Stopwatch.StartNew();

        var exitCode = await MigrateCommand.RunAsync(Config(db.MigratorConnectionString, lockWait: "1"), Migrations, output, Ct);

        Assert.Equal(MigrateCommand.Failed, exitCode);
        Assert.Contains("Another migration is running", output.ToString(), StringComparison.Ordinal);
        Assert.InRange(waited.Elapsed, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("soon")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("")]
    public async Task ALockWaitThatIsNotWholeSecondsIsRefused(string lockWait)
    {
        var db = await postgres.CreateDatabaseAsync();
        using var output = new StringWriter();

        var exitCode = await MigrateCommand.RunAsync(Config(db.MigratorConnectionString, lockWait: lockWait), Migrations, output, Ct);

        Assert.Equal(MigrateCommand.NotConfigured, exitCode);
        Assert.Contains("Migrate:LockWaitSeconds must be a whole number", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnreachableDatabaseFailsWithoutLeakingThePassword()
    {
        // Nothing listens on port 1. The password is a marker to look for in the output.
        const string connectionString = "Host=127.0.0.1;Port=1;Username=x;Password=marker;Timeout=2";
        using var output = new StringWriter();

        var exitCode = await MigrateCommand.RunAsync(Config(connectionString), Migrations, output, Ct);

        Assert.Equal(MigrateCommand.Failed, exitCode);
        Assert.DoesNotContain("marker", output.ToString(), StringComparison.Ordinal);
    }
}
