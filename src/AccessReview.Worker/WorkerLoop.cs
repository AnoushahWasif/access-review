using System.Diagnostics.CodeAnalysis;
using AccessReview.Core.Jobs;

namespace AccessReview.Worker;

/// <summary>Claims jobs and runs them, one at a time, until the host stops (decisions 2 and 6).</summary>
internal sealed partial class WorkerLoop(IServiceScopeFactory scopes, TimeProvider time, ILogger<WorkerLoop> logger)
    : BackgroundService
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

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
                await handlers[0].RunAsync(job, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down: not the job's fault, so no attempt is spent. Its lease brings it back.
            throw;
        }
        catch (Exception e)
        {
            LogJobFailed(e, job.Id, job.Kind, job.Attempts);
            // Admins see this on the job page; the stack trace stays in the log.
            error = $"{e.GetType().Name}: {e.Message}";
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

    [LoggerMessage(Level = LogLevel.Error, Message = "The worker loop failed; trying again at the next poll")]
    private partial void LogLoopError(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId} ({Kind}) failed on attempt {Attempt}")]
    private partial void LogJobFailed(Exception exception, Guid jobId, string kind, int attempt);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Job {JobId} ({Kind}) finished after its lease was taken by another worker; its result wasn't recorded")]
    private partial void LogLeaseLost(Guid jobId, string kind);
}
