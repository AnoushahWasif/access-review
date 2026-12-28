using System.Net.Http.Json;
using System.Text.Json;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using AccessReview.Tests.Reviews;

namespace AccessReview.Tests.Reminders;

public sealed class ReminderProgressTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(string? Kind, bool Failing)> LeadAsync(ReviewSetup s)
    {
        var detail = await s.Admin.GetFromJsonAsync<JsonElement>(Browsing.Url($"/api/v1/campaigns/{s.Campaign}"), Ct);
        var lead = detail.GetProperty("reviewers").EnumerateArray().Single(r => r.GetProperty("userId").GetGuid() == s.LeadId);
        var last = lead.GetProperty("lastReminder");
        return (last.ValueKind == JsonValueKind.Null ? null : last.GetProperty("kind").GetString(),
            lead.GetProperty("reminderFailing").GetBoolean());
    }

    private static async Task ReminderAsync(ReviewSetup s, string kind, string? sentAt, string? error)
    {
        var job = Guid.CreateVersion7();
        await using var db = await s.DbAsync();
        await Sql.ExecAsync(db, """
            INSERT INTO jobs (id, kind, payload, status, run_after, last_error) VALUES ($1, 'reminder.send', '{}', 'queued', now(), $2)
            """, job, error);
        await Sql.ExecAsync(db, """
            INSERT INTO reminders (id, campaign_id, user_id, kind, created_at, job_id, sent_at)
            VALUES (gen_random_uuid(), $1, $2, $3, now(), $4, $5::text::timestamptz)
            """, s.Campaign, s.LeadId, kind, job, sentAt);
    }

    [Fact]
    public async Task TheLatestSentReminderIsShownAndAWaitingOneIsnt()
    {
        await using var s = await ReviewSetup.CreateAsync(postgres);
        Assert.Equal(((string?)null, false), await LeadAsync(s));

        await ReminderAsync(s, "due_soon", "2027-01-28T08:00:00Z", null);
        await ReminderAsync(s, "started", "2027-01-10T09:00:00Z", null);
        await ReminderAsync(s, "overdue", null, null);

        Assert.Equal(("due_soon", false), await LeadAsync(s));
    }

    [Fact]
    public async Task AReminderThatCantBeSentShowsUntilTheCampaignCloses()
    {
        await using var s = await ReviewSetup.CreateAsync(postgres);
        await ReminderAsync(s, "started", null, "SmtpException: connection refused");
        Assert.Equal(((string?)null, true), await LeadAsync(s));

        using var closed = await ReviewSetup.PostAsync(s.Admin, $"/api/v1/campaigns/{s.Campaign}/close", new { reason = "Test over" });
        closed.EnsureSuccessStatusCode();

        Assert.Equal(((string?)null, false), await LeadAsync(s));
    }
}
