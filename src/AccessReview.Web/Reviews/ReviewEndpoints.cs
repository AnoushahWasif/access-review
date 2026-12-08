using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Core.Campaigns;
using AccessReview.Core.Database;
using AccessReview.Web.Auth;
using AccessReview.Web.Campaigns;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Web.Reviews;

/// <summary>
/// A reviewer's own items (C2). Every query is filtered on the caller in SQL, so someone else's
/// item is a 404, never a 403 (decision 10, SR6).
/// </summary>
internal static class ReviewEndpoints
{
    public const int MaxBulk = 200;

    public static RouteGroupBuilder MapReviewEndpoints(this IEndpointRouteBuilder app)
    {
        var reviews = app.MapGroup("/api/v1/reviews/items");
        reviews.MapGet("", ListAsync).RequireAuthorization(Policies.SignedIn);
        reviews.MapPut("/{id:guid}/decision", DecideAsync).RequireAuthorization(Policies.SignedIn);
        reviews.MapPost("/bulk-keep", BulkKeepAsync).RequireAuthorization(Policies.SignedIn);
        return reviews;
    }

    /// <summary>My items in campaigns that have started. A draft's reviewers can still change, so it isn't shown.</summary>
    private static async Task<IResult> ListAsync(
        ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db, TimeProvider time,
        Guid? campaignId = null, string? state = null, int? page = null, int? pageSize = null,
        CancellationToken cancellationToken = default)
    {
        var size = pageSize ?? CampaignEndpoints.DefaultPageSize;
        var number = page ?? 1;
        if (size is < 1 or > CampaignEndpoints.MaxPageSize || number < 1 || state is not (null or "open" or "decided"))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["page"] = [$"page from 1, pageSize 1 to {CampaignEndpoints.MaxPageSize}, state open or decided."],
            });
        }

        var me = Guid.Parse(users.GetUserId(principal)!);
        var query = Mine(db, me);
        if (campaignId is { } campaign)
        {
            query = query.Where(r => r.Item.CampaignId == campaign);
        }
        if (state is not null)
        {
            query = state == "open" ? query.Where(r => r.Item.Decision == null) : query.Where(r => r.Item.Decision != null);
        }

        var total = await query.CountAsync(cancellationToken);
        var rows = await query
            .OrderBy(r => r.DueOn).ThenBy(r => r.Item.PersonDisplayName).ThenBy(r => r.Item.SystemName)
            .ThenBy(r => r.Item.AccountLogin).ThenBy(r => r.Item.EntitlementKey).ThenBy(r => r.Item.Id)
            .Skip((number - 1) * size).Take(size)
            .ToListAsync(cancellationToken);
        var today = Today(time);
        return Results.Ok(new ReviewPage(rows.Select(r => ReviewItem.From(r, today)).ToList(), total, number, size));
    }

    /// <summary>Keep or revoke one item (C2), guarded by <c>If-Match</c> so a second tab can't overwrite the first (SR12).</summary>
    private static async Task<IResult> DecideAsync(
        Guid id, DecisionRequest request, HttpContext http, ClaimsPrincipal principal, UserManager<AppUser> users,
        AppDbContext db, AuditLog audit, TimeProvider time, CancellationToken cancellationToken)
    {
        if (request.Decision is not (CampaignItem.Keep or CampaignItem.Revoke))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["decision"] = ["Choose keep or revoke."],
            });
        }
        var reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();
        // Postgres text can't hold NUL; caught here it's a 400, not a failed transaction.
        if (reason is { Length: > 2000 } || reason?.Contains('\0', StringComparison.Ordinal) == true)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["reason"] = ["Keep the reason under 2000 characters, without NUL characters."],
            });
        }

        var me = Guid.Parse(users.GetUserId(principal)!);
        var found = await Mine(db, me).Where(r => r.Item.Id == id).Select(r => (Guid?)r.Item.CampaignId)
            .SingleOrDefaultAsync(cancellationToken);
        if (found is not { } campaignId)
        {
            return NotMine();
        }
        if (ParseETag(http.Request.Headers.IfMatch.ToString()) is not { } expected)
        {
            return Results.Problem(statusCode: StatusCodes.Status428PreconditionRequired,
                title: "Send If-Match with the item's ETag");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Campaign first, then the item: the same order as closing, so the two can't deadlock, and
        // the campaign can't close between the check below and this decision's commit.
        var campaign = (await db.Campaigns.FromSql($"SELECT * FROM campaigns WHERE id = {campaignId} FOR SHARE")
            .AsNoTracking().ToListAsync(cancellationToken)).Single();
        var item = (await db.CampaignItems.FromSql($"SELECT *, xmin FROM campaign_items WHERE id = {id} FOR UPDATE")
            .ToListAsync(cancellationToken)).Single();
        // Reassigned while this request waited for the lock.
        if (item.ReviewerUserId != me)
        {
            return NotMine();
        }
        if (campaign.Status != Campaign.Active)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "The campaign is closed");
        }
        if (item.Version != expected)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "Someone changed this item since you loaded it",
                extensions: new Dictionary<string, object?>
                {
                    ["current"] = ReviewItem.From(
                        new MyItem { Item = item, CampaignName = campaign.Name, CampaignStatus = campaign.Status, DueOn = campaign.DueOn },
                        Today(time)),
                });
        }
        // Checked again here, not only at assignment: the person may have been linked to this login since (SR6).
        if (item.PersonId is { } personId && await db.People.AnyAsync(p => p.Id == personId && p.UserId == me, cancellationToken))
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "This item is about your own access; ask an Admin to reassign it");
        }
        if (request.Decision == CampaignItem.Keep && (item.Privileged || item.Hints.Length > 0) && reason is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "Keeping privileged or flagged access needs a reason");
        }

        var previous = item.Decision;
        item.Decision = request.Decision;
        item.Reason = reason;
        item.DecidedAt = time.GetUtcNow();
        item.DecidedBy = me;
        await db.SaveChangesAsync(cancellationToken);
        await audit.WriteAsync(me, "campaign_item.decided", "campaign_item", id,
            new { decision = item.Decision, previous, reason }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        http.Response.Headers.ETag = ETag(item.Version);
        return Results.Ok(new DecisionView(id, item.Decision, item.Reason, item.DecidedAt.Value, me));
    }

    /// <summary>
    /// Keeps up to <see cref="MaxBulk"/> open, unflagged items at once, all or nothing (C2). There's
    /// no If-Match here, so it never touches a decided item: a decision from another tab stays.
    /// </summary>
    private static async Task<IResult> BulkKeepAsync(
        BulkKeepRequest request, ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db,
        AuditLog audit, TimeProvider time, CancellationToken cancellationToken)
    {
        var ids = request.ItemIds?.Distinct().ToArray() ?? [];
        if (ids.Length is 0 or > MaxBulk)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["itemIds"] = [$"Send 1 to {MaxBulk} item ids."],
            });
        }

        var me = Guid.Parse(users.GetUserId(principal)!);
        var campaignIds = await Mine(db, me).Where(r => ids.Contains(r.Item.Id)).Select(r => r.Item.CampaignId)
            .Distinct().ToArrayAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // The same lock order as a single decision and as closing: campaigns, then items, each by id.
        var campaigns = await db.Campaigns
            .FromSql($"SELECT * FROM campaigns WHERE id = ANY({campaignIds}) ORDER BY id FOR SHARE")
            .AsNoTracking().ToListAsync(cancellationToken);
        var items = await db.CampaignItems
            .FromSql($"SELECT *, xmin FROM campaign_items WHERE id = ANY({ids}) AND reviewer_user_id = {me} ORDER BY id FOR UPDATE")
            .ToListAsync(cancellationToken);
        // Unknown, someone else's, in a draft, or reassigned while this waited: all look the same.
        if (items.Count != ids.Length || items.Any(i => !campaignIds.Contains(i.CampaignId)))
        {
            return NotMine();
        }
        if (campaigns.Any(c => c.Status != Campaign.Active))
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "The campaign is closed");
        }
        var flagged = items.Where(i => i.Privileged || i.Hints.Length > 0).Select(i => i.Id).ToList();
        if (flagged.Count > 0)
        {
            return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "Privileged or flagged items need a reason; keep them one at a time",
                extensions: new Dictionary<string, object?> { ["flaggedItems"] = flagged });
        }
        var decided = items.Where(i => i.Decision is not null).Select(i => i.Id).ToList();
        if (decided.Count > 0)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "Some items are already decided",
                extensions: new Dictionary<string, object?> { ["decidedItems"] = decided });
        }
        var people = items.Where(i => i.PersonId is not null).Select(i => i.PersonId!.Value).Distinct().ToList();
        var ownPeople = await db.People.Where(p => people.Contains(p.Id) && p.UserId == me).Select(p => p.Id)
            .ToListAsync(cancellationToken);
        if (ownPeople.Count > 0)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "Some items are about your own access; ask an Admin to reassign them",
                extensions: new Dictionary<string, object?>
                {
                    ["ownItems"] = items.Where(i => i.PersonId is { } p && ownPeople.Contains(p)).Select(i => i.Id).ToList(),
                });
        }

        var now = time.GetUtcNow();
        foreach (var item in items)
        {
            item.Decision = CampaignItem.Keep;
            item.DecidedAt = now;
            item.DecidedBy = me;
        }
        await db.SaveChangesAsync(cancellationToken);
        foreach (var item in items)
        {
            await audit.WriteAsync(me, "campaign_item.decided", "campaign_item", item.Id,
                new { decision = CampaignItem.Keep, previous = (string?)null, reason = (string?)null, bulk = true },
                cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return Results.Ok(new BulkKept(items.Select(i => new KeptItem(i.Id, ETag(i.Version))).ToList()));
    }

    /// <summary>My items in campaigns past the draft stage.</summary>
    private static IQueryable<MyItem> Mine(AppDbContext db, Guid me) =>
        from i in db.CampaignItems.AsNoTracking()
        join c in db.Campaigns on i.CampaignId equals c.Id
        where i.ReviewerUserId == me && c.Status != Campaign.Draft
        select new MyItem { Item = i, CampaignName = c.Name, CampaignStatus = c.Status, DueOn = c.DueOn };

    private static IResult NotMine() =>
        Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such item");

    private static DateOnly Today(TimeProvider time) => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);

    public static string ETag(uint version) => $"\"{version.ToString(CultureInfo.InvariantCulture)}\"";

    /// <summary>Only a strong ETag this API made. <c>*</c> would mean "whatever is there", which is the lost update SR12 prevents.</summary>
    private static uint? ParseETag(string header) =>
        header is ['"', .. var inner, '"'] && uint.TryParse(inner, NumberStyles.None, CultureInfo.InvariantCulture, out var version)
            ? version
            : null;
}

// Built with initialisers, not a constructor, so EF can still filter and sort on its members.
internal sealed class MyItem
{
    public required CampaignItem Item { get; init; }
    public required string CampaignName { get; init; }
    public required string CampaignStatus { get; init; }
    public required DateOnly DueOn { get; init; }
}

internal sealed record BulkKeepRequest(Guid[]? ItemIds);

internal sealed record KeptItem(Guid Id, string Etag);

internal sealed record BulkKept(IReadOnlyList<KeptItem> Items);

internal sealed record DecisionRequest(string? Decision, string? Reason);

internal sealed record DecisionView(Guid Id, string Decision, string? Reason, DateTimeOffset DecidedAt, Guid DecidedBy);

internal sealed record ReviewItem(
    Guid Id, Guid CampaignId, string CampaignName, string CampaignStatus, DateOnly DueOn, bool Overdue,
    string SystemName, string AccountLogin, string? PersonName, string? PersonEmail, string? PersonDepartment,
    string? PersonStatus, string Entitlement, string EntitlementName, bool Privileged, IReadOnlyList<string> Hints,
    JsonElement HintDetails, string? Decision, string? Reason, DateTimeOffset? DecidedAt, string Etag)
{
    public static ReviewItem From(MyItem row, DateOnly today)
    {
        var i = row.Item;
        using var details = JsonDocument.Parse(i.HintDetails);
        return new(i.Id, i.CampaignId, row.CampaignName, row.CampaignStatus, row.DueOn,
            row.CampaignStatus == Campaign.Active && i.Decision is null && today > row.DueOn,
            i.SystemName, i.AccountLogin, i.PersonDisplayName, i.PersonEmail, i.PersonDepartment, i.PersonStatus,
            i.EntitlementKey, i.EntitlementDisplayName, i.Privileged, i.Hints, details.RootElement.Clone(),
            i.Decision, i.Reason, i.DecidedAt, ReviewEndpoints.ETag(i.Version));
    }
}

internal sealed record ReviewPage(IReadOnlyList<ReviewItem> Items, int Total, int Page, int PageSize);
