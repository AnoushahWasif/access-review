using System.Data;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AccessReview.Core.Audit;
using AccessReview.Core.Campaigns;
using AccessReview.Core.Database;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Core.Evidence;

public enum EvidenceStatus
{
    Ready,
    NotFound,
    NotClosed,
}

public sealed record EvidenceExport(EvidenceStatus Status, byte[] Zip, string FileName);

/// <summary>
/// One closed campaign's evidence as a ZIP (R3): what was decided, what was removed and proved
/// gone, the campaign's audit events, how fast each reviewer went, and a manifest with every
/// file's SHA-256 and the audit head hash at export time (SR14, decision 9).
/// </summary>
public sealed partial class EvidencePack(AppDbContext db, AuditLog audit, OrgCalendar calendar)
{
    public const string Items = "items.csv";
    public const string Remediations = "remediations.csv";
    public const string AuditEvents = "audit-events.jsonl";
    public const string Pace = "reviewer-pace.csv";
    public const string Reassignments = "reassignments.csv";
    public const string Summary = "summary.md";
    public const string Manifest = "manifest.json";

    /// <summary>Snapshot reads tried before falling back to reading under the audit lock (#112).</summary>
    internal const int SnapshotAttempts = 3;

    /// <summary>For tests: runs inside a snapshot read once it has started, with the attempt number.</summary>
    internal Func<int, CancellationToken, Task>? WhileReading { get; set; }

    public async Task<EvidenceExport> ExportAsync(Guid campaignId, Guid exportedBy, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= SnapshotAttempts; attempt++)
        {
            if (await FromSnapshotAsync(campaignId, exportedBy, attempt, cancellationToken) is { } export)
            {
                return export;
            }
        }
        // Something about this campaign changed during every try. Reading under the lock always finishes.
        return await UnderLockAsync(campaignId, exportedBy, cancellationToken);
    }

    /// <summary>
    /// Reads without the audit lock, so decisions, syncs and sign-ins aren't held up while a big campaign is
    /// read (#112). Returns null when something about the campaign changed after the snapshot.
    /// </summary>
    private async Task<EvidenceExport?> FromSnapshotAsync(
        Guid campaignId, Guid exportedBy, int attempt, CancellationToken cancellationToken)
    {
        long seen;
        Data data;
        await using (var read = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken))
        {
            // REPEATABLE READ fixes the snapshot at the first statement: this seq and every read below see one moment.
            seen = await db.AuditEvents.MaxAsync(e => (long?)e.Seq, cancellationToken) ?? 0;
            var campaign = await db.Campaigns.AsNoTracking().SingleOrDefaultAsync(c => c.Id == campaignId, cancellationToken);
            if (campaign is null || campaign.Status != Campaign.Closed)
            {
                return Refused(campaign);
            }
            if (WhileReading is { } hook)
            {
                await hook(attempt, cancellationToken);
            }
            data = await ReadAsync(campaign, cancellationToken);
            await read.CommitAsync(cancellationToken);
        }

        await using var write = await db.Database.BeginTransactionAsync(cancellationToken);
        // Every change writes its audit event under this lock. So with it held, a change the snapshot missed
        // shows up as an event about this campaign after the snapshot's last one, and none can arrive now.
        // Checking before writing means a retry leaves nothing behind, not even a gap in seq.
        await audit.LockAsync(cancellationToken);
        if (await CampaignEvents(campaignId).AnyAsync(e => e.Seq > seen, cancellationToken))
        {
            return null;
        }
        var head = await audit.WriteAsync(exportedBy, "campaign.evidence_exported", "campaign", campaignId, new { }, cancellationToken);
        await write.CommitAsync(cancellationToken);
        // The export's own event is the pack's last line and its head, as when it was read under the lock.
        data.Events.Add(head);
        return Pack(data, head, exportedBy);
    }

    private async Task<EvidenceExport> UnderLockAsync(Guid campaignId, Guid exportedBy, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var campaign = await db.Campaigns.AsNoTracking().SingleOrDefaultAsync(c => c.Id == campaignId, cancellationToken);
        if (campaign is null || campaign.Status != Campaign.Closed)
        {
            return Refused(campaign);
        }

        // Writing this first holds the audit lock until commit. Every change writes its audit
        // event under that lock, so nothing else commits while the reads below run: the files
        // and the head hash describe the same moment.
        var head = await audit.WriteAsync(exportedBy, "campaign.evidence_exported", "campaign", campaignId, new { }, cancellationToken);
        var data = await ReadAsync(campaign, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Pack(data, head, exportedBy);
    }

    private static EvidenceExport Refused(Campaign? campaign) =>
        new(campaign is null ? EvidenceStatus.NotFound : EvidenceStatus.NotClosed, [], "");

    private static EvidenceExport Pack(Data data, AuditEvent head, Guid exportedBy)
    {
        var files = new List<(string Name, byte[] Content)>
        {
            (Items, ItemsCsv(data)),
            (Remediations, RemediationsCsv(data)),
            (AuditEvents, AuditJsonLines(data.Events)),
            (Pace, PaceCsv(data)),
            (Reassignments, ReassignmentsCsv(data)),
            (Summary, SummaryMarkdown(data, head, exportedBy)),
        };
        files.Add((Manifest, ManifestJson(data.Campaign, head, exportedBy, files)));
        return new EvidenceExport(EvidenceStatus.Ready, Zip(files, head.At), $"evidence-{data.Campaign.Id}.zip");
    }

    private sealed record SystemLine(string Name, string Kind, Guid SnapshotSyncId, DateTimeOffset? SnapshotFinishedAt);

    private sealed record RemediationLine(
        Guid Id, Guid ItemId, string System, string Login, string Entitlement, string Status, Guid? Owner, DateOnly DueOn,
        DateTimeOffset? MarkedDoneAt, DateTimeOffset? VerifiedAt, Guid? VerifiedBySyncId, string? SyncSource,
        DateTimeOffset? SyncFinishedAt, int TimesReopened);

    private sealed record Data(
        Campaign Campaign, List<SystemLine> Systems, List<CampaignItem> Items, List<RemediationLine> Remediations,
        List<AuditEvent> Events, Dictionary<Guid, string> Emails, DateOnly Today, DateOnly? ClosedOn)
    {
        /// <summary>
        /// The user's email when the pack was made. Every one comes with an id column too: the id
        /// is what the audit events use, and it doesn't change if the email ever does (#113).
        /// </summary>
        public string Who(Guid? id) =>
            id is null ? "" : Emails.TryGetValue(id.Value, out var email) ? email : Id(id);

        public static string Id(Guid? id) => id?.ToString("D", CultureInfo.InvariantCulture) ?? "";
    }

    private async Task<Data> ReadAsync(Campaign campaign, CancellationToken cancellationToken)
    {
        var id = campaign.Id;
        var systems = await (from cs in db.CampaignSystems.AsNoTracking()
                             where cs.CampaignId == id
                             join s in db.Systems on cs.SystemId equals s.Id
                             join r in db.SyncRuns on cs.SnapshotSyncId equals r.Id
                             orderby s.Name
                             select new SystemLine(s.Name, s.Kind, r.Id, r.FinishedAt)).ToListAsync(cancellationToken);
        var items = await db.CampaignItems.AsNoTracking().Where(i => i.CampaignId == id)
            .OrderBy(i => i.SystemName).ThenBy(i => i.AccountLogin).ThenBy(i => i.EntitlementKey).ThenBy(i => i.Id)
            .ToListAsync(cancellationToken);
        var remediations = await (from r in db.Remediations.AsNoTracking()
                                  join i in db.CampaignItems on r.CampaignItemId equals i.Id
                                  where i.CampaignId == id
                                  join s in db.SyncRuns on r.VerifiedBySyncId equals (Guid?)s.Id into runs
                                  from s in runs.DefaultIfEmpty()
                                  orderby i.SystemName, i.AccountLogin, i.EntitlementKey, r.Id
                                  select new RemediationLine(
                                      r.Id, i.Id, i.SystemName, i.AccountLogin, i.EntitlementKey, r.Status, r.OwnerUserId, r.DueOn,
                                      r.MarkedDoneAt, r.VerifiedAt, r.VerifiedBySyncId, s == null ? null : s.Source,
                                      s == null ? null : s.FinishedAt, r.TimesReopened)).ToListAsync(cancellationToken);
        var events = await CampaignEvents(id).OrderBy(e => e.Seq).ToListAsync(cancellationToken);
        var emails = await db.Users.AsNoTracking().ToDictionaryAsync(u => u.Id, u => u.Email ?? "", cancellationToken);
        return new Data(campaign, systems, items, remediations, events, emails,
            calendar.Today, campaign.ClosedAt is { } closedAt ? calendar.DateOf(closedAt) : null);
    }

    private IQueryable<AuditEvent> CampaignEvents(Guid id) =>
        db.AuditEvents.AsNoTracking()
            .Where(e => (e.TargetType == "campaign" && e.TargetId == id)
                || (e.TargetType == "campaign_item" && db.CampaignItems.Any(i => i.Id == e.TargetId && i.CampaignId == id))
                || (e.TargetType == "approval" && db.Approvals.Any(a => a.Id == e.TargetId && a.CampaignId == id))
                || (e.TargetType == "remediation" && db.Remediations.Any(r => r.Id == e.TargetId
                    && db.CampaignItems.Any(i => i.Id == r.CampaignItemId && i.CampaignId == id))));

    private static byte[] ItemsCsv(Data data)
    {
        var table = new CsvTable(
            "item_id", "system", "account_login", "account_id", "person", "person_email", "department", "person_status",
            "entitlement", "entitlement_name", "privileged", "hints", "reviewer", "reviewer_id", "decision", "reason", "decided_at",
            "decided_by", "decided_by_id");
        foreach (var i in data.Items)
        {
            table.Add(i.Id, i.SystemName, i.AccountLogin, i.AccountExternalId, i.PersonDisplayName, i.PersonEmail,
                i.PersonDepartment, i.PersonStatus, i.EntitlementKey, i.EntitlementDisplayName, i.Privileged,
                string.Join(';', i.Hints), data.Who(i.ReviewerUserId), Data.Id(i.ReviewerUserId), i.Decision, i.Reason, i.DecidedAt,
                data.Who(i.DecidedBy), Data.Id(i.DecidedBy));
        }
        return table.ToBytes();
    }

    private static byte[] RemediationsCsv(Data data)
    {
        var table = new CsvTable(
            "remediation_id", "item_id", "system", "account_login", "entitlement", "status", "owner", "owner_id", "due_on", "overdue",
            "marked_done_at", "verified_at", "verified_by_sync_run", "sync_source", "sync_finished_at", "times_reopened");
        foreach (var r in data.Remediations)
        {
            table.Add(r.Id, r.ItemId, r.System, r.Login, r.Entitlement, r.Status, data.Who(r.Owner), Data.Id(r.Owner), r.DueOn,
                r.VerifiedAt is null && data.Today > r.DueOn, r.MarkedDoneAt, r.VerifiedAt, r.VerifiedBySyncId, r.SyncSource,
                r.SyncFinishedAt, r.TimesReopened);
        }
        return table.ToBytes();
    }

    private static byte[] PaceCsv(Data data)
    {
        var table = new CsvTable(
            "reviewer", "reviewer_id", "decisions", "first_decision_at", "last_decision_at", "shortest_gap_seconds", "most_in_one_minute");
        var byReviewer = data.Events.Where(e => e.Action == "campaign_item.decided")
            .GroupBy(e => e.ActorUserId)
            .Select(g => (Reviewer: data.Who(g.Key), Id: g.Key, Pace: ReviewerPace.From(g.Select(e => e.At))))
            .OrderByDescending(r => r.Pace.MostInOneMinute).ThenBy(r => r.Reviewer, StringComparer.Ordinal);
        foreach (var (reviewer, id, pace) in byReviewer)
        {
            table.Add(reviewer, Data.Id(id), pace.Decisions, pace.First, pace.Last,
                pace.ShortestGap is { } gap ? (object?)Math.Round(gap.TotalSeconds, 3) : null, pace.MostInOneMinute);
        }
        return table.ToBytes();
    }

    private static byte[] ReassignmentsCsv(Data data)
    {
        var table = new CsvTable(
            "at", "item_id", "system", "account_login", "entitlement", "from_reviewer", "from_reviewer_id", "to_reviewer",
            "to_reviewer_id", "by", "by_id", "approved_by", "approved_by_id", "reason");
        var items = data.Items.ToDictionary(i => i.Id);
        foreach (var e in data.Events.Where(e => e.Action == "campaign_item.reassigned"))
        {
            using var json = JsonDocument.Parse(e.Data);
            var d = json.RootElement;
            var item = items[e.TargetId!.Value];
            var (from, to) = (d.GetProperty("from").GetGuid(), d.GetProperty("to").GetGuid());
            var approver = ApprovedBy(d);
            table.Add(e.At, item.Id, item.SystemName, item.AccountLogin, item.EntitlementKey,
                data.Who(from), Data.Id(from), data.Who(to), Data.Id(to), data.Who(e.ActorUserId), Data.Id(e.ActorUserId),
                data.Who(approver), Data.Id(approver), d.GetProperty("reason").GetString());
        }
        return table.ToBytes();
    }

    /// <summary>The second Admin, if the action needed one (#3).</summary>
    private static Guid? ApprovedBy(JsonElement data) => data.TryGetProperty("approvedBy", out var id) ? id.GetGuid() : null;

    private static byte[] AuditJsonLines(List<AuditEvent> events)
    {
        using var stream = new MemoryStream();
        foreach (var e in events)
        {
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteNumber("seq", e.Seq);
                writer.WriteString("id", e.Id);
                writer.WriteString("at", Timestamp(e.At));
                if (e.ActorUserId is { } actor)
                {
                    writer.WriteString("actorUserId", actor);
                }
                else
                {
                    writer.WriteNull("actorUserId");
                }
                writer.WriteString("action", e.Action);
                writer.WriteString("targetType", e.TargetType);
                if (e.TargetId is { } target)
                {
                    writer.WriteString("targetId", target);
                }
                else
                {
                    writer.WriteNull("targetId");
                }
                writer.WritePropertyName("data");
                writer.WriteRawValue(e.Data);
                writer.WriteString("prevHash", Convert.ToHexStringLower(e.PrevHash));
                writer.WriteString("hash", Convert.ToHexStringLower(e.Hash));
                writer.WriteEndObject();
            }
            stream.WriteByte((byte)'\n');
        }
        return stream.ToArray();
    }

    private static byte[] SummaryMarkdown(Data data, AuditEvent head, Guid exportedBy)
    {
        var c = data.Campaign;
        var text = new StringBuilder();
        void Line(string line) => text.Append(line).Append('\n');
        string Count(string? decision) => data.Items.Count(i => i.Decision == decision).ToString(CultureInfo.InvariantCulture);
        int Remediated(string status) => data.Remediations.Count(r => r.Status == status);

        string Approval()
        {
            var closed = data.Events.LastOrDefault(e => e.Action == "campaign.closed");
            if (closed is null)
            {
                return "";
            }
            using var json = JsonDocument.Parse(closed.Data);
            return ApprovedBy(json.RootElement) is { } approver ? $", approved by {Md(data.Who(approver))}" : "";
        }

        Line($"# Access review evidence: {Md(c.Name)}");
        Line("");
        Line(Inv($"- Campaign: `{c.Id}`"));
        Line($"- Created {CsvTable.Format(c.CreatedAt)} by {Md(data.Who(c.CreatedBy))}");
        Line($"- Activated {CsvTable.Format(c.ActivatedAt)}, due {CsvTable.Format(c.DueOn)}");
        Line($"- Closed {CsvTable.Format(c.ClosedAt)} by {Md(data.Who(c.ClosedBy))}{Approval()}");
        Line($"- Exported {CsvTable.Format(head.At)} by {Md(data.Who(exportedBy))}");
        Line("");
        Line("## Systems");
        Line("");
        foreach (var s in data.Systems)
        {
            Line(Inv($"- {Md(s.Name)} ({s.Kind}), snapshot from sync run `{s.SnapshotSyncId}` finished {CsvTable.Format(s.SnapshotFinishedAt)}"));
        }
        Line("");
        Line("## Decisions");
        Line("");
        Line("| Decision | Items |");
        Line("|---|---|");
        Line($"| keep | {Count(CampaignItem.Keep)} |");
        Line($"| revoke | {Count(CampaignItem.Revoke)} |");
        Line($"| not reviewed | {Count(CampaignItem.NotReviewed)} |");
        Line(Inv($"| total | {data.Items.Count} |"));
        Line("");
        Line("## Remediations");
        Line("");
        Line(Inv(
            $"{data.Remediations.Count} for {Count(CampaignItem.Revoke)} revokes: {Remediated("verified")} verified by a sync, {Remediated("marked_done")} marked done and waiting for a sync, {Remediated("open")} open."));
        Line("");
        Line("## Early or incomplete close");
        Line("");
        var notReviewed = data.Items.Count(i => i.Decision == CampaignItem.NotReviewed);
        var closedOn = data.ClosedOn!.Value;
        if (notReviewed == 0 && closedOn <= c.DueOn && c.CloseReason is null)
        {
            Line("No. Every item was decided and the campaign closed on or before its due date.");
        }
        else
        {
            if (notReviewed > 0)
            {
                Line(Inv($"- {notReviewed} items were not reviewed. They are recorded as not reviewed, never as kept."));
            }
            if (closedOn > c.DueOn)
            {
                Line(Inv($"- Closed {closedOn.DayNumber - c.DueOn.DayNumber} days after the due date."));
            }
            Line($"- Reason given: {(c.CloseReason is null ? "none" : Md(c.CloseReason))}");
        }
        Line("");
        Line("## Reassignments");
        Line("");
        var moved = data.Events.Count(e => e.Action == "campaign_item.reassigned");
        Line(moved == 0
            ? "None."
            : Inv($"{moved} items were moved to another reviewer. Each is listed with who moved it, who approved it if that was needed, and why in {Reassignments}."));
        Line("");
        Line("## Checking this pack");
        Line("");
        Line($"- {Manifest} has the SHA-256 of every other file in this ZIP.");
        Line(Inv(
            $"- The audit log head when this was exported was event {head.Seq}, hash `{Convert.ToHexStringLower(head.Hash)}`. That event is this export."));
        Line(Inv($"- Every line of {AuditEvents} has its own hash and the one before it. A later chain check must still show event {head.Seq} with the hash above, or the log was rewritten."));
        Line("- Every CSV cell starting with =, +, -, @, tab or carriage return has a ' added in front, so it opens as text.");
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    private static byte[] ManifestJson(Campaign campaign, AuditEvent head, Guid exportedBy, List<(string Name, byte[] Content)> files)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("campaignId", campaign.Id);
            writer.WriteString("campaignName", campaign.Name);
            writer.WriteString("exportedAt", Timestamp(head.At));
            writer.WriteString("exportedBy", exportedBy);
            writer.WriteStartObject("auditHead");
            writer.WriteNumber("seq", head.Seq);
            writer.WriteString("hash", Convert.ToHexStringLower(head.Hash));
            writer.WriteEndObject();
            writer.WriteStartArray("files");
            foreach (var (name, content) in files)
            {
                writer.WriteStartObject();
                writer.WriteString("name", name);
                writer.WriteNumber("bytes", content.Length);
                writer.WriteString("sha256", Convert.ToHexStringLower(SHA256.HashData(content)));
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    private static byte[] Zip(List<(string Name, byte[] Content)> files, DateTimeOffset at)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in files)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                entry.LastWriteTime = at;
                using var entryStream = entry.Open();
                entryStream.Write(content);
            }
        }
        return stream.ToArray();
    }

    private static string Inv(FormattableString text) => FormattableString.Invariant(text);

    private static string Timestamp(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);

    /// <summary>Names and reasons are typed by people; escaped so they can't add links, images or HTML to the summary.</summary>
    private static string Md(string text) => MarkdownSpecial().Replace(text.ReplaceLineEndings(" "), @"\$0");

    [GeneratedRegex(@"[\\`*_{}\[\]()#+\-.!|<>~]")]
    private static partial Regex MarkdownSpecial();
}
