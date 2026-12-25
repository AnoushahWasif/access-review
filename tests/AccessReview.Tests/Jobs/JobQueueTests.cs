using AccessReview.Core.Jobs;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using Microsoft.EntityFrameworkCore;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.Jobs;

public sealed class JobQueueTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestClock _clock = new();

    private async Task<TestDatabase> NewDatabaseAsync() => await (await postgres.CreateDatabaseAsync()).MigrateAsync();

    private async Task<Guid> EnqueueAsync(TestDatabase db, DateTimeOffset? runAfter = null)
    {
        await using var context = Context(db);
        var job = new JobQueue(context, _clock).Enqueue("test.job", new { n = 1 }, runAfter);
        await context.SaveChangesAsync(Ct);
        return job.Id;
    }

    private async Task<Job?> ClaimAsync(TestDatabase db, string worker)
    {
        await using var context = Context(db);
        return await new JobQueue(context, _clock).ClaimAsync(worker, Ct);
    }

    private async Task<bool> CompleteAsync(TestDatabase db, Job job, string worker)
    {
        await using var context = Context(db);
        return await new JobQueue(context, _clock).CompleteAsync(job, worker, Ct);
    }

    private async Task<bool> FailAsync(TestDatabase db, Job job, string worker, string error = "boom")
    {
        await using var context = Context(db);
        return await new JobQueue(context, _clock).FailAsync(job, worker, error, Ct);
    }

    private static async Task<Job> ReloadAsync(TestDatabase db, Guid id)
    {
        await using var context = Context(db);
        return await context.Jobs.AsNoTracking().SingleAsync(j => j.Id == id, Ct);
    }

    [Fact]
    public async Task AJobEnqueuedInARolledBackTransactionNeverExists()
    {
        var db = await NewDatabaseAsync();
        await using (var context = Context(db))
        {
            await using var transaction = await context.Database.BeginTransactionAsync(Ct);
            new JobQueue(context, _clock).Enqueue("test.job", new { n = 1 });
            await context.SaveChangesAsync(Ct);
            await transaction.RollbackAsync(Ct);
        }

        Assert.Null(await ClaimAsync(db, "w1"));
    }

    [Fact]
    public async Task AClaimLeasesTheJobAndNobodyElseGetsIt()
    {
        var db = await NewDatabaseAsync();
        var id = await EnqueueAsync(db);

        var job = await ClaimAsync(db, "w1");

        Assert.Equal(id, job?.Id);
        Assert.Equal((JobStatus.Running, 1, "w1"), (job!.Status, job.Attempts, job.LockedBy));
        AssertFullLease(await LeaseLeftAsync(db, id));
        Assert.Null(await ClaimAsync(db, "w2"));
        Assert.True(await CompleteAsync(db, job, "w1"));
        var done = await ReloadAsync(db, id);
        Assert.Equal((JobStatus.Succeeded, (DateTimeOffset?)null), (done.Status, done.LockedUntil));
        Assert.NotNull(done.FinishedAt);
    }

    [Fact]
    public async Task AJobWaitsForItsRunAfter()
    {
        var db = await NewDatabaseAsync();
        await EnqueueAsync(db, _clock.GetUtcNow().AddMinutes(10));

        Assert.Null(await ClaimAsync(db, "w1"));
        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.NotNull(await ClaimAsync(db, "w1"));
    }

    [Fact]
    public async Task FourWorkersClaimingAtOnceRunEveryJobExactlyOnce()
    {
        var db = await NewDatabaseAsync();
        for (var i = 0; i < 30; i++)
        {
            await EnqueueAsync(db);
        }

        var perWorker = await Task.WhenAll(Enumerable.Range(1, 4).Select(async w =>
        {
            var ran = new List<Guid>();
            while (await ClaimAsync(db, $"w{w}") is { } job)
            {
                ran.Add(job.Id);
                Assert.True(await CompleteAsync(db, job, $"w{w}"));
            }
            return ran;
        }));

        var all = perWorker.SelectMany(r => r).ToList();
        Assert.Equal(30, all.Count);
        Assert.Equal(30, all.Distinct().Count());
    }

    private async Task<bool> RenewAsync(TestDatabase db, Job job, string worker)
    {
        await using var context = Context(db);
        return await new JobQueue(context, _clock).RenewAsync(job, worker, Ct);
    }

    // Leases run on the database's clock (#55), so tests move them there, not on the test clock.
    private static async Task SetLeaseAsync(TestDatabase db, Guid id, TimeSpan fromNow)
    {
        await using var context = Context(db);
        await context.Database.ExecuteSqlAsync($"UPDATE jobs SET locked_until = now() + {fromNow} WHERE id = {id}", Ct);
    }

    private static Task ExpireLeaseAsync(TestDatabase db, Guid id) => SetLeaseAsync(db, id, TimeSpan.FromSeconds(-1));

    private static async Task<TimeSpan> LeaseLeftAsync(TestDatabase db, Guid id)
    {
        await using var context = Context(db);
        return await context.Database.SqlQuery<TimeSpan>($"SELECT locked_until - now() AS \"Value\" FROM jobs WHERE id = {id}")
            .SingleAsync(Ct);
    }

    private static void AssertFullLease(TimeSpan left) =>
        Assert.InRange(left, JobQueue.Lease - TimeSpan.FromSeconds(30), JobQueue.Lease);

    // #55: a job that runs longer than the lease keeps it, as long as its worker keeps renewing.
    [Fact]
    public async Task RenewingGivesAFullLeaseByTheDatabasesClock()
    {
        var db = await NewDatabaseAsync();
        var id = await EnqueueAsync(db);
        var job = (await ClaimAsync(db, "w1"))!;
        await SetLeaseAsync(db, id, TimeSpan.FromSeconds(5));
        // A worker clock that's an hour off changes nothing.
        _clock.Advance(TimeSpan.FromHours(1));

        Assert.True(await RenewAsync(db, job, "w1"));

        AssertFullLease(await LeaseLeftAsync(db, id));
        Assert.Null(await ClaimAsync(db, "w2"));
        Assert.True(await CompleteAsync(db, job, "w1"));
    }

    [Fact]
    public async Task AWorkerCantRenewAJobAnotherWorkerHasTaken()
    {
        var db = await NewDatabaseAsync();
        var id = await EnqueueAsync(db);
        var first = (await ClaimAsync(db, "w1"))!;
        await ExpireLeaseAsync(db, id);
        var second = (await ClaimAsync(db, "w2"))!;

        Assert.False(await RenewAsync(db, first, "w1"));

        var stored = await ReloadAsync(db, id);
        Assert.Equal(("w2", second.LockedUntil), (stored.LockedBy, stored.LockedUntil));
    }

    [Fact]
    public async Task AFinishedJobCantBeRenewed()
    {
        var db = await NewDatabaseAsync();
        await EnqueueAsync(db);
        var job = (await ClaimAsync(db, "w1"))!;
        Assert.True(await CompleteAsync(db, job, "w1"));

        Assert.False(await RenewAsync(db, job, "w1"));
        Assert.Null((await ReloadAsync(db, job.Id)).LockedUntil);
    }

    // #55: before, a worker whose clock ran ahead saw another worker's lease as over and started the job again.
    [Fact]
    public async Task AWorkerWhoseClockRunsAheadStillSeesTheLease()
    {
        var db = await NewDatabaseAsync();
        await EnqueueAsync(db);
        Assert.NotNull(await ClaimAsync(db, "w1"));

        _clock.Advance(JobQueue.Lease + TimeSpan.FromMinutes(1));

        Assert.Null(await ClaimAsync(db, "w2"));
    }

    [Fact]
    public async Task ACrashedWorkersJobComesBackAfterTheLeaseAndTheOldWorkerCannotFinishIt()
    {
        var db = await NewDatabaseAsync();
        var id = await EnqueueAsync(db);
        var first = (await ClaimAsync(db, "crashed"))!;

        await SetLeaseAsync(db, id, TimeSpan.FromSeconds(1));
        Assert.Null(await ClaimAsync(db, "w2"));
        await ExpireLeaseAsync(db, id);
        var second = await ClaimAsync(db, "w2");

        Assert.NotNull(second);
        Assert.Equal((first.Id, 2), (second.Id, second.Attempts));
        Assert.False(await CompleteAsync(db, first, "crashed"));
        Assert.True(await CompleteAsync(db, second!, "w2"));
    }

    [Fact]
    public async Task FailuresBackOffThenTheJobFailsAfterFiveAttempts()
    {
        var db = await NewDatabaseAsync();
        var id = await EnqueueAsync(db);
        TimeSpan[] delays = [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4)];

        foreach (var delay in delays)
        {
            var job = (await ClaimAsync(db, "w1"))!;
            Assert.True(await FailAsync(db, job, "w1"));
            Assert.Equal(_clock.GetUtcNow() + delay, (await ReloadAsync(db, id)).RunAfter, TimeSpan.FromMilliseconds(1));
            _clock.Advance(delay - TimeSpan.FromSeconds(1));
            Assert.Null(await ClaimAsync(db, "w1"));
            _clock.Advance(TimeSpan.FromSeconds(1));
        }
        var last = (await ClaimAsync(db, "w1"))!;
        Assert.Equal(5, last.Attempts);
        Assert.True(await FailAsync(db, last, "w1", new string('x', 5000)));

        var failed = await ReloadAsync(db, id);
        Assert.Equal(JobStatus.Failed, failed.Status);
        Assert.NotNull(failed.FinishedAt);
        Assert.Equal(JobQueue.MaxErrorLength, failed.LastError!.Length);
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.Null(await ClaimAsync(db, "w1"));
    }

    [Fact]
    public async Task ALeaseRunningOutOnTheLastAttemptFailsTheJobInsteadOfASixthRun()
    {
        var db = await NewDatabaseAsync();
        var id = await EnqueueAsync(db);
        for (var i = 0; i < 4; i++)
        {
            Assert.True(await FailAsync(db, (await ClaimAsync(db, "w1"))!, "w1"));
            _clock.Advance(TimeSpan.FromMinutes(5));
        }
        Assert.Equal(5, (await ClaimAsync(db, "dies"))!.Attempts);

        await ExpireLeaseAsync(db, id);
        Assert.Null(await ClaimAsync(db, "w2"));

        var job = await ReloadAsync(db, id);
        Assert.Equal((JobStatus.Failed, 5), (job.Status, job.Attempts));
        Assert.Contains("stopped responding", job.LastError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Campaign.snapshot")]
    [InlineData("campaign snapshot")]
    [InlineData("campaign.snapshot\n")]
    public async Task BadKindsAreRefused(string kind)
    {
        var db = await NewDatabaseAsync();
        await using var context = Context(db);

        Assert.Throws<ArgumentException>(() => new JobQueue(context, _clock).Enqueue(kind, new { }));
    }

    [Fact]
    public async Task APayloadMustBeAnObject()
    {
        var db = await NewDatabaseAsync();
        await using var context = Context(db);

        Assert.Throws<ArgumentException>(() => new JobQueue(context, _clock).Enqueue("test.job", new List<int> { 1, 2 }));
    }
}
