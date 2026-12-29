using System.Text.Json;
using AccessReview.Core.Accounts;
using AccessReview.Core.Approvals;
using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AccessReview.Web.Approvals;

/// <summary>
/// Stops a sensitive action until a second Admin agrees, when App:RequireApproval is on (#3). An action calls
/// it after all its own checks and before its first change; approving runs the same action again from the start.
/// </summary>
internal sealed class ApprovalGate(AppDbContext db, AuditLog audit, TimeProvider time, IOptions<AppSettings> settings)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    public bool Required => settings.Value.RequireApproval;

    /// <summary>
    /// Null when the action may go ahead now. Otherwise the answer to give instead: 202 with the saved request,
    /// or 409. Run inside the action's transaction, holding a lock on whatever the action is about.
    /// </summary>
    public async Task<IResult?> HoldAsync(
        Actor actor, string kind, Guid? campaignId, Guid? targetId, ApprovalDetails details, string? reason,
        CancellationToken cancellationToken)
    {
        if (!Required || actor.IsApproved)
        {
            return null;
        }
        // No exception for the only Admin: disabling the others would then be a way around this.
        if (!await db.Users.AnyAsync(u => u.Id != actor.Id && u.Role == Roles.Admin && u.DisabledAt == null, cancellationToken))
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "This needs a second Admin, and there isn't one",
                detail: "Whoever runs the server can turn App:RequireApproval off while you add another Admin.");
        }

        var now = time.GetUtcNow();
        if (targetId is not null)
        {
            var same = db.Approvals.Where(a => a.Kind == kind && a.CampaignId == campaignId && a.TargetId == targetId
                && a.Status == Approval.Pending);
            await same.Where(a => a.ExpiresAt <= now)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.Status, Approval.Expired), cancellationToken);
            if (await same.AnyAsync(cancellationToken))
            {
                return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                    title: "This is already waiting for another Admin",
                    detail: "See the Approvals page. To ask for something different, withdraw that request first.");
            }
        }

        var approval = new Approval
        {
            Kind = kind,
            CampaignId = campaignId,
            TargetId = targetId,
            Details = JsonSerializer.Serialize(details, JsonSerializerOptions.Web),
            Reason = reason,
            RequestedBy = actor.Id,
            RequestedAt = now,
            ExpiresAt = now + Lifetime,
        };
        db.Approvals.Add(approval);
        await db.SaveChangesAsync(cancellationToken);
        // The email and the reason stay in the row: the log could never erase them (#52).
        await audit.WriteAsync(actor.Id, "approval.requested", "approval", approval.Id,
            new
            {
                kind,
                campaignId,
                subjectId = targetId,
                details.Items,
                details.From,
                details.To,
                details.Role,
                details.Disabled,
            }, cancellationToken);
        return Results.Accepted("/api/v1/approvals", new ApprovalRequested(approval.Id, approval.ExpiresAt));
    }
}

internal sealed record ApprovalRequested(Guid ApprovalId, DateTimeOffset ExpiresAt);
