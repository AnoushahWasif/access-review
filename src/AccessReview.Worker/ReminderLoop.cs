using System.Diagnostics.CodeAnalysis;
using AccessReview.Core.Reminders;

namespace AccessReview.Worker;

/// <summary>Looks for missing reminders every minute. The worker loop sends them, like any other job.</summary>
internal sealed partial class ReminderLoop(IServiceScopeFactory scopes, TimeProvider time, ILogger<ReminderLoop> logger)
    : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    // A field for the [LoggerMessage] methods below to find.
    private readonly ILogger<ReminderLoop> _logger = logger;

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A database outage must not end the loop; it's logged and the next turn tries again.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using (var scope = scopes.CreateAsyncScope())
                {
                    var queued = await scope.ServiceProvider.GetRequiredService<ReminderPlanner>().RunAsync(stoppingToken);
                    if (queued > 0)
                    {
                        LogQueued(queued);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                LogFailed(e);
            }

            try
            {
                await Task.Delay(Interval, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Queued {Count} reminder emails")]
    private partial void LogQueued(int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Planning reminders failed; trying again in a minute")]
    private partial void LogFailed(Exception exception);
}
