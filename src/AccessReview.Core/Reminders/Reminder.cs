namespace AccessReview.Core.Reminders;

/// <summary>One email to one reviewer about one campaign (#6).</summary>
public sealed class Reminder
{
    public const string Started = "started";
    public const string DueSoon = "due_soon";
    public const string Overdue = "overdue";

    public const int DueSoonDays = 3;

    /// <summary>The hour, where the organisation is, from which a new day's reminders go out.</summary>
    public const int SendHour = 8;

    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid CampaignId { get; init; }
    public required Guid UserId { get; init; }
    public required string Kind { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>The job that sends it: the latest one, when an earlier one gave up.</summary>
    public Guid? JobId { get; set; }

    public DateTimeOffset? SentAt { get; set; }

    /// <summary>
    /// The one kind an active campaign calls for now. A campaign due within three days of its start goes
    /// straight to "due soon", and one that's overdue when mail is first set up straight to "overdue".
    /// </summary>
    public static string KindNow(OrgCalendar calendar, DateOnly dueOn)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        // The day turns at 8 in the morning here, so nobody is mailed at midnight.
        var day = calendar.DateOf(calendar.Now.AddHours(-SendHour));
        return day > dueOn ? Overdue : day >= dueOn.AddDays(-DueSoonDays) ? DueSoon : Started;
    }
}
