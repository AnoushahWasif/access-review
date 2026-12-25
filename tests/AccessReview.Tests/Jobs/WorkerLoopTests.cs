using AccessReview.Core.Database;
using AccessReview.Core.Jobs;
using AccessReview.Tests.Database;
using AccessReview.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AccessReview.Tests.Jobs;

public sealed class WorkerLoopTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Handler(string kind, Func<Job, CancellationToken, Task>? run = null) : IJobHandler
    {
        public string Kind => kind;

        public List<Guid> Ran { get; } = [];

        public async Task RunAsync(Job job, CancellationToken cancellationToken)
        {
            lock (Ran)
            {
                Ran.Add(job.Id);
            }
            if (run is not null)
            {
                await run(job, cancellationToken);
            }
        }
    }

    private async Task<ServiceProvider> StartAsync(params IJobHandler[] handlers)
    {
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();
        var services = new ServiceCollection().AddLogging().AddAccessReviewWorker(db.AppConnectionString);
        foreach (var handler in handlers)
        {
            services.AddSingleton(handler);
        }
        return services.BuildServiceProvider();
    }

    private static async Task<Guid> EnqueueAsync(ServiceProvider services, string kind)
    {
        await using var scope = services.CreateAsyncScope();
        var job = scope.ServiceProvider.GetRequiredService<JobQueue>().Enqueue(kind, new { n = 1 });
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().SaveChangesAsync(Ct);
        return job.Id;
    }

    private static async Task<Job> ReloadAsync(ServiceProvider services, Guid id)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Jobs.AsNoTracking().SingleAsync(j => j.Id == id, Ct);
    }

    [Fact]
    public async Task WithNothingQueuedOneStepDoesNothing()
    {
        await using var services = await StartAsync();

        Assert.False(await services.GetRequiredService<WorkerLoop>().RunOnceAsync(Ct));
    }

    [Fact]
    public async Task AJobRunsInItsHandlerAndIsMarkedSucceeded()
    {
        var handler = new Handler("test.ok");
        await using var services = await StartAsync(handler, new Handler("test.other"));
        var id = await EnqueueAsync(services, "test.ok");

        Assert.True(await services.GetRequiredService<WorkerLoop>().RunOnceAsync(Ct));

        Assert.Equal(id, Assert.Single(handler.Ran));
        Assert.Equal(JobStatus.Succeeded, (await ReloadAsync(services, id)).Status);
    }

    [Fact]
    public async Task AThrowingHandlerQueuesARetryWithTheError()
    {
        await using var services = await StartAsync(
            new Handler("test.boom", (_, _) => throw new InvalidOperationException("the sync API said no")));
        var id = await EnqueueAsync(services, "test.boom");

        await services.GetRequiredService<WorkerLoop>().RunOnceAsync(Ct);

        var job = await ReloadAsync(services, id);
        Assert.Equal((JobStatus.Queued, 1), (job.Status, job.Attempts));
        Assert.Equal("InvalidOperationException: the sync API said no", job.LastError);
    }

    [Fact]
    public async Task AnUnknownKindFailsTheAttemptWithAClearError()
    {
        await using var services = await StartAsync(new Handler("test.ok"));
        var id = await EnqueueAsync(services, "test.missing");

        await services.GetRequiredService<WorkerLoop>().RunOnceAsync(Ct);

        Assert.Equal("No handler for job kind 'test.missing'.", (await ReloadAsync(services, id)).LastError);
    }

    [Fact]
    public async Task ShuttingDownMidJobSpendsNoAttemptAndLeavesTheLease()
    {
        using var stopping = new CancellationTokenSource();
        await using var services = await StartAsync(new Handler("test.slow", async (_, token) =>
        {
            await stopping.CancelAsync();
            await Task.Delay(Timeout.Infinite, token);
        }));
        var id = await EnqueueAsync(services, "test.slow");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => services.GetRequiredService<WorkerLoop>().RunOnceAsync(stopping.Token));

        var job = await ReloadAsync(services, id);
        Assert.Equal((JobStatus.Running, 1, (string?)null), (job.Status, job.Attempts, job.LastError));
    }

    private static async Task SetAsync(ServiceProvider services, Guid id, string sql)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.ExecuteSqlRawAsync(sql, [id], Ct);
    }

    // #55: the heartbeat moves the lease on while the handler runs.
    [Fact]
    public async Task ARunningJobsLeaseIsRenewed()
    {
        DateTimeOffset? claimed = null, later = null;
        ServiceProvider? provider = null;
        await using var services = await StartAsync(new Handler("test.long", async (job, token) =>
        {
            claimed = job.LockedUntil;
            await Task.Delay(TimeSpan.FromMilliseconds(600), token);
            later = (await ReloadAsync(provider!, job.Id)).LockedUntil;
        }));
        provider = services;
        var loop = services.GetRequiredService<WorkerLoop>();
        loop.RenewEvery = TimeSpan.FromMilliseconds(100);
        var id = await EnqueueAsync(services, "test.long");

        Assert.True(await loop.RunOnceAsync(Ct));

        Assert.True(later > claimed, $"lease {claimed:O} wasn't renewed (still {later:O})");
        Assert.Equal(JobStatus.Succeeded, (await ReloadAsync(services, id)).Status);
    }

    [Fact]
    public async Task AJobTakenByAnotherWorkerIsStoppedAndRecordsNothing()
    {
        var stopped = false;
        ServiceProvider? provider = null;
        await using var services = await StartAsync(new Handler("test.taken", async (job, token) =>
        {
            // What a second worker's claim does to the row once this worker's lease has run out.
            await SetAsync(provider!, job.Id, "UPDATE jobs SET locked_by = 'other-worker', attempts = attempts + 1 WHERE id = {0}");
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), token);
            }
            catch (OperationCanceledException)
            {
                stopped = true;
                throw;
            }
        }));
        provider = services;
        var loop = services.GetRequiredService<WorkerLoop>();
        loop.RenewEvery = TimeSpan.FromMilliseconds(100);
        var id = await EnqueueAsync(services, "test.taken");

        Assert.True(await loop.RunOnceAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));

        Assert.True(stopped);
        var job = await ReloadAsync(services, id);
        Assert.Equal((JobStatus.Running, "other-worker", 2, (string?)null), (job.Status, job.LockedBy, job.Attempts, job.LastError));
    }

    [Fact]
    public async Task TheHostedLoopRunsQueuedJobsAndStopsWhenAsked()
    {
        var handler = new Handler("test.ok");
        await using var services = await StartAsync(handler);
        await EnqueueAsync(services, "test.ok");
        await EnqueueAsync(services, "test.ok");
        var loop = services.GetRequiredService<WorkerLoop>();

        await loop.StartAsync(Ct);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (handler.Ran.Count < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, Ct);
        }
        var stop = loop.StopAsync(Ct);

        Assert.Equal(2, handler.Ran.Count);
        Assert.Same(stop, await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(5), Ct)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void TheWorkerRefusesToStartWithoutAConnectionString(string? connectionString)
    {
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddAccessReviewWorker(connectionString));

        Assert.Contains("ConnectionStrings:App", error.Message, StringComparison.Ordinal);
    }
}
