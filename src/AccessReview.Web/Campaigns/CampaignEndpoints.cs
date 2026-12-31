using System.Security.Claims;
using System.Text.Json;
using AccessReview.Core;
using AccessReview.Core.Accounts;
using AccessReview.Core.Approvals;
using AccessReview.Core.Audit;
using AccessReview.Core.Campaigns;
using AccessReview.Core.Database;
using AccessReview.Core.Jobs;
using AccessReview.Core.Reminders;
using AccessReview.Core.Systems;
using AccessReview.Web.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Web.Campaigns;

internal static class CampaignEndpoints
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 200;

    public static RouteGroupBuilder MapCampaignEndpoints(this IEndpointRouteBuilder app)
    {
        var campaigns = app.MapGroup("/api/v1/campaigns");
        campaigns.MapPost("", CreateAsync)
            .RequireAuthorization(Policies.Admin)
            .RequireRateLimiting(AuthSetup.JobRateLimit);
        campaigns.MapGet("", ListAsync).RequireAuthorization(Policies.AdminOrAuditor);
        campaigns.MapGet("/{id:guid}", GetAsync).RequireAuthorization(Policies.AdminOrAuditor);
        campaigns.MapGet("/{id:guid}/items", ItemsAsync).RequireAuthorization(Policies.AdminOrAuditor);
        campaigns.MapPost("/{id:guid}/activate", ActivateAsync).RequireAuthorization(Policies.Admin);
        campaigns.MapPost("/{id:guid}/close", CloseAsync).RequireAuthorization(Policies.Admin);
        campaigns.MapPut("/{id:guid}/items/{itemId:guid}/reviewer", ReassignAsync).RequireAuthorization(Policies.Admin);
        campaigns.MapPost("/{id:guid}/reassign", ReassignAllAsync).RequireAuthorization(Policies.Admin);
        return campaigns;
    }

    /// <summary>Creates a draft and queues its snapshot in one transaction (C1, decision 6).</summary>
    private static async Task<IResult> CreateAsync(
        CreateCampaignRequest request, ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db,
        JobQueue jobs, AuditLog audit, OrgCalendar calendar, CancellationToken cancellationToken)
    {
        var name = request.Name?.Trim() ?? "";
        var systemIds = request.SystemIds?.Distinct().ToArray() ?? [];
        var now = calendar.Now;
        var today = calendar.DateOf(now);
        var errors = new Dictionary<string, string[]>();
        if (name.Length is 0 or > 200)
        {
            errors["name"] = ["Give a name of up to 200 characters."];
        }
        if (systemIds.Length is 0 or > 100)
        {
            errors["systemIds"] = ["Choose 1 to 100 systems."];
        }
        if (request.DueOn is not { } dueOn || dueOn <= today || dueOn > today.AddYears(1))
        {
            errors["dueOn"] = ["The due date must be after today and within a year."];
        }
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var systems = await db.Systems.AsNoTracking().Where(s => systemIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Name }).ToListAsync(cancellationToken);
        if (systems.Count != systemIds.Length)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["systemIds"] = ["One or more of these systems doesn't exist."],
            });
        }
        // The snapshot checks this again under its locks; asking here names the systems at once.
        var since = now - CampaignSnapshotJob.Freshness;
        var fresh = await db.SyncRuns.AsNoTracking()
            .Where(r => systemIds.Contains(r.SystemId) && r.Status == SyncRun.Succeeded && r.FinishedAt >= since)
            .Select(r => r.SystemId).Distinct().ToListAsync(cancellationToken);
        var stale = systems.Where(s => !fresh.Contains(s.Id)).Select(s => s.Name).Order(StringComparer.Ordinal).ToList();
        if (stale.Count > 0)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: $"Some systems have no successful sync in the last {CampaignSnapshotJob.Freshness.Days} days",
                extensions: new Dictionary<string, object?> { ["staleSystems"] = stale });
        }

        var admin = Guid.Parse(users.GetUserId(principal)!);
        var campaign = new Campaign
        {
            Name = name,
            DueOn = request.DueOn!.Value,
            CreatedBy = admin,
            CreatedAt = now,
            SystemIds = systemIds,
        };
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        db.Campaigns.Add(campaign);
        var job = jobs.Enqueue(CampaignSnapshotJob.JobKind, new { campaignId = campaign.Id });
        await db.SaveChangesAsync(cancellationToken);
        await audit.WriteAsync(admin, "campaign.created", "campaign", campaign.Id, new { systems = systemIds.Length }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Accepted($"/api/v1/campaigns/{campaign.Id}", new CampaignQueued(campaign.Id, job.Id));
    }

    private static async Task<IResult> ListAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var campaigns = await db.Campaigns.AsNoTracking().OrderByDescending(c => c.CreatedAt).Take(200)
            .ToListAsync(cancellationToken);
        var ids = campaigns.Select(c => c.Id).ToList();
        var counts = await db.CampaignItems.AsNoTracking().Where(i => ids.Contains(i.CampaignId))
            .GroupBy(i => i.CampaignId)
            .Select(g => new { g.Key, Items = g.Count(), Decided = g.Count(i => i.Decision != null) })
            .ToDictionaryAsync(g => g.Key, g => (g.Items, g.Decided), cancellationToken);
        return Results.Ok(campaigns.Select(c => Summary(c, counts.GetValueOrDefault(c.Id))));
    }

    /// <summary>One campaign with its snapshot problems and progress per reviewer and per system (C4).</summary>
    private static async Task<IResult> GetAsync(Guid id, AppDbContext db, OrgCalendar calendar, CancellationToken cancellationToken)
    {
        var campaign = await db.Campaigns.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, cancellationToken);
        if (campaign is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such campaign");
        }

        var overdue = campaign.Status == Campaign.Active && calendar.Today > campaign.DueOn;
        var byReviewer = await (
            from i in db.CampaignItems
            join u in db.Users on i.ReviewerUserId equals u.Id
            where i.CampaignId == id
            group i by new { u.Id, u.Email, Disabled = u.DisabledAt != null } into g
            select new { g.Key, Items = g.Count(), Decided = g.Count(i => i.Decision != null) })
            .ToListAsync(cancellationToken);
        var reviewerIds = byReviewer.Select(r => r.Key.Id).ToList();
        var known = (await CampaignActions.WithKnownPerson(db).Where(u => reviewerIds.Contains(u.Id))
            .Select(u => u.Id).ToListAsync(cancellationToken)).ToHashSet();
        var reminders = (await (
            from r in db.Reminders
            join j in db.Jobs on r.JobId equals (Guid?)j.Id
            where r.CampaignId == id && (r.SentAt != null || j.LastError != null)
            select new { r.UserId, r.Kind, r.SentAt })
            .ToListAsync(cancellationToken)).ToLookup(r => r.UserId);
        var bySystem = await db.CampaignItems.AsNoTracking().Where(i => i.CampaignId == id)
            .GroupBy(i => i.SystemName)
            .Select(g => new { Name = g.Key, Items = g.Count(), Decided = g.Count(i => i.Decision != null) })
            .ToListAsync(cancellationToken);

        return Results.Ok(new CampaignDetail(
            Summary(campaign, (byReviewer.Sum(r => r.Items), byReviewer.Sum(r => r.Decided))),
            campaign.SystemIds,
            JsonSerializer.Deserialize<string[]>(campaign.SnapshotProblems) ?? [],
            byReviewer.OrderBy(r => r.Key.Email, StringComparer.Ordinal)
                .Select(r => new ReviewerProgress(
                    r.Key.Id, r.Key.Email, r.Key.Disabled, r.Decided, r.Items - r.Decided, overdue ? r.Items - r.Decided : 0,
                    known.Contains(r.Key.Id),
                    reminders[r.Key.Id].Where(m => m.SentAt is not null).OrderByDescending(m => m.SentAt)
                        .Select(m => new ReminderSent(m.Kind, m.SentAt!.Value)).FirstOrDefault(),
                    // An unsent one stops mattering when the campaign closes or the reviewer finishes.
                    campaign.Status == Campaign.Active && r.Items > r.Decided && reminders[r.Key.Id].Any(m => m.SentAt is null)))
                .ToList(),
            bySystem.OrderBy(s => s.Name, StringComparer.Ordinal)
                .Select(s => new SystemProgress(s.Name, s.Decided, s.Items - s.Decided))
                .ToList()));
    }

    private static async Task<IResult> ItemsAsync(
        Guid id, AppDbContext db, int? page = null, int? pageSize = null, Guid? reviewerUserId = null,
        string? system = null, string? hint = null, string? state = null, CancellationToken cancellationToken = default)
    {
        var size = pageSize ?? DefaultPageSize;
        var number = page ?? 1;
        if (size is < 1 or > MaxPageSize || number < 1 || state is not (null or "open" or "decided")
            || system is { Length: > 100 } || hint is { Length: > 50 })
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["page"] = [$"page from 1, pageSize 1 to {MaxPageSize}, state open or decided."],
            });
        }
        if (!await db.Campaigns.AnyAsync(c => c.Id == id, cancellationToken))
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such campaign");
        }

        var query = db.CampaignItems.AsNoTracking().Where(i => i.CampaignId == id);
        if (reviewerUserId is { } reviewer)
        {
            query = query.Where(i => i.ReviewerUserId == reviewer);
        }
        if (system is not null)
        {
            query = query.Where(i => i.SystemName == system);
        }
        if (hint is not null)
        {
            query = query.Where(i => i.Hints.Contains(hint));
        }
        if (state is not null)
        {
            query = state == "open" ? query.Where(i => i.Decision == null) : query.Where(i => i.Decision != null);
        }

        var total = await query.CountAsync(cancellationToken);
        var items = await query
            .OrderBy(i => i.PersonDisplayName).ThenBy(i => i.SystemName).ThenBy(i => i.AccountLogin).ThenBy(i => i.EntitlementKey)
            .Skip((number - 1) * size).Take(size)
            .ToListAsync(cancellationToken);
        return Results.Ok(new ItemPage(items.Select(ItemView.From).ToList(), total, number, size));
    }

    /// <summary>
    /// Draft to active (C1). Only once the snapshot is ready, while every reviewer can still sign in, and once
    /// it's known who each of them is in the HR data (SR6).
    /// </summary>
    private static async Task<IResult> ActivateAsync(
        Guid id, ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db, AuditLog audit,
        OrgCalendar calendar, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Locked, so two Admins activating at once can't both pass the checks.
        var campaign = (await db.Campaigns.FromSql($"SELECT * FROM campaigns WHERE id = {id} FOR UPDATE")
            .ToListAsync(cancellationToken)).SingleOrDefault();
        if (campaign is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such campaign");
        }
        if (campaign.Status != Campaign.Draft)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Only a draft campaign can be activated");
        }
        if (campaign.SnapshotStatus != Snapshot.Ready)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: campaign.SnapshotStatus == Snapshot.Pending ? "The snapshot isn't finished yet" : "The snapshot failed; create a new campaign");
        }
        // A reviewer disabled since the snapshot could never decide; their items need another reviewer first.
        var stranded = await (
            from i in db.CampaignItems
            join u in db.Users on i.ReviewerUserId equals u.Id
            where i.CampaignId == id && u.DisabledAt != null
            select i.Id).CountAsync(cancellationToken);
        if (stranded > 0)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "Some items are assigned to a disabled user",
                extensions: new Dictionary<string, object?> { ["items"] = stranded });
        }
        // No lock on the links: a login that has one, or is marked as having no record, never goes back to neither.
        var known = CampaignActions.WithKnownPerson(db).Select(u => u.Id);
        var unknown = await db.CampaignItems.Where(i => i.CampaignId == id && !known.Contains(i.ReviewerUserId))
            .Select(i => i.ReviewerUserId).Distinct().CountAsync(cancellationToken);
        if (unknown > 0)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "Some reviewers aren't linked to an HR record",
                detail: "Link each one on the Users page or mark them as having none, or move their items to someone else.",
                extensions: new Dictionary<string, object?> { ["unknownReviewers"] = unknown });
        }

        campaign.Status = Campaign.Active;
        campaign.ActivatedAt = calendar.Now;
        await db.SaveChangesAsync(cancellationToken);
        var items = await db.CampaignItems.CountAsync(i => i.CampaignId == id, cancellationToken);
        await audit.WriteAsync(Guid.Parse(users.GetUserId(principal)!), "campaign.activated", "campaign", id,
            new { items }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Ok(Summary(campaign, (items, 0)));
    }

    private static async Task<IResult> CloseAsync(
        Guid id, CloseRequest request, ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db,
        CampaignActions actions, CancellationToken cancellationToken)
    {
        var reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();
        if (reason is { Length: > 2000 } || reason?.Contains('\0', StringComparison.Ordinal) == true)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["reason"] = ["Keep the reason under 2000 characters, without NUL characters."],
            });
        }
        var admin = Guid.Parse(users.GetUserId(principal)!);
        return await db.CommitIfDoneAsync(() => actions.CloseAsync(id, reason, new Actor(admin), cancellationToken), cancellationToken);
    }

    private static async Task<IResult> ReassignAsync(
        Guid id, Guid itemId, ReassignRequest request, ClaimsPrincipal principal, UserManager<AppUser> users,
        AppDbContext db, CampaignActions actions, CancellationToken cancellationToken)
    {
        var reason = request.Reason?.Trim() ?? "";
        var errors = ReassignErrors(request.ReviewerUserId, reason);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }
        var admin = Guid.Parse(users.GetUserId(principal)!);
        return await db.CommitIfDoneAsync(
            () => actions.ReassignAsync(id, itemId, request.ReviewerUserId!.Value, reason, new Actor(admin), cancellationToken), cancellationToken);
    }

    private static async Task<IResult> ReassignAllAsync(
        Guid id, ReassignAllRequest request, ClaimsPrincipal principal, UserManager<AppUser> users,
        AppDbContext db, CampaignActions actions, CancellationToken cancellationToken)
    {
        var reason = request.Reason?.Trim() ?? "";
        var errors = ReassignErrors(request.ReviewerUserId, reason);
        if (request.FromUserId is null)
        {
            errors["fromUserId"] = ["Say whose items to move."];
        }
        else if (request.FromUserId == request.ReviewerUserId)
        {
            errors["reviewerUserId"] = ["Choose someone other than the current reviewer."];
        }
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }
        var admin = Guid.Parse(users.GetUserId(principal)!);
        return await db.CommitIfDoneAsync(
            () => actions.ReassignAllAsync(id, request.FromUserId!.Value, request.ReviewerUserId!.Value, reason, new Actor(admin), cancellationToken),
            cancellationToken);
    }

    private static Dictionary<string, string[]> ReassignErrors(Guid? to, string reason)
    {
        var errors = new Dictionary<string, string[]>();
        if (to is null)
        {
            errors["reviewerUserId"] = ["Choose the new reviewer."];
        }
        if (reason.Length is 0 or > 2000 || reason.Contains('\0', StringComparison.Ordinal))
        {
            errors["reason"] = ["Give a reason of up to 2000 characters."];
        }
        return errors;
    }

    internal static CampaignSummary Summary(Campaign c, (int Items, int Decided) counts) => new(
        c.Id, c.Name, c.Status, c.DueOn, c.SnapshotStatus, c.SnapshotAt, c.CreatedAt, c.ActivatedAt, c.ClosedAt,
        counts.Items, counts.Decided);
}

internal sealed record CreateCampaignRequest(string? Name, Guid[]? SystemIds, DateOnly? DueOn);

internal sealed record CloseRequest(string? Reason);

internal sealed record CampaignClosed(CampaignSummary Campaign, int NotReviewed, int Remediations);

internal sealed record ReassignRequest(Guid? ReviewerUserId, string? Reason);

internal sealed record ReassignAllRequest(Guid? FromUserId, Guid? ReviewerUserId, string? Reason);

internal sealed record Reassigned(int Moved);

internal sealed record CampaignQueued(Guid CampaignId, Guid JobId);

internal sealed record CampaignSummary(
    Guid Id, string Name, string Status, DateOnly DueOn, string SnapshotStatus, DateTimeOffset? SnapshotAt,
    DateTimeOffset CreatedAt, DateTimeOffset? ActivatedAt, DateTimeOffset? ClosedAt, int Items, int Decided);

/// <param name="PersonKnown">False if nobody has said who this login is, so their own access can't be told apart (#91).</param>
/// <param name="ReminderFailing">True while a reminder they should have had can't be sent (#6).</param>
internal sealed record ReviewerProgress(
    Guid UserId, string? Email, bool Disabled, int Decided, int Open, int Overdue, bool PersonKnown,
    ReminderSent? LastReminder, bool ReminderFailing);

/// <param name="Kind">One of <see cref="Reminder"/>'s kinds.</param>
internal sealed record ReminderSent(string Kind, DateTimeOffset SentAt);

internal sealed record SystemProgress(string Name, int Decided, int Open);

internal sealed record CampaignDetail(
    CampaignSummary Campaign, IReadOnlyList<Guid> SystemIds, IReadOnlyList<string> SnapshotProblems,
    IReadOnlyList<ReviewerProgress> Reviewers, IReadOnlyList<SystemProgress> Systems);

internal sealed record ItemView(
    Guid Id, string SystemName, string AccountLogin, Guid? PersonId, string? PersonName, string? PersonDepartment,
    string? PersonStatus, string Entitlement, string EntitlementName, bool Privileged, IReadOnlyList<string> Hints,
    JsonElement HintDetails, Guid ReviewerUserId, string? Decision, string? Reason, DateTimeOffset? DecidedAt)
{
    public static ItemView From(CampaignItem i)
    {
        using var details = JsonDocument.Parse(i.HintDetails);
        return new(i.Id, i.SystemName, i.AccountLogin, i.PersonId, i.PersonDisplayName, i.PersonDepartment, i.PersonStatus,
            i.EntitlementKey, i.EntitlementDisplayName, i.Privileged, i.Hints, details.RootElement.Clone(), i.ReviewerUserId,
            i.Decision, i.Reason, i.DecidedAt);
    }
}

internal sealed record ItemPage(IReadOnlyList<ItemView> Items, int Total, int Page, int PageSize);
