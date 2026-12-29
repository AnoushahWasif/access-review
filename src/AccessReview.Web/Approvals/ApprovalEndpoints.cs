using System.Security.Claims;
using System.Text.Json;
using AccessReview.Core.Accounts;
using AccessReview.Core.Approvals;
using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using AccessReview.Web.Accounts;
using AccessReview.Web.Auth;
using AccessReview.Web.Campaigns;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Web.Approvals;

internal static class ApprovalEndpoints
{
    /// <summary>How many settled requests the list goes back.</summary>
    public const int SettledShown = 50;

    public static RouteGroupBuilder MapApprovalEndpoints(this IEndpointRouteBuilder app)
    {
        var approvals = app.MapGroup("/api/v1/approvals");
        approvals.MapGet("", ListAsync).RequireAuthorization(Policies.AdminOrAuditor);
        approvals.MapPost("/{id:guid}/approve", ApproveAsync).RequireAuthorization(Policies.Admin);
        approvals.MapPost("/{id:guid}/reject", RejectAsync).RequireAuthorization(Policies.Admin);
        return approvals;
    }

    /// <summary>Everything still waiting, oldest first, then the latest settled ones.</summary>
    private static async Task<IResult> ListAsync(
        AppDbContext db, ApprovalGate gate, TimeProvider time, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var waiting = await db.Approvals.AsNoTracking()
            .Where(a => a.Status == Approval.Pending && a.ExpiresAt > now)
            .OrderBy(a => a.RequestedAt).ThenBy(a => a.Id).ToListAsync(cancellationToken);
        var settled = await db.Approvals.AsNoTracking()
            .Where(a => a.Status != Approval.Pending || a.ExpiresAt <= now)
            .OrderByDescending(a => a.DecidedAt ?? a.ExpiresAt).ThenBy(a => a.Id).Take(SettledShown).ToListAsync(cancellationToken);

        var all = waiting.Concat(settled)
            .Select(a => (Row: a, Details: JsonSerializer.Deserialize<ApprovalDetails>(a.Details, JsonSerializerOptions.Web)!)).ToList();
        var userIds = all.SelectMany(a => new[]
            {
                a.Row.RequestedBy, a.Row.DecidedBy, a.Details.From, a.Details.To,
                a.Row.Kind == Approval.UserChange ? a.Row.TargetId : null,
            }).OfType<Guid>().Distinct().ToList();
        var emails = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.Email, cancellationToken);
        var campaignIds = all.Select(a => a.Row.CampaignId).OfType<Guid>().Distinct().ToList();
        var campaigns = await db.Campaigns.AsNoTracking().Where(c => campaignIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.Name, cancellationToken);
        var itemIds = all.Where(a => a.Row.Kind == Approval.ItemReassign).Select(a => a.Row.TargetId).OfType<Guid>().ToList();
        var items = await db.CampaignItems.AsNoTracking().Where(i => itemIds.Contains(i.Id))
            .Select(i => new { i.Id, View = new ApprovalItem(i.SystemName, i.AccountLogin, i.EntitlementDisplayName, i.PersonDisplayName) })
            .ToDictionaryAsync(i => i.Id, i => i.View, cancellationToken);

        return Results.Ok(new ApprovalList(gate.Required, all.Select(a =>
        {
            var (row, details) = a;
            return new ApprovalView(
                row.Id, row.Kind, row.Status == Approval.Pending && row.ExpiresAt <= now ? Approval.Expired : row.Status,
                row.RequestedBy, Email(row.RequestedBy), row.RequestedAt, row.ExpiresAt, Email(row.DecidedBy), row.DecidedAt, row.Reason,
                row.CampaignId, row.CampaignId is { } c ? campaigns.GetValueOrDefault(c) : null,
                row.TargetId is { } t ? items.GetValueOrDefault(t) : null,
                details.Items, Email(details.From), Email(details.To),
                details.Email ?? (row.Kind == Approval.UserChange ? Email(row.TargetId) : null),
                details.Role, details.FromRole, details.Disabled);
        }).ToList()));

        string? Email(Guid? id) => id is { } known ? emails.GetValueOrDefault(known) : null;
    }

    /// <summary>
    /// Runs the action that was asked for, with every check it had the first time, as the Admin who asked. If it
    /// can't go ahead any more, nothing changes and the request stays open to be rejected or withdrawn.
    /// </summary>
    private static async Task<IResult> ApproveAsync(
        Guid id, ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db, AuditLog audit, TimeProvider time,
        CampaignActions campaigns, UserActions accounts, CancellationToken cancellationToken)
    {
        var me = Guid.Parse(users.GetUserId(principal)!);
        return await db.CommitIfDoneAsync(async () =>
        {
            var (approval, problem) = await OpenAsync(id, me, db, time, cancellationToken);
            if (approval is null)
            {
                return problem!;
            }
            if (approval.RequestedBy == me)
            {
                return Conflict("You asked for this, so another Admin has to approve it");
            }
            if (!await db.Users.AnyAsync(
                u => u.Id == approval.RequestedBy && u.Role == Roles.Admin && u.DisabledAt == null, cancellationToken))
            {
                return Conflict("Whoever asked for this is no longer an active Admin", "Reject it, and ask for it yourself if it's still needed.");
            }

            var result = await RunAsync(approval, new Actor(approval.RequestedBy, approval.Id, me), campaigns, accounts, cancellationToken);
            if (!result.Succeeded())
            {
                return result;
            }
            // Written after the action's own events: taking the audit lock before its row locks could deadlock with a decision.
            await SettleAsync(approval, Approval.Approved, me, db, audit, time, cancellationToken);
            // The approver gets an invitation's link, so whoever asked for the account isn't also handed the way in.
            return Results.Ok(new ApprovalDone(Approval.Approved, (result as IValueHttpResult)?.Value as InvitationLink));
        }, cancellationToken);
    }

    /// <summary>Rejects someone else's request, or withdraws your own.</summary>
    private static async Task<IResult> RejectAsync(
        Guid id, ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db, AuditLog audit, TimeProvider time,
        CancellationToken cancellationToken)
    {
        var me = Guid.Parse(users.GetUserId(principal)!);
        return await db.CommitIfDoneAsync(async () =>
        {
            var (approval, problem) = await OpenAsync(id, me, db, time, cancellationToken);
            if (approval is null)
            {
                return problem!;
            }
            var status = approval.RequestedBy == me ? Approval.Withdrawn : Approval.Rejected;
            await SettleAsync(approval, status, me, db, audit, time, cancellationToken);
            return Results.Ok(new ApprovalDone(status, null));
        }, cancellationToken);
    }

    /// <summary>The request, locked and still open, or why not. Also checks the caller is an Admin right now.</summary>
    private static async Task<(Approval? Approval, IResult? Problem)> OpenAsync(
        Guid id, Guid me, AppDbContext db, TimeProvider time, CancellationToken cancellationToken)
    {
        // The user-changes lock is first, so neither Admin can be disabled or demoted halfway through.
        if (await UserEndpoints.LockAndCheckActorAsync(db, me, cancellationToken) is { } refused)
        {
            return (null, refused);
        }
        var approval = (await db.Approvals.FromSql($"SELECT * FROM approvals WHERE id = {id} FOR UPDATE")
            .ToListAsync(cancellationToken)).SingleOrDefault();
        if (approval is null)
        {
            return (null, Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such request"));
        }
        if (approval.Status != Approval.Pending)
        {
            return (null, Conflict($"This request was already {approval.Status}"));
        }
        if (approval.ExpiresAt <= time.GetUtcNow())
        {
            return (null, Conflict("This request has expired", "Ask for it again if it's still needed."));
        }
        return (approval, null);
    }

    private static Task<IResult> RunAsync(
        Approval approval, Actor actor, CampaignActions campaigns, UserActions accounts, CancellationToken cancellationToken)
    {
        var details = JsonSerializer.Deserialize<ApprovalDetails>(approval.Details, JsonSerializerOptions.Web)!;
        return approval.Kind switch
        {
            Approval.CampaignClose =>
                campaigns.CloseAsync(approval.CampaignId!.Value, approval.Reason, actor, cancellationToken),
            Approval.ItemReassign => campaigns.ReassignAsync(
                approval.CampaignId!.Value, approval.TargetId!.Value, details.To!.Value, approval.Reason!, actor, cancellationToken,
                expected: details.From),
            Approval.ReviewerReassign => campaigns.ReassignAllAsync(
                approval.CampaignId!.Value, details.From!.Value, details.To!.Value, approval.Reason!, actor, cancellationToken),
            Approval.UserInvite => accounts.InviteAsync(details.Email!, details.Role!, actor, cancellationToken),
            Approval.UserChange => accounts.ChangeAsync(
                approval.TargetId!.Value, new ChangeUserRequest(details.Role, details.Disabled), actor, cancellationToken,
                expected: (details.FromRole!, details.FromDisabled!.Value)),
            _ => throw new InvalidOperationException($"Unknown approval kind '{approval.Kind}'."),
        };
    }

    private static async Task SettleAsync(
        Approval approval, string status, Guid me, AppDbContext db, AuditLog audit, TimeProvider time, CancellationToken cancellationToken)
    {
        approval.Status = status;
        approval.DecidedBy = me;
        approval.DecidedAt = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        await audit.WriteAsync(me, $"approval.{status}", "approval", approval.Id,
            new { approval.Kind, approval.CampaignId, subjectId = approval.TargetId, approval.RequestedBy }, cancellationToken);
    }

    private static IResult Conflict(string title, string? detail = null) =>
        Results.Problem(statusCode: StatusCodes.Status409Conflict, title: title, detail: detail);
}

/// <param name="Required">Whether App:RequireApproval is on. Older requests can still be settled when it's off.</param>
internal sealed record ApprovalList(bool Required, IReadOnlyList<ApprovalView> Requests);

/// <param name="Email">Who would be invited or changed.</param>
internal sealed record ApprovalView(
    Guid Id, string Kind, string Status, Guid RequestedBy, string? RequestedByEmail, DateTimeOffset RequestedAt,
    DateTimeOffset ExpiresAt, string? DecidedByEmail, DateTimeOffset? DecidedAt, string? Reason, Guid? CampaignId,
    string? CampaignName, ApprovalItem? Item, int? Items, string? FromEmail, string? ToEmail, string? Email, string? Role,
    string? FromRole, bool? Disabled);

internal sealed record ApprovalItem(string SystemName, string AccountLogin, string EntitlementName, string? PersonName);

/// <param name="Invitation">Set once, when what was approved was an invitation.</param>
internal sealed record ApprovalDone(string Status, InvitationLink? Invitation);
