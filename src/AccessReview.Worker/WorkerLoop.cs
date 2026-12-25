using System.Diagnostics.CodeAnalysis;
using AccessReview.Core.Jobs;

namespace AccessReview.Worker;

/// <summary>Claims jobs and runs them, one at a time, until the host stops (decisions 2 and 6).</summary>
internal sealed partial class WorkerLoop(IServiceScopeFactory scopes, TimeProvider time, ILogger<WorkerLoop> logger)
    : BackgroundService
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    /// <summary>How often a running job's lease is extended: well inside the lease, so one missed beat is fine.</summary>
    public TimeSpan RenewEvery { get; set; } = JobQueue.Lease / 5;

    // A field for the [LoggerMessage] methods below to find.
    private readonly ILogger<WorkerLoop> _logger = logger;

    /// <summary>Unique per process, so a restarted worker can't complete jobs its previous life claimed.</summary>
    public string WorkerId { get; } = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A database outage must not end the loop; it's logged and the next poll tries again.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var ranOne = false;
            try
            {
                ranOne = await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                LogLoopError(e);
            }

            if (!ranOne)
            {
                try
                {
                    await Task.Delay(PollInterval, time, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>Claims and runs one job. False if there was nothing to claim.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Any handler failure becomes the job's error and a retry, never a crashed worker.")]
    public async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        // By this worker's clock, the lease can't end before this plus a lease: the database set it later.
        var claimedAt = time.GetUtcNow();
        Job? job;
        await using (var claimScope = scopes.CreateAsyncScope())
        {
            job = await claimScope.ServiceProvider.GetRequiredService<JobQueue>().ClaimAsync(WorkerId, cancellationToken);
        }
        if (job is null)
        {
            return false;
        }

        string? error = null;
        // The handler stops when the host stops or when the heartbeat finds the lease gone.
        using var handlerStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var heartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var heartbeat = KeepLeaseAsync(job, claimedAt + JobQueue.Lease, handlerStop, heartbeatStop.Token);
        try
        {
            // A fresh scope per job: nothing tracked by one job's DbContext leaks into the next.
            await using var scope = scopes.CreateAsyncScope();
            var handlers = scope.ServiceProvider.GetServices<IJobHandler>().Where(h => h.Kind == job.Kind).ToList();
            if (handlers.Count != 1)
            {
                error = handlers.Count == 0
                    ? $"No handler for job kind '{job.Kind}'."
                    : $"More than one handler for job kind '{job.Kind}'.";
            }
            else
            {
                await handlers[0].RunAsync(job, handlerStop.Token);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down: not the job's fault, so no attempt is spent. Its lease brings it back.
            throw;
        }
        catch (OperationCanceledException) when (handlerStop.IsCancellationRequested)
        {
            // The lease is gone, so this worker records nothing: whichever worker holds or next claims the job does.
            return true;
        }
        catch (Exception e)
        {
            LogJobFailed(e, job.Id, job.Kind, job.Attempts);
            // Admins see this on the job page; the stack trace stays in the log.
            error = $"{e.GetType().Name}: {e.Message}";
        }
        finally
        {
            await heartbeatStop.CancelAsync();
            await heartbeat;
        }

        await using var finishScope = scopes.CreateAsyncScope();
        var queue = finishScope.ServiceProvider.GetRequiredService<JobQueue>();
        // Not the stopping token: the work is done, and recording that shouldn't be cut short.
        var stillHeld = error is null
            ? await queue.CompleteAsync(job, WorkerId, CancellationToken.None)
            : await queue.FailAsync(job, WorkerId, error, CancellationToken.None);
        if (!stillHeld)
        {
            LogLeaseLost(job.Id, job.Kind);
        }
        return true;
    }

    /// <summary>
    /// Extends the job's lease every <see cref="RenewEvery"/> while its handler runs (#55), so a long job isn't
    /// claimed and started again by another worker. Stops the handler once the lease is gone: when another
    /// worker has taken the job, or when renewing has failed until the last lease ran out.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A database blip mustn't stop the job; it's logged and the next beat tries again.")]
    private async Task KeepLeaseAsync(Job job, DateTimeOffset heldUntil, CancellationTokenSource handlerStop, CancellationToken stop)
    {
        // heldUntil is by this worker's clock, measured from before each call, so it errs on the early side.
        while (true)
        {
            try
            {
                await Task.Delay(RenewEvery, time, stop);
                var asked = time.GetUtcNow();
                await using var scope = scopes.CreateAsyncScope();
                if (await scope.ServiceProvider.GetRequiredService<JobQueue>().RenewAsync(job, WorkerId, stop))
                {
                    heldUntil = asked + JobQueue.Lease;
                    continue;
                }
                LogLeaseTaken(job.Id, job.Kind);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                LogRenewFailed(e, job.Id, job.Kind);
                if (time.GetUtcNow() < heldUntil)
                {
                    continue;
                }
            }
            await handlerStop.CancelAsync();
            return;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The worker loop failed; trying again at the next poll")]
    private partial void LogLoopError(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId} ({Kind}) failed on attempt {Attempt}")]
    private partial void LogJobFailed(Exception exception, Guid jobId, string kind, int attempt);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Job {JobId} ({Kind}) finished after its lease was taken by another worker; its result wasn't recorded")]
    private partial void LogLeaseLost(Guid jobId, string kind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId} ({Kind}) was taken by another worker; stopping it here")]
    private partial void LogLeaseTaken(Guid jobId, string kind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Couldn't renew the lease of job {JobId} ({Kind}); trying again")]
    private partial void LogRenewFailed(Exception exception, Guid jobId, string kind);
}
