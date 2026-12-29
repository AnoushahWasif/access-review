using System.Diagnostics.CodeAnalysis;
using AccessReview.Core.Audit;

namespace AccessReview.Worker;

/// <summary>Looks every minute whether today's audit anchor is missing, so a restart or an outage only delays it.</summary>
internal sealed partial class AnchorLoop(IServiceScopeFactory scopes, TimeProvider time, ILogger<AnchorLoop> logger)
    : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    // A field for the [LoggerMessage] methods below to find.
    private readonly ILogger<AnchorLoop> _logger = logger;

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A full disk or a database outage must not end the loop; it's logged and the next turn tries again.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using (var scope = scopes.CreateAsyncScope())
                {
                    var run = await scope.ServiceProvider.GetRequiredService<AuditAnchorWriter>().RunAsync(stoppingToken);
                    if (run.Mismatch is { } last)
                    {
                        LogMismatch(last.Seq, last.At);
                    }
                    if (run.Written is { } written)
                    {
                        LogWritten(written.Seq);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Saved the audit log's latest hash, event {Seq}")]
    private partial void LogWritten(long seq);

    [LoggerMessage(Level = LogLevel.Critical,
        Message = "The audit log no longer matches the hash saved for event {Seq} at {At}. It was rewritten or cut short, or the database was restored from an older backup")]
    private partial void LogMismatch(long seq, DateTimeOffset at);

    [LoggerMessage(Level = LogLevel.Error, Message = "Saving the audit log's latest hash failed; trying again in a minute")]
    private partial void LogFailed(Exception exception);
}
