using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.RegularExpressions;
using AccessReview.Core.Database;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Core.Jobs;

/// <summary>
/// The jobs table as a queue (decision 6): about 150 lines instead of SQS plus an outbox, or
/// Hangfire's schema and dashboard. Every handler must be safe to run twice, because a job whose
/// worker dies is run again after its lease.
/// </summary>
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix",
    Justification = "It is the job queue of decision 6, not a collection type; any other name hides what it is.")]
public sealed partial class JobQueue(AppDbContext db, TimeProvider time)
{
    public const int MaxAttempts = 5;
    public const int MaxErrorLength = 2000;
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan FirstRetryDelay = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Adds a job to the context without saving: it's written by the caller's SaveChanges, in the
    /// caller's transaction, so the change and its job commit together or not at all.
    /// </summary>
    public Job Enqueue(string kind, object payload, DateTimeOffset? runAfter = null)
    {
        if (!KindPattern().IsMatch(kind ?? ""))
        {
            throw new ArgumentException("Job kinds look like 'campaign.snapshot'.", nameof(kind));
        }
        var json = JsonSerializer.Serialize(payload, PayloadJson);
        using (var document = JsonDocument.Parse(json))
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("A job payload is a JSON object.", nameof(payload));
            }
        }
        var job = new Job { Kind = kind!, Payload = json, RunAfter = runAfter ?? time.GetUtcNow() };
        db.Jobs.Add(job);
        return job;
    }

    /// <summary>The next runnable job, now leased to <paramref name="workerId"/>; null if there's none.</summary>
    public async Task<Job?> ClaimAsync(string workerId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        // Leases are set and judged by the database's clock, which every worker shares, so two workers whose
        // clocks disagree can't misjudge each other's leases (#55). The worker's clock only decides when a
        // queued job is due, where a few seconds either way does no harm.
        var now = time.GetUtcNow();

        // A worker that died on the last attempt never reports back. Fail its job here rather
        // than run it a sixth time.
        await db.Database.ExecuteSqlAsync($"""
            UPDATE jobs
            SET status = 'failed', locked_until = NULL, locked_by = NULL, finished_at = {now},
                last_error = 'The worker stopped responding during the last attempt.'
            WHERE status = 'running' AND locked_until < now() AND attempts >= {MaxAttempts}
            """, cancellationToken);

        // SKIP LOCKED: two workers never wait on or take the same row. A running job whose lease
        // ran out counts as runnable, which is how a crashed worker's job comes back.
        var claimed = await db.Jobs.FromSql($"""
            UPDATE jobs
            SET status = 'running', attempts = attempts + 1, locked_until = now() + {Lease}, locked_by = {workerId}
            WHERE id = (
                SELECT id FROM jobs
                WHERE ((status = 'queued' AND run_after <= {now}) OR (status = 'running' AND locked_until < now()))
                  AND attempts < {MaxAttempts}
                ORDER BY run_after, id
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING *
            """).AsNoTracking().ToListAsync(cancellationToken);
        return claimed.SingleOrDefault();
    }

    /// <summary>False if this worker no longer holds the job: its lease ran out and another worker took it.</summary>
    public async Task<bool> CompleteAsync(Job job, string workerId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var now = time.GetUtcNow();
        return await Held(job, workerId).ExecuteUpdateAsync(set => set
            .SetProperty(j => j.Status, JobStatus.Succeeded)
            .SetProperty(j => j.LockedUntil, (DateTimeOffset?)null)
            .SetProperty(j => j.LockedBy, (string?)null)
            .SetProperty(j => j.FinishedAt, now), cancellationToken) == 1;
    }

    /// <summary>
    /// Extends the lease of a job this worker still holds to a full lease from now, by the database's clock,
    /// while its handler runs (#55). False if another worker has taken the job or it has finished.
    /// </summary>
    public async Task<bool> RenewAsync(Job job, string workerId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        return await db.Database.ExecuteSqlAsync($"""
            UPDATE jobs SET locked_until = now() + {Lease}
            WHERE id = {job.Id} AND status = 'running' AND locked_by = {workerId}
            """, cancellationToken) == 1;
    }

    /// <summary>Queues a retry after a backoff, or marks the job failed after the last attempt.</summary>
    public async Task<bool> FailAsync(Job job, string workerId, string error, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(error);
        var now = time.GetUtcNow();
        var message = error.Length > MaxErrorLength ? error[..MaxErrorLength] : error;
        var final = job.Attempts >= MaxAttempts;
        return await Held(job, workerId).ExecuteUpdateAsync(set => set
            .SetProperty(j => j.Status, final ? JobStatus.Failed : JobStatus.Queued)
            .SetProperty(j => j.RunAfter, final ? job.RunAfter : now + RetryDelay(job.Attempts))
            .SetProperty(j => j.LockedUntil, (DateTimeOffset?)null)
            .SetProperty(j => j.LockedBy, (string?)null)
            .SetProperty(j => j.LastError, message)
            .SetProperty(j => j.FinishedAt, final ? now : (DateTimeOffset?)null), cancellationToken) == 1;
    }

    /// <summary>30 s, 1 min, 2 min, 4 min after attempts 1 to 4.</summary>
    public static TimeSpan RetryDelay(int attempts) => FirstRetryDelay * Math.Pow(2, Math.Max(0, attempts - 1));

    private IQueryable<Job> Held(Job job, string workerId) =>
        db.Jobs.Where(j => j.Id == job.Id && j.Status == JobStatus.Running && j.LockedBy == workerId);

    [GeneratedRegex(@"^[a-z][a-z_.]{0,49}\z")]
    private static partial Regex KindPattern();
}
