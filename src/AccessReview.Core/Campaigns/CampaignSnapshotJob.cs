using System.Text.Json;
using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using AccessReview.Core.Jobs;
using AccessReview.Core.People;
using AccessReview.Core.Systems;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Core.Campaigns;

/// <summary>
/// Copies every active grant of a draft campaign's systems into items, with hints and a proposed
/// reviewer (C1, decision 7). Either every item is made or none is, and the campaign records why.
/// </summary>
public sealed class CampaignSnapshotJob(AppDbContext db, AuditLog audit, OrgCalendar calendar) : IJobHandler
{
    public const string JobKind = "campaign.snapshot";

    /// <summary>How recent a system's last successful sync must be (C1).</summary>
    public static readonly TimeSpan Freshness = TimeSpan.FromDays(7);

    /// <summary>Enough to act on without making the campaign row huge.</summary>
    public const int MaxProblems = 100;

    public string Kind => JobKind;

    public async Task RunAsync(Job job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        using var payload = JsonDocument.Parse(job.Payload);
        var campaignId = payload.RootElement.GetProperty("campaignId").GetGuid();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var campaign = (await db.Campaigns.FromSql($"SELECT * FROM campaigns WHERE id = {campaignId} FOR UPDATE")
            .ToListAsync(cancellationToken)).SingleOrDefault();
        if (campaign is not { Status: Campaign.Draft, SnapshotStatus: Snapshot.Pending })
        {
            // Already taken by an earlier run of this job.
            return;
        }

        // A sync applies its grants holding its system's row, and a people import holds this
        // lock, so neither can land halfway through the copy.
        var systemIds = campaign.SystemIds;
        var systems = await db.Systems
            .FromSql($"SELECT * FROM systems WHERE id = ANY({systemIds}) ORDER BY id FOR UPDATE")
            .AsNoTracking().ToListAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(7301946207215317)", cancellationToken);

        var now = calendar.Now;
        var problems = new List<string>();
        var syncs = await LatestSyncsAsync(systemIds, now, cancellationToken);
        foreach (var system in systems.Where(s => !syncs.ContainsKey(s.Id)).OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            problems.Add($"{system.Name}: no successful sync in the last {Freshness.Days} days.");
        }
        if (systems.Count != systemIds.Length)
        {
            problems.Add("A chosen system no longer exists.");
        }

        var peopleLinked = await new PersonUsers(db).LinkByEmailAsync(cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        var items = problems.Count == 0 ? await ItemsAsync(campaign, systemIds, problems, now, cancellationToken) : [];
        if (problems.Count == 0 && items.Count == 0)
        {
            problems.Add("None of the chosen systems has any access to review.");
        }

        campaign.SnapshotAt = now;
        if (problems.Count > 0)
        {
            campaign.SnapshotStatus = Snapshot.Failed;
            campaign.SnapshotProblems = JsonSerializer.Serialize(Capped(problems));
            await db.SaveChangesAsync(cancellationToken);
            await audit.WriteAsync(campaign.CreatedBy, "campaign.snapshot_failed", "campaign", campaign.Id,
                new { problems = problems.Count }, cancellationToken);
        }
        else
        {
            db.CampaignSystems.AddRange(syncs.Select(s => new CampaignSystem
            {
                CampaignId = campaign.Id,
                SystemId = s.Key,
                SnapshotSyncId = s.Value,
            }));
            db.CampaignItems.AddRange(items);
            campaign.SnapshotStatus = Snapshot.Ready;
            await db.SaveChangesAsync(cancellationToken);
            await audit.WriteAsync(campaign.CreatedBy, "campaign.snapshot_taken", "campaign", campaign.Id,
                new
                {
                    items = items.Count,
                    flagged = items.Count(i => i.Hints.Length > 0),
                    systems = systemIds.Length,
                    peopleLinked,
                }, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>The latest successful sync of each system, if it finished within <see cref="Freshness"/>.</summary>
    private async Task<Dictionary<Guid, Guid>> LatestSyncsAsync(Guid[] systemIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // A failed sync since then changed nothing (SR13), so the last success is still what's there.
        var since = now - Freshness;
        var runs = await db.SyncRuns.AsNoTracking()
            .Where(r => systemIds.Contains(r.SystemId) && r.Status == SyncRun.Succeeded && r.FinishedAt >= since)
            .Select(r => new { r.SystemId, r.Id, r.FinishedAt })
            .ToListAsync(cancellationToken);
        return runs.GroupBy(r => r.SystemId)
            .ToDictionary(g => g.Key, g => g.MaxBy(r => r.FinishedAt)!.Id);
    }

    private async Task<List<CampaignItem>> ItemsAsync(
        Campaign campaign, Guid[] systemIds, List<string> problems, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var grants = await (
            from g in db.Grants
            join a in db.Accounts on g.AccountId equals a.Id
            join e in db.Entitlements on g.EntitlementId equals e.Id
            join s in db.Systems on a.SystemId equals s.Id
            where systemIds.Contains(s.Id) && g.RemovedAt == null
            orderby s.Name, a.Login, e.Key
            select new
            {
                GrantId = g.Id,
                SystemName = s.Name,
                SystemKind = s.Kind,
                s.OwnerUserId,
                a.Login,
                a.ExternalId,
                a.PersonId,
                a.LastLoginAt,
                EntitlementId = e.Id,
                e.Key,
                e.DisplayName,
                e.Privileged,
            }).AsNoTracking().ToListAsync(cancellationToken);

        // Up to 50,000 people: small enough to hold in memory for the copy and the counts.
        var people = await db.People.AsNoTracking().ToDictionaryAsync(p => p.Id, cancellationToken);
        var users = await db.Users.AsNoTracking().Where(u => u.DisabledAt == null)
            .Select(u => new { u.Id, u.Role }).ToListAsync(cancellationToken);
        var admins = users.Where(u => u.Role == Roles.Admin).Select(u => u.Id)
            // The Admin running the campaign is the first to fall back on.
            .OrderBy(id => id == campaign.CreatedBy ? 0 : 1).ThenBy(id => id).ToList();
        var reviewers = new ReviewerRule(
            people.Values.ToDictionary(p => p.Id, p => new ReviewerPerson(p.Id, p.UserId, p.ManagerId, p.Status)),
            // Auditors change nothing, so the rule falls through to the next candidate (#101).
            users.Where(u => u.Role != Roles.Auditor).Select(u => u.Id).ToHashSet(),
            admins);

        var active = people.Values.Where(p => p is { Status: PersonStatus.Active, Department: not null }).ToList();
        var departmentSizes = active.GroupBy(p => p.Department!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var activeById = active.ToDictionary(p => p.Id);
        var holders = grants
            .Where(g => g.PersonId is { } id && activeById.ContainsKey(id))
            .Select(g => (Department: activeById[g.PersonId!.Value].Department!, g.EntitlementId, Person: g.PersonId!.Value))
            .Distinct()
            .GroupBy(h => (h.Department, h.EntitlementId))
            .ToDictionary(g => g.Key, g => g.Count());
        var hints = new RiskHints(departmentSizes, holders, now, calendar.DateOf(now));

        var items = new List<CampaignItem>(grants.Count);
        foreach (var g in grants)
        {
            var person = g.PersonId is { } personId ? people[personId] : null;
            var reviewer = reviewers.For(person?.Id, g.OwnerUserId);
            if (reviewer is null)
            {
                problems.Add($"{g.SystemName}: {g.Login} ({g.Key}) has nobody who can review it.");
                continue;
            }
            var itemHints = hints.For(new HintGrant(
                g.SystemKind, g.EntitlementId, g.Key, g.Privileged, g.LastLoginAt,
                person is null ? null : new HintPerson(person.Status, person.EndedOn, person.Department)));
            items.Add(new CampaignItem
            {
                CampaignId = campaign.Id,
                GrantId = g.GrantId,
                SystemName = g.SystemName,
                AccountLogin = g.Login,
                AccountExternalId = g.ExternalId,
                PersonId = person?.Id,
                PersonDisplayName = person?.DisplayName,
                PersonEmail = person?.Email,
                PersonDepartment = person?.Department,
                PersonStatus = person?.Status,
                EntitlementKey = g.Key,
                EntitlementDisplayName = g.DisplayName,
                Privileged = g.Privileged,
                Hints = [.. itemHints.Hints],
                HintDetails = JsonSerializer.Serialize(itemHints.Details),
                ReviewerUserId = reviewer.Value,
            });
        }
        return items;
    }

    private static List<string> Capped(List<string> problems) =>
        problems.Count <= MaxProblems
            ? problems
            : [.. problems.Take(MaxProblems - 1), $"... and {problems.Count - (MaxProblems - 1)} more."];
}
