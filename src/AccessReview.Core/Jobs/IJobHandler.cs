namespace AccessReview.Core.Jobs;

/// <summary>
/// Runs one kind of job. It may run more than once for the same job (a crashed worker's job is
/// retried after its lease), so a second run must leave the same result as the first.
/// </summary>
public interface IJobHandler
{
    string Kind { get; }

    Task RunAsync(Job job, CancellationToken cancellationToken);
}
