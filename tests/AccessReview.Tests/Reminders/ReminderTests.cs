using System.Net.Mail;
using AccessReview.Core;
using AccessReview.Core.Mail;
using AccessReview.Core.Reminders;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using AccessReview.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.Reminders;

/// <summary>Over <see cref="Seed"/>: one reviewer, lead@, with one open item, in a campaign due 31 January 2027.</summary>
public sealed class ReminderTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset MidJanuary = new(2027, 1, 10, 9, 0, 0, TimeSpan.Zero);

    private sealed class Outbox : IMailSender
    {
        public List<OutgoingMail> Sent { get; } = [];

        public bool Down { get; set; }

        public Task SendAsync(OutgoingMail mail, CancellationToken cancellationToken)
        {
            if (Down)
            {
                throw new SmtpException("connection refused");
            }
            Sent.Add(mail);
            return Task.CompletedTask;
        }
    }

    private sealed class World(TestDatabase db, Seed seed, TestClock clock, Outbox mail, ServiceProvider services) : IAsyncDisposable
    {
        public TestDatabase Db => db;
        public Seed Seed => seed;
        public TestClock Clock => clock;
        public Outbox Mail => mail;

        public async Task<int> PlanAsync()
        {
            await using var scope = services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ReminderPlanner>().RunAsync(Ct);
        }

        /// <summary>Plans, then runs every job that's due, as the worker's two loops would.</summary>
        public async Task TurnAsync()
        {
            await PlanAsync();
            while (await services.GetRequiredService<WorkerLoop>().RunOnceAsync(Ct))
            {
            }
        }

        public async Task SqlAsync(string sql, params object?[] values)
        {
            await using var app = await db.OpenAsAppAsync();
            await Sql.ExecAsync(app, sql, values);
        }

        public async Task<List<Reminder>> RemindersAsync()
        {
            await using var context = Context(db);
            return await context.Reminders.AsNoTracking().OrderBy(r => r.CreatedAt).ToListAsync(Ct);
        }

        public ValueTask DisposeAsync() => services.DisposeAsync();
    }

    private async Task<World> WorldAsync(DateTimeOffset? now = null)
    {
        var (db, seed) = await Seed.CreateAsync(postgres);
        var clock = new TestClock(now ?? MidJanuary);
        var mail = new Outbox();
        var services = new ServiceCollection().AddLogging()
            .AddSingleton<TimeProvider>(clock)
            .AddAccessReviewWorker(db.AppConnectionString)
            .AddReminders(new MailSettings { Host = "unused.invalid", From = "reviews@example.test" },
                new Uri("https://reviews.example.test/"), isDevelopment: false)
            .AddSingleton<IMailSender>(mail)
            .BuildServiceProvider();
        return new World(db, seed, clock, mail, services);
    }

    [Fact]
    public async Task AReviewerWithOpenItemsIsToldOnceThatTheReviewStarted()
    {
        await using var w = await WorldAsync();

        await w.TurnAsync();
        await w.TurnAsync();
        w.Clock.Advance(TimeSpan.FromDays(2));
        await w.TurnAsync();

        var sent = Assert.Single(w.Mail.Sent);
        Assert.Equal(("lead@example.test", "You have access to review"), (sent.To, sent.Subject));
        Assert.Contains("decide by 31 January 2027", sent.Body, StringComparison.Ordinal);
        Assert.Contains("\r\nhttps://reviews.example.test/reviews\r\n", sent.Body, StringComparison.Ordinal);
        var reminder = Assert.Single(await w.RemindersAsync());
        Assert.Equal((sent.Id, w.Seed.Reviewer, Reminder.Started), (reminder.Id, reminder.UserId, reminder.Kind));
        Assert.Equal(MidJanuary, reminder.SentAt);
    }

    [Fact]
    public async Task NoEmailSaysWhatIsBeingReviewed()
    {
        await using var w = await WorldAsync();
        foreach (var days in new[] { 0, 18, 4 })
        {
            w.Clock.Advance(TimeSpan.FromDays(days));
            await w.TurnAsync();
        }

        Assert.Equal(3, w.Mail.Sent.Count);
        foreach (var text in w.Mail.Sent.Select(m => m.Subject + m.Body))
        {
            foreach (var detail in new[] { "GitHub", "dev-one", "Dev One", "dev@example.test", "Organisation owner", "org:admin", "Q1 review" })
            {
                Assert.DoesNotContain(detail, text, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public async Task DueSoonAndOverdueEachGoOutOnceAsTheDatePasses()
    {
        await using var w = await WorldAsync();
        for (var day = 0; day < 30; day++)
        {
            await w.TurnAsync();
            w.Clock.Advance(TimeSpan.FromDays(1));
        }

        Assert.Equal(
            "You have access to review|Your access review is due soon|Your access review is overdue",
            string.Join('|', w.Mail.Sent.Select(m => m.Subject)));
        Assert.Equal(
            "2027-01-10 2027-01-28 2027-02-01",
            string.Join(' ', (await w.RemindersAsync()).Select(r => r.SentAt!.Value.ToString("yyyy-MM-dd", null))));
    }

    [Theory]
    [InlineData("UTC", "2027-01-28T07:59:00Z", Reminder.Started)]
    [InlineData("UTC", "2027-01-28T08:00:00Z", Reminder.DueSoon)]
    [InlineData("UTC", "2027-02-01T07:59:00Z", Reminder.DueSoon)]
    [InlineData("UTC", "2027-02-01T08:00:00Z", Reminder.Overdue)]
    [InlineData("Asia/Karachi", "2027-02-01T02:59:00Z", Reminder.DueSoon)]
    [InlineData("Asia/Karachi", "2027-02-01T03:00:00Z", Reminder.Overdue)]
    public void TheKindChangesAtEightInTheMorningWhereTheOrganisationIs(string zone, string now, string kind)
    {
        var clock = new TestClock(DateTimeOffset.Parse(now, null));
        var calendar = new OrgCalendar(OrgCalendar.FindZone(zone)!, clock);

        Assert.Equal(kind, Reminder.KindNow(calendar, new DateOnly(2027, 1, 31)));
    }

    [Fact]
    public async Task MailSetUpLateSendsOnlyTheOneThatFitsNow()
    {
        await using var w = await WorldAsync(new DateTimeOffset(2027, 2, 5, 9, 0, 0, TimeSpan.Zero));

        await w.TurnAsync();

        Assert.Equal("Your access review is overdue", Assert.Single(w.Mail.Sent).Subject);
    }

    [Fact]
    public async Task ReviewersWithNothingLeftDisabledUsersAndOtherCampaignsGetNothing()
    {
        await using var w = await WorldAsync();
        await w.SqlAsync("UPDATE users SET disabled_at = now() WHERE id = $1", w.Seed.Reviewer);
        await w.TurnAsync();
        await w.SqlAsync("UPDATE users SET disabled_at = NULL WHERE id = $1", w.Seed.Reviewer);
        await w.SqlAsync("UPDATE campaign_items SET decision = 'revoke', decided_by = $2, decided_at = now() WHERE id = $1",
            w.Seed.Item, w.Seed.Reviewer);
        await w.TurnAsync();

        Assert.Empty(w.Mail.Sent);
        Assert.Empty(await w.RemindersAsync());
    }

    [Fact]
    public async Task AClosedCampaignSendsNothingEvenIfOneWasQueued()
    {
        await using var w = await WorldAsync();
        Assert.Equal(1, await w.PlanAsync());
        await using (var app = await w.Db.OpenAsAppAsync())
        {
            await w.Seed.CloseAsync(app);
        }

        await w.TurnAsync();

        Assert.Empty(w.Mail.Sent);
        Assert.Empty(await w.RemindersAsync());
    }

    [Fact]
    public async Task AReviewerWhoGetsAnItemLaterIsToldToo()
    {
        await using var w = await WorldAsync();
        await w.TurnAsync();
        await w.SqlAsync("UPDATE campaign_items SET reviewer_user_id = $2 WHERE id = $1", w.Seed.Item, w.Seed.Admin);

        await w.TurnAsync();

        Assert.Equal("lead@example.test admin@example.test", string.Join(' ', w.Mail.Sent.Select(m => m.To)));
    }

    [Fact]
    public async Task AReminderDroppedAsNotNeededIsPlannedAgainWhenItIs()
    {
        await using var w = await WorldAsync();
        await w.PlanAsync();
        await w.SqlAsync("UPDATE users SET disabled_at = now() WHERE id = $1", w.Seed.Reviewer);
        await w.TurnAsync();
        Assert.Empty(w.Mail.Sent);

        await w.SqlAsync("UPDATE users SET disabled_at = NULL WHERE id = $1", w.Seed.Reviewer);
        await w.TurnAsync();

        Assert.Single(w.Mail.Sent);
    }

    [Fact]
    public async Task AMailServerOutageDelaysTheReminderInsteadOfLosingIt()
    {
        await using var w = await WorldAsync();
        w.Mail.Down = true;
        // Past every retry of the job, and short of the hour before a new one.
        for (var minutes = 0; minutes < 30; minutes += 5)
        {
            await w.TurnAsync();
            w.Clock.Advance(TimeSpan.FromMinutes(5));
        }
        await using (var context = Context(w.Db))
        {
            var job = await context.Jobs.AsNoTracking().SingleAsync(Ct);
            Assert.Equal(("failed", 5), (job.Status, job.Attempts));
        }
        Assert.Null(Assert.Single(await w.RemindersAsync()).SentAt);

        w.Mail.Down = false;
        w.Clock.Advance(TimeSpan.FromHours(1));
        await w.TurnAsync();

        Assert.Single(w.Mail.Sent);
        Assert.NotNull(Assert.Single(await w.RemindersAsync()).SentAt);
    }

    [Fact]
    public async Task AReminderThatFailsForADayIsLeftAlone()
    {
        await using var w = await WorldAsync();
        await w.PlanAsync();
        await w.SqlAsync("UPDATE jobs SET status = 'failed', attempts = 5, finished_at = $1", MidJanuary);

        w.Clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(0, await w.PlanAsync());
        w.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await w.PlanAsync());
        await w.SqlAsync("UPDATE jobs SET status = 'failed', attempts = 5, finished_at = $1", MidJanuary);
        w.Clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(0, await w.PlanAsync());
    }

    [Fact]
    public async Task WorkersPlanningAtTheSameMomentQueueOneReminder()
    {
        await using var w = await WorldAsync();

        var queued = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => w.PlanAsync()));

        Assert.Equal(1, queued.Sum());
        Assert.Single(await w.RemindersAsync());
    }
}
