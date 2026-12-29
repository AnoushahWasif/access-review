using System.Globalization;
using System.Text.Json;
using AccessReview.Core.Campaigns;
using AccessReview.Core.Database;
using AccessReview.Core.Jobs;
using AccessReview.Core.Mail;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Core.Reminders;

/// <summary>The page reminders link to.</summary>
public sealed record ReviewsLink(Uri Url);

/// <summary>
/// Sends one reminder, if it's still needed. A worker that dies between sending and recording it sends it
/// again with the same Message-ID: a rare second copy is better than a reminder nobody got.
/// </summary>
public sealed class ReminderJob(AppDbContext db, IMailSender mail, OrgCalendar calendar, ReviewsLink link) : IJobHandler
{
    public const string JobKind = "reminder.send";

    public string Kind => JobKind;

    public async Task RunAsync(Job job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        using var payload = JsonDocument.Parse(job.Payload);
        var id = payload.RootElement.GetProperty("reminderId").GetGuid();
        var reminder = await db.Reminders.SingleOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (reminder is not { SentAt: null })
        {
            // Sent, or found not to be needed, by an earlier run.
            return;
        }

        var campaign = await db.Campaigns.AsNoTracking().SingleAsync(c => c.Id == reminder.CampaignId, cancellationToken);
        var to = await db.Users.Where(u => u.Id == reminder.UserId && u.DisabledAt == null)
            .Select(u => u.Email).SingleOrDefaultAsync(cancellationToken);
        var hasOpenItems = await db.CampaignItems.AnyAsync(
            i => i.CampaignId == reminder.CampaignId && i.ReviewerUserId == reminder.UserId && i.Decision == null,
            cancellationToken);
        if (to is null || !hasOpenItems || campaign.Status != Campaign.Active
            || Reminder.KindNow(calendar, campaign.DueOn) != reminder.Kind)
        {
            db.Reminders.Remove(reminder);
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        var (subject, opening) = Words(reminder.Kind, campaign.DueOn);
        await mail.SendAsync(new OutgoingMail(reminder.Id, to, subject, Body(opening)), cancellationToken);
        reminder.SentAt = calendar.Now;
        // It's gone out, so shutting down now mustn't lose that.
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private static (string Subject, string Opening) Words(string kind, DateOnly dueOn)
    {
        var date = dueOn.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
        return kind switch
        {
            Reminder.Started => ("You have access to review", $"An access review is open and you have items to decide by {date}."),
            Reminder.DueSoon => ("Your access review is due soon", $"You still have items to decide in an access review. It's due on {date}."),
            Reminder.Overdue => ("Your access review is overdue", $"You still have items to decide in an access review that was due on {date}."),
            _ => throw new InvalidOperationException($"Unknown reminder kind '{kind}'."),
        };
    }

    // Nothing about whose access it is or where: mail gets forwarded, and sits in inboxes for years.
    private string Body(string opening) => string.Join("\r\n",
        opening,
        "",
        "Sign in to see them:",
        link.Url.AbsoluteUri,
        "",
        "For privacy, this email doesn't say what's being reviewed.",
        "");
}
