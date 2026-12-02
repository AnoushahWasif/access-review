using AccessReview.Core.Database;
using Npgsql;

namespace AccessReview.Web;

/// <summary><c>AccessReview.Web migrate</c>: applies pending migrations, then exits. Run once per deploy.</summary>
internal static class MigrateCommand
{
    public const int Ok = 0;
    public const int Failed = 1;
    public const int NotConfigured = 2;

    public static async Task<int> RunAsync(
        IConfiguration configuration, IReadOnlyList<Migration> migrations, TextWriter output,
        CancellationToken cancellationToken)
    {
        // Only the migrator role may change the schema; the app's own connection string is never used here.
        var connectionString = configuration.GetConnectionString("Migrator");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            await output.WriteLineAsync("ConnectionStrings:Migrator is not set.");
            return NotConfigured;
        }

        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            var applied = await MigrationRunner.ApplyAsync(connection, migrations, cancellationToken);

            await output.WriteLineAsync(applied.Count == 0
                ? "Database is up to date."
                : $"Applied {applied.Count}: {string.Join(", ", applied.Select(m => m.FileName))}");
            return Ok;
        }
        catch (MigrationException e)
        {
            await output.WriteLineAsync(e.Message);
            return Failed;
        }
        catch (NpgsqlException e)
        {
            await output.WriteLineAsync($"Migration failed: {e.Message}");
            return Failed;
        }
    }
}
