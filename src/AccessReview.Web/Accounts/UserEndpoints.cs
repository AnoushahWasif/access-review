using System.Security.Claims;
using AccessReview.Core.Accounts;
using AccessReview.Core.Approvals;
using AccessReview.Core.Audit;
using AccessReview.Core.Campaigns;
using AccessReview.Core.Database;
using AccessReview.Core.People;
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
        users.MapPut("/{id:guid}/person", SetPersonAsync);
        users.MapPost("/{id:guid}/sso-unlink", UnlinkSsoAsync);
        return users;
    }

    private static async Task<IResult> ListAsync(AppDbContext db, CancellationToken cancellationToken) =>
        Results.Ok(await Views(db, db.Users.OrderBy(u => u.NormalizedEmail)).ToListAsync(cancellationToken));

    private static async Task<IResult> ChangeAsync(
        Guid id, ChangeUserRequest request, ClaimsPrincipal principal, AppDbContext db, UserManager<AppUser> users,
        UserActions actions, CancellationToken cancellationToken)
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

        return await db.CommitIfDoneAsync(() => actions.ChangeAsync(id, request, new Actor(actorId), cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Says who a login belongs to in the HR data, for one whose email isn't there (#91). Until that's known,
    /// nothing can tell that a grant is the reviewer's own (SR6). <c>{"employeeId": "E100"}</c> links;
    /// <c>{"noPerson": true}</c> says there's no HR record, and stops email matching from linking one.
    /// </summary>
    private static async Task<IResult> SetPersonAsync(
        Guid id, SetPersonRequest request, ClaimsPrincipal principal, AppDbContext db, UserManager<AppUser> users,
        AuditLog audit, CancellationToken cancellationToken)
    {
        var employeeId = request.EmployeeId?.Trim() ?? "";
        var none = request.NoPerson == true;
        if (none == (employeeId.Length > 0) || employeeId.Contains('\0', StringComparison.Ordinal))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["employeeId"] = ["Send the person's employeeId, or noPerson: true if they have no HR record."],
            });
        }
        var actorId = Guid.Parse(users.GetUserId(principal)!);
        if (id == actorId)
        {
            return Conflict("You can't say whose login your own is",
                "Ask another admin. Otherwise you could link yourself to someone else and review your own access.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await LockAndCheckActorAsync(db, actorId, cancellationToken) is { } refused)
        {
            return refused;
        }
        await new PersonUsers(db).LockAsync(cancellationToken);
        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == id, cancellationToken);
        if (user is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such user");
        }
        var before = await db.People.SingleOrDefaultAsync(p => p.UserId == id, cancellationToken);
        var after = none ? null : await db.People.SingleOrDefaultAsync(p => p.EmployeeId == employeeId, cancellationToken);
        if (!none && after is null)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["employeeId"] = ["Nobody in the HR data has that employee ID."],
            });
        }
        if (after?.UserId is { } holder && holder != id)
        {
            return Conflict("That person already has another login",
                "A person has one login here. Mark the other login as having no HR record first, if that link is wrong.");
        }

        if (before?.Id != after?.Id || user.NoPerson != none)
        {
            if (before is not null && before.Id != after?.Id)
            {
                // On its own first: user_id is unique, so the login has to be free before it moves.
                before.UserId = null;
                await db.SaveChangesAsync(cancellationToken);
            }
            after?.UserId = id;
            user.NoPerson = none;
            await db.SaveChangesAsync(cancellationToken);
            await audit.WriteAsync(actorId, none ? "user.no_person" : "user.person_linked", "user", id,
                new { personId = after?.Id, previousPersonId = before?.Id }, cancellationToken);
        }
        // Handed out before anyone knew: the reviewer can't decide these, so an Admin has to reassign them.
        var own = after is null ? 0 : await (
            from i in db.CampaignItems
            join c in db.Campaigns on i.CampaignId equals c.Id
            where c.Status != Campaign.Closed && i.PersonId == after.Id && i.ReviewerUserId == id && i.Decision == null
            select i.Id).CountAsync(cancellationToken);
        var view = await ViewAsync(db, id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Ok(new PersonSet(view, own));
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

    /// <summary>
    /// For someone whose company account changed (#5). Their password works again, and they can link the new one.
    /// Someone who joined without a password gets a link to set one, or they'd have no way in (#241).
    /// </summary>
    private static async Task<IResult> UnlinkSsoAsync(
        Guid id, ClaimsPrincipal principal, AppDbContext db, UserManager<AppUser> users, TotpResetService resets,
        AuditLog audit, CancellationToken cancellationToken)
    {
        var actorId = Guid.Parse(users.GetUserId(principal)!);
        if (id == actorId)
        {
            return Conflict("You can't unlink your own company account", "Ask another admin.");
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
        if (await users.GetLoginsAsync(user) is not [var login])
        {
            return Conflict("This user has no linked company account", "Reload the page.");
        }
        var removed = await users.RemoveLoginAsync(user, login.LoginProvider, login.ProviderKey);
        // The new stamp ends their sessions, which came from the company account.
        if (!removed.Succeeded || !(await users.UpdateSecurityStampAsync(user)).Succeeded)
        {
            return Conflict("The user changed while you were unlinking them", "Reload and try again.");
        }
        IssuedLink? issued = null;
        if (!await users.HasPasswordAsync(user))
        {
            issued = await resets.ResetAsync(user, actorId, cancellationToken);
            if (issued is null)
            {
                return Conflict("The user changed while you were unlinking them", "Reload and try again.");
            }
        }
        await audit.WriteAsync(actorId, "user.sso_unlinked", "user", id, new { Issuer = login.LoginProvider }, cancellationToken);
        var view = await ViewAsync(db, id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Ok(new SsoUnlinked(view, issued is null ? null : new InvitationLink(issued.Link, issued.ExpiresAt)));
    }

    /// <summary>One change to a login at a time, until the transaction ends.</summary>
    internal static Task LockUserChangesAsync(AppDbContext db, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(7301946207215315)", cancellationToken);

    /// <summary>Takes the user-changes lock, then refuses an actor who is no longer an active admin.</summary>
    internal static async Task<IResult?> LockAndCheckActorAsync(
        AppDbContext db, Guid actorId, CancellationToken cancellationToken)
    {
        // Two admins disabling each other at the same moment would otherwise both succeed.
        await LockUserChangesAsync(db, cancellationToken);

        // The session's role claim can be up to a minute old; the database says what's true now.
        var actor = await db.Users.AsNoTracking().SingleAsync(u => u.Id == actorId, cancellationToken);
        return actor is { Role: Roles.Admin, DisabledAt: null }
            ? null
            : Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "You're no longer an active admin");
    }

    internal static Task<UserView> ViewAsync(AppDbContext db, Guid id, CancellationToken cancellationToken) =>
        Views(db, db.Users.Where(u => u.Id == id)).SingleAsync(cancellationToken);

    private static IQueryable<UserView> Views(AppDbContext db, IQueryable<AppUser> users) =>
        users.AsNoTracking().Select(u => new UserView(
            u.Id, u.Email!, u.Role, u.TwoFactorEnabled, u.DisabledAt, u.CreatedAt,
            db.People.Where(p => p.UserId == u.Id).Select(p => new UserPerson(p.EmployeeId, p.DisplayName)).FirstOrDefault(),
            u.NoPerson, db.UserLogins.Any(l => l.UserId == u.Id), u.PasswordHash != null));

    internal static IResult Conflict(string title, string detail) =>
        Results.Problem(statusCode: StatusCodes.Status409Conflict, title: title, detail: detail);
}

internal sealed record UserView(
    Guid Id, string Email, string Role, bool TotpEnabled, DateTimeOffset? DisabledAt, DateTimeOffset CreatedAt,
    UserPerson? Person, bool NoPerson, bool SsoLinked, bool HasPassword);

/// <param name="SetupLink">Shown once. Null for someone who has a password to go back to.</param>
internal sealed record SsoUnlinked(UserView User, InvitationLink? SetupLink);

internal sealed record UserPerson(string EmployeeId, string Name);

internal sealed record SetPersonRequest(string? EmployeeId, bool? NoPerson);

/// <param name="OwnItems">Open items in unclosed campaigns that turn out to be about this reviewer's own access.</param>
internal sealed record PersonSet(UserView User, int OwnItems);

internal sealed record ChangeUserRequest(string? Role, bool? Disabled);
