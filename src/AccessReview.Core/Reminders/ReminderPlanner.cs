using AccessReview.Core.Campaigns;
using AccessReview.Core.Database;
using AccessReview.Core.Jobs;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Core.Reminders;

/// <summary>
/// Works out who should have an email by now and queues the ones that are missing (decision 22). It compares
/// the campaigns with the reminders already made, so it can run any number of times, on any number of workers.
/// </summary>
public sealed class ReminderPlanner(AppDbContext db, JobQueue jobs, OrgCalendar calendar)
{
    /// <summary>How long after its job gave up a reminder is tried again.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);

    /// <summary>After this, a reminder that never went out is left alone.</summary>
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromDays(1);

    /// <summary>How many reminders were queued.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var turn = await db.Database
            .SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock(7301946207215318) AS \"Value\"")
            .ToListAsync(cancellationToken);
        if (!turn[0])
        {
            // Another worker is planning right now.
            return 0;
        }

        var now = calendar.Now;
        var due = new List<Reminder>();
        var campaigns = await db.Campaigns.AsNoTracking().Where(c => c.Status == Campaign.Active)
            .Select(c => new { c.Id, c.DueOn }).ToListAsync(cancellationToken);
        foreach (var campaign in campaigns)
        {
            var kind = Reminder.KindNow(calendar, campaign.DueOn);
            due.AddRange(await db.Reminders.FromSql($"""
                INSERT INTO reminders (id, campaign_id, user_id, kind, created_at)
                SELECT gen_random_uuid(), {campaign.Id}, r.user_id, {kind}, {now}
                FROM (
                    SELECT DISTINCT i.reviewer_user_id AS user_id
                    FROM campaign_items i JOIN users u ON u.id = i.reviewer_user_id
                    WHERE i.campaign_id = {campaign.Id} AND i.decision IS NULL AND u.disabled_at IS NULL) r
                ON CONFLICT (campaign_id, user_id, kind) DO NOTHING
                RETURNING *
                """).ToListAsync(cancellationToken));
        }

        // The queue stops trying after about eight minutes, which a mail server outage easily outlasts.
        var retryBefore = now - RetryAfter;
        var since = now - GiveUpAfter;
        due.AddRange(await (
            from r in db.Reminders
            join j in db.Jobs on r.JobId equals (Guid?)j.Id
            where r.SentAt == null && r.CreatedAt > since && j.Status == JobStatus.Failed && j.FinishedAt <= retryBefore
            select r).ToListAsync(cancellationToken));

        foreach (var reminder in due)
        {
            reminder.JobId = jobs.Enqueue(ReminderJob.JobKind, new { reminderId = reminder.Id }).Id;
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return due.Count;
    }
}
