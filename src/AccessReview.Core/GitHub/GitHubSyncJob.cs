using System.Text.Json;
using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using AccessReview.Core.Jobs;
using AccessReview.Core.Remediations;
using AccessReview.Core.Systems;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Core.GitHub;

/// <summary>
/// Fetches a GitHub organisation and applies it as a sync run (S4, decision 11). The fetch runs
/// outside any transaction; only a complete fetch reaches the grants (SR13).
/// </summary>
public sealed class GitHubSyncJob(AppDbContext db, GitHubOrganisation github, AuditLog audit, TimeProvider time) : IJobHandler
{
    public const string JobKind = "github.sync";

    /// <summary>A run still "running" after this was left by a worker that died: the job lease has long gone.</summary>
    public static readonly TimeSpan StaleRun = JobQueue.Lease + TimeSpan.FromMinutes(1);

    public string Kind => JobKind;

    public async Task RunAsync(Job job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        using var payload = JsonDocument.Parse(job.Payload);
        var systemId = payload.RootElement.GetProperty("systemId").GetGuid();
        Guid? requestedBy = payload.RootElement.TryGetProperty("requestedBy", out var by) && by.ValueKind == JsonValueKind.String
            ? by.GetGuid()
            : null;

        var system = await db.Systems.AsNoTracking().SingleOrDefaultAsync(s => s.Id == systemId, cancellationToken);
        if (system is not { Kind: ConnectedSystem.GitHub, GithubInstallationId: { } installationId })
        {
            throw new InvalidOperationException("This system isn't a GitHub system with an installation.");
        }

        var run = await StartRunAsync(systemId, cancellationToken);
        if (run is null)
        {
            // Another sync of this system is under way; this request is already covered by it.
            return;
        }

        try
        {
            await ApplyAsync(run, systemId, installationId, requestedBy, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Nothing applied: the apply transaction rolled back, or never started because the
            // fetch failed (SR13). EF still tracks the half-made changes, so forget them before
            // recording the failure, or saving the run would write them after all.
            db.ChangeTracker.Clear();
            var failed = await db.SyncRuns.SingleAsync(r => r.Id == run.Id, CancellationToken.None);
            await FinishAsync(failed, SyncRun.Failed, e is GitHubException ? e.Message : $"{e.GetType().Name}: {e.Message}", CancellationToken.None);
            throw;
        }
    }

    private async Task ApplyAsync(SyncRun run, Guid systemId, long installationId, Guid? requestedBy, CancellationToken cancellationToken)
    {
        var org = await github.FetchAsync(installationId, cancellationToken);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Systems.FromSql($"SELECT * FROM systems WHERE id = {systemId} FOR UPDATE").ToListAsync(cancellationToken);
        var sync = new GrantSync(db);
        var state = await sync.LoadAsync(systemId, cancellationToken);
        var now = time.GetUtcNow();
        var counts = sync.Apply(state, systemId, GitHubGrants.From(org), run, now);
        await db.SaveChangesAsync(cancellationToken);
        counts[SystemImport.AccountsLinked] = await new AccountLinker(db).LinkByEmailAsync(systemId, cancellationToken);
        (counts[RemediationCheck.VerifiedCount], counts[RemediationCheck.ReopenedCount]) =
            await new RemediationCheck(db, audit).RunAsync(systemId, run, requestedBy, now, cancellationToken);

        run.Status = SyncRun.Succeeded;
        run.FinishedAt = now;
        run.Counts = JsonSerializer.Serialize(counts);
        await db.SaveChangesAsync(cancellationToken);
        await audit.WriteAsync(requestedBy, "system.synced", "system", systemId, counts, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Records a running run, which the partial unique index allows only once per system. Null if
    /// a live sync already holds it; a stale one is closed as failed first.
    /// </summary>
    private async Task<SyncRun?> StartRunAsync(Guid systemId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var running = await db.SyncRuns.SingleOrDefaultAsync(r => r.SystemId == systemId && r.Status == SyncRun.Running, cancellationToken);
        if (running is not null)
        {
            if (now - running.StartedAt < StaleRun)
            {
                return null;
            }
            running.Status = SyncRun.Failed;
            running.FinishedAt = now;
            running.Error = "The worker running this sync stopped before it finished.";
        }

        var run = new SyncRun { SystemId = systemId, Source = SyncRun.GithubFetch, StartedAt = now };
        db.SyncRuns.Add(run);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            // Another worker started one between our check and our insert.
            db.ChangeTracker.Clear();
            return null;
        }
        return run;
    }

    private async Task FinishAsync(SyncRun run, string status, string error, CancellationToken cancellationToken)
    {
        run.Status = status;
        run.FinishedAt = time.GetUtcNow();
        run.Error = error.Length > 2000 ? error[..2000] : error;
        await db.SaveChangesAsync(cancellationToken);
    }
}
