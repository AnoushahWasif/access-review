using System.Security.Cryptography;
using AccessReview.Core.Database;
using Npgsql;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(AccessReview.Tests.Database.PostgresFixture))]

namespace AccessReview.Tests.Database;

/// <summary>
/// One PostgreSQL container for the whole test run, with the two roles from decision 14:
/// the migrator owns the schema, the app role only gets what the migrations grant it.
/// Each test asks for its own database, so tests never see each other's rows.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    public const string MigratorRole = "access_review_migrator";
    public const string AppRole = "access_review_app";

    // Same major version as production; pinned by digest so a re-pushed tag can't change it.
    private const string Image =
        "postgres:18.6@sha256:e3d24f6906d0760bf4da0dae872415391ededefad23fd471c47dc53b0ddf3c42";

    // Every test starts its own app on its own database; headroom for the ones running at once.
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(Image)
        .WithCommand("-c", "max_connections=300")
        .Build();
    private readonly string _migratorPassword;
    private readonly string _appPassword;

    public PostgresFixture()
    {
        _migratorPassword = RandomHex();
        _appPassword = RandomHex();
    }

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync(TestContext.Current.CancellationToken);
        // Passwords can't be bind parameters in CREATE ROLE; these are random hex made above.
        await ExecuteAsAdminAsync(
            $"CREATE ROLE {MigratorRole} LOGIN PASSWORD '{_migratorPassword}'; " +
            $"CREATE ROLE {AppRole} LOGIN PASSWORD '{_appPassword}';");
    }

    public async Task<TestDatabase> CreateDatabaseAsync()
    {
        var name = $"t_{Guid.NewGuid():N}";
        await ExecuteAsAdminAsync($"CREATE DATABASE {name} OWNER {MigratorRole}");
        return new TestDatabase(
            ConnectionString(name, MigratorRole, _migratorPassword),
            ConnectionString(name, AppRole, _appPassword));
    }

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    private string ConnectionString(string database, string user, string password) =>
        new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
        {
            Database = database,
            Username = user,
            Password = password,
            // Pools are kept per connection string and outlive the test, and every test has its
            // own database, so pooled idle connections pile up past the server's limit.
            Pooling = false,
        }.ConnectionString;

    private static string RandomHex() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    private async Task ExecuteAsAdminAsync(string sql)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(_container.GetConnectionString());
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }
}

public sealed record TestDatabase(string MigratorConnectionString, string AppConnectionString)
{
    public async Task<TestDatabase> MigrateAsync()
    {
        await using var migrator = await OpenAsMigratorAsync();
        await MigrationRunner.ApplyAsync(migrator, MigrationScripts.Embedded(), TestContext.Current.CancellationToken);
        return this;
    }

    public async Task<NpgsqlConnection> OpenAsMigratorAsync() => await OpenAsync(MigratorConnectionString);

    public async Task<NpgsqlConnection> OpenAsAppAsync() => await OpenAsync(AppConnectionString);

    private static async Task<NpgsqlConnection> OpenAsync(string connectionString)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return connection;
    }
}
