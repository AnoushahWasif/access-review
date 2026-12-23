using System.Security.Claims;
using AccessReview.Core;
using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using AccessReview.Core.Remediations;
using AccessReview.Web.Auth;
using AccessReview.Web.Campaigns;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Web.Remediations;

/// <summary>
/// The removals that revoke decisions asked for (R1). Admins and Auditors see all of them; a
/// system owner sees their own, filtered in SQL like a reviewer's items (decision 10).
/// </summary>
internal static class RemediationEndpoints
{
    public static RouteGroupBuilder MapRemediationEndpoints(this IEndpointRouteBuilder app)
    {
        var remediations = app.MapGroup("/api/v1/remediations");
        remediations.MapGet("", ListAsync).RequireAuthorization(Policies.SignedIn);
        remediations.MapPost("/{id:guid}/done", DoneAsync).RequireAuthorization(Policies.SignedIn);
        remediations.MapPut("/{id:guid}/owner", ReassignAsync).RequireAuthorization(Policies.Admin);
        return remediations;
    }

    private static async Task<IResult> ListAsync(
        ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db, OrgCalendar calendar,
        Guid? campaignId = null, string? status = null, int? page = null, int? pageSize = null,
        CancellationToken cancellationToken = default)
    {
        var size = pageSize ?? CampaignEndpoints.DefaultPageSize;
        var number = page ?? 1;
        if (size is < 1 or > CampaignEndpoints.MaxPageSize || number < 1
            || status is not (null or Remediation.Open or Remediation.MarkedDone or Remediation.Verified))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["page"] = [$"page from 1, pageSize 1 to {CampaignEndpoints.MaxPageSize}, status open, marked_done or verified."],
            });
        }

        var query = Rows(db);
        var seesAll = principal.HasClaim(AppClaimsFactory.RoleClaim, Roles.Admin)
            || principal.HasClaim(AppClaimsFactory.RoleClaim, Roles.Auditor);
        if (!seesAll)
        {
            var me = Guid.Parse(users.GetUserId(principal)!);
            query = query.Where(r => r.Remediation.OwnerUserId == me);
        }
        if (campaignId is { } campaign)
        {
            query = query.Where(r => r.CampaignId == campaign);
        }
        if (status is not null)
        {
            query = query.Where(r => r.Remediation.Status == status);
        }

        var total = await query.CountAsync(cancellationToken);
        var rows = await query.OrderBy(r => r.Remediation.DueOn).ThenBy(r => r.SystemName).ThenBy(r => r.AccountLogin)
            .ThenBy(r => r.Remediation.Id)
            .Skip((number - 1) * size).Take(size).ToListAsync(cancellationToken);
        var today = calendar.Today;
        return Results.Ok(new RemediationPage(rows.Select(r => RemediationView.From(r, today)).ToList(), total, number, size));
    }

    /// <summary>The owner says the access is gone. Only a later sync can verify it (R2).</summary>
    private static async Task<IResult> DoneAsync(
        Guid id, ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db, AuditLog audit,
        OrgCalendar calendar, CancellationToken cancellationToken)
    {
        var me = Guid.Parse(users.GetUserId(principal)!);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var remediation = (await db.Remediations
            .FromSql($"SELECT * FROM remediations WHERE id = {id} AND owner_user_id = {me} FOR UPDATE")
            .ToListAsync(cancellationToken)).SingleOrDefault();
        if (remediation is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such remediation");
        }
        if (remediation.Status != Remediation.Open)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: remediation.Status == Remediation.Verified ? "Already verified by a sync" : "Already marked done");
        }

        remediation.Status = Remediation.MarkedDone;
        remediation.MarkedDoneAt = calendar.Now;
        await db.SaveChangesAsync(cancellationToken);
        await audit.WriteAsync(me, "remediation.marked_done", "remediation", id, new { }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var row = await Rows(db).SingleAsync(r => r.Remediation.Id == id, cancellationToken);
        return Results.Ok(RemediationView.From(row, calendar.Today));
    }

    /// <summary>
    /// Hands a remediation to another owner (#103): the system had no owner at close time, or the owner
    /// left. Always with a reason, as for reassigning a review item, because moving the work is visible
    /// in the evidence. A sync still verifies the removal whoever owns it.
    /// </summary>
    private static async Task<IResult> ReassignAsync(
        Guid id, ReassignOwnerRequest request, ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db,
        AuditLog audit, OrgCalendar calendar, CancellationToken cancellationToken)
    {
        var reason = request.Reason?.Trim() ?? "";
        var errors = new Dictionary<string, string[]>();
        if (request.OwnerUserId is null)
        {
            errors["ownerUserId"] = ["Choose the new owner."];
        }
        if (reason.Length is 0 or > 2000 || reason.Contains('\0', StringComparison.Ordinal))
        {
            errors["reason"] = ["Give a reason of up to 2000 characters."];
        }
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }
        var to = request.OwnerUserId!.Value;

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var remediation = (await db.Remediations
            .FromSql($"SELECT * FROM remediations WHERE id = {id} FOR UPDATE")
            .ToListAsync(cancellationToken)).SingleOrDefault();
        if (remediation is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such remediation");
        }
        if (remediation.Status == Remediation.Verified)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Already verified by a sync",
                detail: "The access is gone, so there's nothing left to hand over.");
        }
        // Auditors change nothing, so they can't be handed work.
        if (!await db.Users.AnyAsync(u => u.Id == to && u.DisabledAt == null && u.Role != Roles.Auditor, cancellationToken))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["ownerUserId"] = ["The new owner must be an enabled Admin or member."],
            });
        }
        if (remediation.OwnerUserId != to)
        {
            var personUser = await (from i in db.CampaignItems
                                    where i.Id == remediation.CampaignItemId
                                    join p in db.People on i.PersonId equals (Guid?)p.Id
                                    select p.UserId).SingleOrDefaultAsync(cancellationToken);
            if (personUser == to)
            {
                return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                    title: "That user is the person whose access this is",
                    detail: "Someone else has to remove it and say it's done.");
            }

            var from = remediation.OwnerUserId;
            remediation.OwnerUserId = to;
            await db.SaveChangesAsync(cancellationToken);
            await audit.WriteAsync(Guid.Parse(users.GetUserId(principal)!), "remediation.reassigned", "remediation", id,
                new { from, to, reason }, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);

        var row = await Rows(db).SingleAsync(r => r.Remediation.Id == id, cancellationToken);
        return Results.Ok(RemediationView.From(row, calendar.Today));
    }

    private static IQueryable<RemediationRow> Rows(AppDbContext db) =>
        from r in db.Remediations.AsNoTracking()
        join i in db.CampaignItems on r.CampaignItemId equals i.Id
        join c in db.Campaigns on i.CampaignId equals c.Id
        join u in db.Users on r.OwnerUserId equals (Guid?)u.Id into owners
        from u in owners.DefaultIfEmpty()
        select new RemediationRow
        {
            Remediation = r,
            CampaignId = c.Id,
            CampaignName = c.Name,
            SystemName = i.SystemName,
            AccountLogin = i.AccountLogin,
            PersonName = i.PersonDisplayName,
            Entitlement = i.EntitlementKey,
            OwnerEmail = u == null ? null : u.Email,
            OwnerDisabled = u != null && u.DisabledAt != null,
        };
}

// Built with initialisers so EF can filter and sort on its members.
internal sealed class RemediationRow
{
    public required Remediation Remediation { get; init; }
    public required Guid CampaignId { get; init; }
    public required string CampaignName { get; init; }
    public required string SystemName { get; init; }
    public required string AccountLogin { get; init; }
    public string? PersonName { get; init; }
    public required string Entitlement { get; init; }
    public string? OwnerEmail { get; init; }
    public bool OwnerDisabled { get; init; }
}

internal sealed record RemediationView(
    Guid Id, Guid CampaignId, string CampaignName, string SystemName, string AccountLogin, string? PersonName,
    string Entitlement, string Status, Guid? OwnerUserId, string? OwnerEmail, bool NeedsOwner, DateOnly DueOn, bool Overdue,
    DateTimeOffset? MarkedDoneAt, DateTimeOffset? VerifiedAt, int TimesReopened)
{
    public static RemediationView From(RemediationRow row, DateOnly today)
    {
        var r = row.Remediation;
        return new(r.Id, row.CampaignId, row.CampaignName, row.SystemName, row.AccountLogin, row.PersonName, row.Entitlement,
            r.Status, r.OwnerUserId, row.OwnerEmail,
            // Nobody can mark it done: no owner, or one who can't sign in any more (#103).
            r.Status == Remediation.Open && (r.OwnerUserId is null || row.OwnerDisabled),
            r.DueOn, r.Status != Remediation.Verified && today > r.DueOn, r.MarkedDoneAt, r.VerifiedAt, r.TimesReopened);
    }
}

internal sealed record ReassignOwnerRequest(Guid? OwnerUserId, string? Reason);

internal sealed record RemediationPage(IReadOnlyList<RemediationView> Items, int Total, int Page, int PageSize);
