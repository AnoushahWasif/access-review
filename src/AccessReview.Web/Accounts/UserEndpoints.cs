using System.Security.Claims;
using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using AccessReview.Web.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Web.Accounts;

/// <summary>
/// Admin user management (SR7, threat E2). There's no separate "last admin" check because it
/// can't be reached: every change is made by an admin who is still active when the change runs,
/// never to themselves, and changes run one at a time, so another active admin always remains.
/// </summary>
internal static class UserEndpoints
{
    public static RouteGroupBuilder MapUserEndpoints(this IEndpointRouteBuilder app)
    {
        var users = app.MapGroup("/api/v1/users").RequireAuthorization(Policies.Admin);
        users.MapGet("", ListAsync);
        users.MapPatch("/{id:guid}", ChangeAsync);
        users.MapPost("/{id:guid}/totp-reset", ResetTotpAsync);
        return users;
    }

    private static async Task<IResult> ListAsync(AppDbContext db, CancellationToken cancellationToken) =>
        Results.Ok(await db.Users.AsNoTracking()
            .OrderBy(u => u.NormalizedEmail)
            .Select(u => new UserView(u.Id, u.Email!, u.Role, u.TwoFactorEnabled, u.DisabledAt, u.CreatedAt))
            .ToListAsync(cancellationToken));

    private static async Task<IResult> ChangeAsync(
        Guid id, ChangeUserRequest request, ClaimsPrincipal principal, AppDbContext db, UserManager<AppUser> users,
        TimeProvider time, AuditLog audit, CancellationToken cancellationToken)
    {
        if ((request.Role is null && request.Disabled is null)
            || (request.Role is not null && !Roles.All.Contains(request.Role)))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["role"] = ["Send a role (admin, auditor or member), disabled (true or false), or both."],
            });
        }
        var actorId = Guid.Parse(users.GetUserId(principal)!);
        if (id == actorId)
        {
            return Conflict("You can't change your own role or disable your own account",
                "Ask another admin. This is what keeps at least one admin able to sign in.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await LockAndCheckActorAsync(db, actorId, cancellationToken) is { } refused)
        {
            return refused;
        }

        var user = await users.FindByIdAsync(id.ToString());
        if (user is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such user");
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
            return Results.Ok(View(user));
        }
        if (role == Roles.Admin && user.Role != Roles.Admin && !user.TwoFactorEnabled)
        {
            return Conflict("This user needs an authenticator app before they can be an admin",
                "Admins can't sign in without TOTP, so promoting them now would lock them out.");
        }

        var (oldRole, wasDisabled) = (user.Role, user.DisabledAt is not null);
        user.Role = role;
        user.DisabledAt = disabledAt;
        // A new stamp fails their session's next stamp check, so the change reaches an existing
        // session within a minute instead of at its 8-hour expiry.
        var updated = await users.UpdateSecurityStampAsync(user);
        if (!updated.Succeeded)
        {
            return Conflict("The user changed while you were editing", "Reload and try again.");
        }

        // Last before commit: the audit lock is held from here until the commit.
        if (role != oldRole)
        {
            await audit.WriteAsync(actorId, "user.role_changed", "user", user.Id,
                new { From = oldRole, To = role }, cancellationToken);
        }
        if ((disabledAt is not null) != wasDisabled)
        {
            await audit.WriteAsync(actorId, disabledAt is null ? "user.enabled" : "user.disabled", "user", user.Id,
                null, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return Results.Ok(View(user));
    }

    /// <summary>
    /// For a user who lost their authenticator (#184). Their sessions end, they can't use the
    /// old app or recovery codes again, and the link lets them enrol a new app with their password.
    /// </summary>
    private static async Task<IResult> ResetTotpAsync(
        Guid id, ClaimsPrincipal principal, AppDbContext db, UserManager<AppUser> users, TotpResetService resets,
        CancellationToken cancellationToken)
    {
        var actorId = Guid.Parse(users.GetUserId(principal)!);
        if (id == actorId)
        {
            return Conflict("You can't reset your own authenticator",
                "Ask another admin. If no admin can sign in, run reset-totp on the server.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await LockAndCheckActorAsync(db, actorId, cancellationToken) is { } refused)
        {
            return refused;
        }
        var user = await users.FindByIdAsync(id.ToString());
        if (user is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such user");
        }

        var issued = await resets.ResetAsync(user, actorId, cancellationToken);
        if (issued is null)
        {
            return Conflict("The user changed while you were resetting them", "Reload and try again.");
        }
        await transaction.CommitAsync(cancellationToken);
        // Shown once, like an invitation: only the token's hash is kept.
        return Results.Ok(new InvitationLink(issued.Link, issued.ExpiresAt));
    }

    /// <summary>Takes the user-changes lock, then refuses an actor who is no longer an active admin.</summary>
    private static async Task<IResult?> LockAndCheckActorAsync(
        AppDbContext db, Guid actorId, CancellationToken cancellationToken)
    {
        // Two admins disabling each other at the same moment would otherwise both succeed.
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(7301946207215315)", cancellationToken);

        // The session's role claim can be up to a minute old; the database says what's true now.
        var actor = await db.Users.AsNoTracking().SingleAsync(u => u.Id == actorId, cancellationToken);
        return actor is { Role: Roles.Admin, DisabledAt: null }
            ? null
            : Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "You're no longer an active admin");
    }

    private static UserView View(AppUser u) => new(u.Id, u.Email!, u.Role, u.TwoFactorEnabled, u.DisabledAt, u.CreatedAt);

    private static IResult Conflict(string title, string detail) =>
        Results.Problem(statusCode: StatusCodes.Status409Conflict, title: title, detail: detail);
}

internal sealed record UserView(
    Guid Id, string Email, string Role, bool TotpEnabled, DateTimeOffset? DisabledAt, DateTimeOffset CreatedAt);

internal sealed record ChangeUserRequest(string? Role, bool? Disabled);
