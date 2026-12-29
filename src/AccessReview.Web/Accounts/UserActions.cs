using AccessReview.Core.Accounts;
using AccessReview.Core.Approvals;
using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using AccessReview.Web.Approvals;
using Microsoft.AspNetCore.Identity;

namespace AccessReview.Web.Accounts;

/// <summary>
/// Inviting users and changing their role or disabling them. Each runs inside the caller's transaction, which
/// commits only if the result is a success. Without approval here too, an Admin could make a second
/// account and approve their own requests with it.
/// </summary>
internal sealed class UserActions(
    AppDbContext db, UserManager<AppUser> users, InvitationService invitations, TimeProvider time, AuditLog audit,
    ApprovalGate approvals)
{
    public async Task<IResult> InviteAsync(string email, string role, Actor actor, CancellationToken cancellationToken)
    {
        if (await users.FindByEmailAsync(email) is not null)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "That email already has an account");
        }
        if (role != Roles.Member && await approvals.HoldAsync(actor, Approval.UserInvite, null, null,
            new ApprovalDetails(Email: email, Role: role), reason: null, cancellationToken) is { } held)
        {
            return held;
        }
        var issued = await invitations.IssueAsync(email, role, actor, InvitationService.InvitationLifetime, cancellationToken);
        // Shown once: only the token's hash is kept.
        return Results.Created((string?)null, new InvitationLink(issued.Link, issued.ExpiresAt));
    }

    /// <param name="expected">What the user was when an approved change was asked for.</param>
    public async Task<IResult> ChangeAsync(
        Guid id, ChangeUserRequest request, Actor actor, CancellationToken cancellationToken,
        (string Role, bool Disabled)? expected = null)
    {
        if (await UserEndpoints.LockAndCheckActorAsync(db, actor.Id, cancellationToken) is { } refused)
        {
            return refused;
        }

        var user = await users.FindByIdAsync(id.ToString());
        if (user is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such user");
        }

        if (expected is { } then && (then.Role != user.Role || then.Disabled != (user.DisabledAt is not null)))
        {
            return UserEndpoints.Conflict("The user has changed since this was asked for", "Reject this request and ask again.");
        }

        var role = request.Role ?? user.Role;
        var disabledAt = request.Disabled switch
        {
            true => user.DisabledAt ?? time.GetUtcNow(),
            false => null,
            null => user.DisabledAt,
        };
        if (role == user.Role && disabledAt == user.DisabledAt)
        {
            return Results.Ok(await UserEndpoints.ViewAsync(db, id, cancellationToken));
        }
        if (role == Roles.Admin && user.Role != Roles.Admin && !user.TwoFactorEnabled)
        {
            return UserEndpoints.Conflict("This user needs an authenticator app before they can be an admin",
                "Admins can't sign in without TOTP, so promoting them now would lock them out.");
        }

        var (oldRole, wasDisabled) = (user.Role, user.DisabledAt is not null);
        // Taking access away stays immediate, so one Admin can still shut out a stolen account.
        if (Reach(role, disabledAt is not null) > Reach(oldRole, wasDisabled) && role != Roles.Member
            && await approvals.HoldAsync(actor, Approval.UserChange, null, id,
                new ApprovalDetails(Role: request.Role, Disabled: request.Disabled, FromRole: oldRole, FromDisabled: wasDisabled),
                reason: null, cancellationToken) is { } held)
        {
            return held;
        }

        user.Role = role;
        user.DisabledAt = disabledAt;
        // A new stamp fails their session's next stamp check, so the change reaches an existing
        // session within a minute instead of at its 8-hour expiry.
        var updated = await users.UpdateSecurityStampAsync(user);
        if (!updated.Succeeded)
        {
            return UserEndpoints.Conflict("The user changed while you were editing", "Reload and try again.");
        }

        // Last before commit: the audit lock is held from here until the commit.
        if (role != oldRole)
        {
            await audit.WriteAsync(actor.Id, "user.role_changed", "user", user.Id,
                actor.AuditData(new { From = oldRole, To = role }), cancellationToken);
        }
        if ((disabledAt is not null) != wasDisabled)
        {
            await audit.WriteAsync(actor.Id, disabledAt is null ? "user.enabled" : "user.disabled", "user", user.Id,
                actor.AuditData(null), cancellationToken);
        }
        return Results.Ok(await UserEndpoints.ViewAsync(db, id, cancellationToken));
    }

    /// <summary>How much someone can see and do: nothing while disabled, and an Admin most of all.</summary>
    private static int Reach(string role, bool disabled) => disabled ? 0 : role switch
    {
        Roles.Admin => 3,
        Roles.Auditor => 2,
        _ => 1,
    };
}
