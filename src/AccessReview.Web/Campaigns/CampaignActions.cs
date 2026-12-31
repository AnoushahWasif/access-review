using AccessReview.Core;
using AccessReview.Core.Accounts;
using AccessReview.Core.Approvals;
using AccessReview.Core.Audit;
using AccessReview.Core.Campaigns;
using AccessReview.Core.Database;
using AccessReview.Core.Remediations;
using AccessReview.Web.Approvals;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Web.Campaigns;

/// <summary>
/// The campaign changes an Admin can make while people review. Each runs inside the caller's transaction,
/// which commits only if the result is a success.
/// </summary>
internal sealed class CampaignActions(AppDbContext db, AuditLog audit, OrgCalendar calendar, ApprovalGate approvals)
{
    /// <summary>A revoke's remediation is due this many days after close (C5).</summary>
    public const int RemediationDays = 14;

    /// <summary>
    /// Ends the review (C5). Open items become "not reviewed", never kept, and each revoke becomes a
    /// remediation for the system owner. Everything happens before the status flips, because the
    /// closed-campaign trigger refuses any item change after it (decision 8).
    /// </summary>
    public async Task<IResult> CloseAsync(Guid id, string? reason, Actor admin, CancellationToken cancellationToken)
    {
        // FOR UPDATE waits for decisions holding FOR SHARE, and makes a second close wait and then see "closed".
        var campaign = (await db.Campaigns.FromSql($"SELECT * FROM campaigns WHERE id = {id} FOR UPDATE")
            .ToListAsync(cancellationToken)).SingleOrDefault();
        if (campaign is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such campaign");
        }
        if (campaign.Status != Campaign.Active)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: campaign.Status == Campaign.Closed ? "The campaign is already closed" : "Only an active campaign can be closed");
        }
        var open = await db.CampaignItems.CountAsync(i => i.CampaignId == id && i.Decision == null, cancellationToken);
        if (open > 0 && reason is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "Closing with open items needs a reason",
                extensions: new Dictionary<string, object?> { ["openItems"] = open });
        }

        // A login linked to its person after the items were handed out (#91). The self-review trigger refuses
        // any change to such an item, so closing over it would fail.
        var own = await (
            from i in db.CampaignItems
            join p in db.People on i.PersonId equals (Guid?)p.Id
            where i.CampaignId == id && i.Decision == null && p.UserId == i.ReviewerUserId
            select i.Id).CountAsync(cancellationToken);
        if (own > 0)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "Some open items are about their reviewer's own access",
                detail: "Reassign them to someone else, then close.",
                extensions: new Dictionary<string, object?> { ["items"] = own });
        }

        // A finished review has nothing to hide; closing over open items ends it before anyone looked at them.
        if (open > 0 && await approvals.HoldAsync(
            admin, Approval.CampaignClose, id, id, new ApprovalDetails(Items: open), reason, cancellationToken) is { } held)
        {
            return held;
        }

        var now = calendar.Now;
        await db.CampaignItems.Where(i => i.CampaignId == id && i.Decision == null)
            .ExecuteUpdateAsync(u => u.SetProperty(i => i.Decision, CampaignItem.NotReviewed).SetProperty(i => i.DecidedAt, (DateTimeOffset?)now),
                cancellationToken);
        // The owner as it is now: whoever owns the system at close does the removal.
        var revokes = await (
            from i in db.CampaignItems
            join g in db.Grants on i.GrantId equals g.Id
            join a in db.Accounts on g.AccountId equals a.Id
            join s in db.Systems on a.SystemId equals s.Id
            where i.CampaignId == id && i.Decision == CampaignItem.Revoke
            select new { i.Id, i.GrantId, s.OwnerUserId })
            .ToListAsync(cancellationToken);
        var dueOn = calendar.DateOf(now).AddDays(RemediationDays);
        db.Remediations.AddRange(revokes.Select(r => new Remediation
        {
            CampaignItemId = r.Id,
            GrantId = r.GrantId,
            OwnerUserId = r.OwnerUserId,
            DueOn = dueOn,
        }));
        await db.SaveChangesAsync(cancellationToken);
        await audit.WriteAsync(admin.Id, "campaign.closed", "campaign", id,
            admin.AuditData(new { notReviewed = open, remediations = revokes.Count, reason }), cancellationToken);

        campaign.Status = Campaign.Closed;
        campaign.ClosedAt = now;
        campaign.ClosedBy = admin.Id;
        campaign.CloseReason = reason;
        await db.SaveChangesAsync(cancellationToken);

        var items = await db.CampaignItems.CountAsync(i => i.CampaignId == id, cancellationToken);
        return Results.Ok(new CampaignClosed(CampaignEndpoints.Summary(campaign, (items, items)), open, revokes.Count));
    }

    /// <summary>
    /// Moves one item to another reviewer (C3). Always with a reason, because an Admin handing their
    /// own items to a friendly reviewer has to be visible (threat model).
    /// </summary>
    /// <param name="expected">Who had the item when an approved move was asked for.</param>
    public async Task<IResult> ReassignAsync(
        Guid id, Guid itemId, Guid to, string reason, Actor admin, CancellationToken cancellationToken, Guid? expected = null)
    {
        // Campaign, then item: the order decisions and closing use too.
        var campaign = (await db.Campaigns.FromSql($"SELECT * FROM campaigns WHERE id = {id} FOR SHARE")
            .AsNoTracking().ToListAsync(cancellationToken)).SingleOrDefault();
        var item = campaign is null ? null : (await db.CampaignItems
            .FromSql($"SELECT *, xmin FROM campaign_items WHERE id = {itemId} AND campaign_id = {id} FOR UPDATE")
            .ToListAsync(cancellationToken)).SingleOrDefault();
        if (campaign is null || item is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such item in this campaign");
        }
        if (campaign.Status == Campaign.Closed)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "The campaign is closed");
        }
        if (!await CanReviewAsync(to, cancellationToken))
        {
            return NotAReviewer();
        }
        if (expected is not null && item.ReviewerUserId != expected)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "The item has moved to someone else since this was asked for");
        }
        if (item.ReviewerUserId == to)
        {
            return Results.Ok(ItemView.From(item));
        }
        if (item.PersonId is { } personId && await db.People.AnyAsync(p => p.Id == personId && p.UserId == to, cancellationToken))
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "That user is the person whose access this is");
        }
        if (!await HasKnownPersonAsync(to, cancellationToken))
        {
            return UnknownPerson();
        }

        var from = item.ReviewerUserId;
        if (await approvals.HoldAsync(
            admin, Approval.ItemReassign, id, itemId, new ApprovalDetails(Items: 1, From: from, To: to), reason, cancellationToken) is { } held)
        {
            return held;
        }

        item.ReviewerUserId = to;
        await db.SaveChangesAsync(cancellationToken);
        await audit.WriteAsync(admin.Id, "campaign_item.reassigned", "campaign_item", item.Id,
            admin.AuditData(new { campaignId = id, from, to, reason }), cancellationToken);
        return Results.Ok(ItemView.From(item));
    }

    /// <summary>
    /// Moves every open item of one reviewer to another, all or nothing (C3, #102). Decided items stay with
    /// whoever decided them. Each item gets its own audit event, as if it had been moved alone.
    /// </summary>
    public async Task<IResult> ReassignAllAsync(
        Guid id, Guid from, Guid to, string reason, Actor admin, CancellationToken cancellationToken)
    {
        // Campaign, then items by id: the same lock order as decisions and closing.
        var campaign = (await db.Campaigns.FromSql($"SELECT * FROM campaigns WHERE id = {id} FOR SHARE")
            .AsNoTracking().ToListAsync(cancellationToken)).SingleOrDefault();
        if (campaign is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such campaign");
        }
        if (campaign.Status == Campaign.Closed)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "The campaign is closed");
        }
        if (!await CanReviewAsync(to, cancellationToken))
        {
            return NotAReviewer();
        }
        if (!await HasKnownPersonAsync(to, cancellationToken))
        {
            return UnknownPerson();
        }
        var items = await db.CampaignItems
            .FromSql($"SELECT *, xmin FROM campaign_items WHERE campaign_id = {id} AND reviewer_user_id = {from} AND decision IS NULL ORDER BY id FOR UPDATE")
            .AsNoTracking().ToListAsync(cancellationToken);
        var toPeople = await db.People.Where(p => p.UserId == to).Select(p => p.Id).ToListAsync(cancellationToken);
        var own = items.Count(i => i.PersonId is { } person && toPeople.Contains(person));
        if (own > 0)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: $"Nothing was moved: {own} of these items {(own == 1 ? "is" : "are")} about the new reviewer's own access",
                detail: "Give those to someone else first, or choose another reviewer.",
                extensions: new Dictionary<string, object?> { ["ownItems"] = own });
        }

        var ids = items.Select(i => i.Id).ToList();
        if (ids.Count > 0 && await approvals.HoldAsync(
            admin, Approval.ReviewerReassign, id, from, new ApprovalDetails(Items: ids.Count, From: from, To: to), reason, cancellationToken) is { } held)
        {
            return held;
        }
        await db.CampaignItems.Where(i => ids.Contains(i.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(i => i.ReviewerUserId, to), cancellationToken);
        foreach (var item in ids)
        {
            var written = await audit.WriteAsync(admin.Id, "campaign_item.reassigned", "campaign_item", item,
                admin.AuditData(new { campaignId = id, from, to, reason, bulk = true }), cancellationToken);
            // Each write scans everything tracked, so hundreds of finished events would slow the later ones down.
            db.Entry(written).State = EntityState.Detached;
        }
        return Results.Ok(new Reassigned(ids.Count));
    }

    // Auditors change nothing, so they can't be handed decisions.
    private Task<bool> CanReviewAsync(Guid user, CancellationToken cancellationToken) =>
        db.Users.AnyAsync(u => u.Id == user && u.DisabledAt == null && u.Role != Roles.Auditor, cancellationToken);

    /// <summary>
    /// Logins linked to a person, or marked as having no HR record. For any other, nothing can tell that a
    /// grant is their own, so they can't be given items to review (SR6, #91).
    /// </summary>
    internal static IQueryable<AppUser> WithKnownPerson(AppDbContext db) =>
        db.Users.Where(u => u.NoPerson || db.People.Any(p => p.UserId == u.Id));

    private Task<bool> HasKnownPersonAsync(Guid user, CancellationToken cancellationToken) =>
        WithKnownPerson(db).AnyAsync(u => u.Id == user, cancellationToken);

    private static IResult UnknownPerson() => Results.Problem(statusCode: StatusCodes.Status409Conflict,
        title: "The new reviewer isn't linked to an HR record",
        detail: "Link them on the Users page or mark them as having none, or choose someone else.");

    private static IResult NotAReviewer() => Results.ValidationProblem(new Dictionary<string, string[]>
    {
        ["reviewerUserId"] = ["The new reviewer must be an enabled Admin or member."],
    });
}
