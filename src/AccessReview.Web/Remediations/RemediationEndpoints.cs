using System.Security.Claims;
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
        return remediations;
    }

    private static async Task<IResult> ListAsync(
        ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db, TimeProvider time,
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
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        return Results.Ok(new RemediationPage(rows.Select(r => RemediationView.From(r, today)).ToList(), total, number, size));
    }

    /// <summary>The owner says the access is gone. Only a later sync can verify it (R2).</summary>
    private static async Task<IResult> DoneAsync(
        Guid id, ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db, AuditLog audit,
        TimeProvider time, CancellationToken cancellationToken)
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
        remediation.MarkedDoneAt = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        await audit.WriteAsync(me, "remediation.marked_done", "remediation", id, new { }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var row = await Rows(db).SingleAsync(r => r.Remediation.Id == id, cancellationToken);
        return Results.Ok(RemediationView.From(row, DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime)));
    }

    private static IQueryable<RemediationRow> Rows(AppDbContext db) =>
        from r in db.Remediations.AsNoTracking()
        join i in db.CampaignItems on r.CampaignItemId equals i.Id
        join c in db.Campaigns on i.CampaignId equals c.Id
        select new RemediationRow
        {
            Remediation = r,
            CampaignId = c.Id,
            CampaignName = c.Name,
            SystemName = i.SystemName,
            AccountLogin = i.AccountLogin,
            PersonName = i.PersonDisplayName,
            Entitlement = i.EntitlementKey,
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
}

internal sealed record RemediationView(
    Guid Id, Guid CampaignId, string CampaignName, string SystemName, string AccountLogin, string? PersonName,
    string Entitlement, string Status, Guid? OwnerUserId, DateOnly DueOn, bool Overdue, DateTimeOffset? MarkedDoneAt,
    DateTimeOffset? VerifiedAt, int TimesReopened)
{
    public static RemediationView From(RemediationRow row, DateOnly today)
    {
        var r = row.Remediation;
        return new(r.Id, row.CampaignId, row.CampaignName, row.SystemName, row.AccountLogin, row.PersonName, row.Entitlement,
            r.Status, r.OwnerUserId, r.DueOn, r.Status != Remediation.Verified && today > r.DueOn, r.MarkedDoneAt,
            r.VerifiedAt, r.TimesReopened);
    }
}

internal sealed record RemediationPage(IReadOnlyList<RemediationView> Items, int Total, int Page, int PageSize);
