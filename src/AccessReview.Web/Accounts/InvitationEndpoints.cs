using System.Security.Claims;
using AccessReview.Core.Accounts;
using AccessReview.Core.Approvals;
using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using AccessReview.Web.Auth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;

namespace AccessReview.Web.Accounts;

internal static class InvitationEndpoints
{
    private static readonly TimeSpan EnrolmentLifetime = TimeSpan.FromMinutes(15);

    public static RouteGroupBuilder MapInvitationEndpoints(this IEndpointRouteBuilder app)
    {
        var invitations = app.MapGroup("/api/v1/invitations");
        invitations.MapPost("", InviteAsync).RequireAuthorization(Policies.Admin);
        invitations.MapGet("", ListAsync).RequireAuthorization(Policies.Admin);
        invitations.MapPost("/{id:guid}/revoke", RevokeAsync).RequireAuthorization(Policies.Admin);
        // The token in the body is the credential here; the person has no account yet.
        invitations.MapPost("/preview", PreviewAsync).AllowAnonymous().RequireRateLimiting(AuthSetup.SignInRateLimit);
        invitations.MapPost("/accept", AcceptAsync).AllowAnonymous().RequireRateLimiting(AuthSetup.SignInRateLimit);
        invitations.MapPost("/sso", JoinWithCompanyAccountAsync).AllowAnonymous().RequireRateLimiting(AuthSetup.SignInRateLimit);
        return invitations;
    }

    private static async Task<IResult> InviteAsync(
        InviteRequest request, ClaimsPrincipal principal, UserActions actions, UserManager<AppUser> users,
        AppDbContext db, CancellationToken cancellationToken)
    {
        var email = request.Email?.Trim() ?? "";
        if (email.Length is < 3 or > 320 || !email.Contains('@', StringComparison.Ordinal)
            || !Roles.All.Contains(request.Role))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["email"] = ["Give an email address and a role: admin, auditor or member."],
            });
        }
        var createdBy = Guid.Parse(users.GetUserId(principal)!);
        return await db.CommitIfDoneAsync(
            () => actions.InviteAsync(email, request.Role!, new Actor(createdBy), cancellationToken), cancellationToken);
    }

    private static async Task<IResult> ListAsync(InvitationService invitations, CancellationToken cancellationToken) =>
        Results.Ok(await invitations.PendingAsync(cancellationToken));

    private static async Task<IResult> RevokeAsync(
        Guid id, ClaimsPrincipal principal, InvitationService invitations, UserManager<AppUser> users, AppDbContext db,
        CancellationToken cancellationToken)
    {
        var revokedBy = Guid.Parse(users.GetUserId(principal)!);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await invitations.RevokeAsync(id, revokedBy, InvitationService.RevokedByAdmin, cancellationToken))
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No pending invitation with that id",
                detail: "It may have been used, expired or revoked already.");
        }
        await transaction.CommitAsync(cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> PreviewAsync(
        TokenRequest request, InvitationService invitations, UserManager<AppUser> users,
        IDataProtectionProvider dataProtection, CancellationToken cancellationToken)
    {
        var invitation = await invitations.FindUsableAsync(request.Token, cancellationToken);
        if (invitation is null)
        {
            return NotUsable();
        }

        // The server picks the TOTP secret, and hands it back sealed and tied to this invitation,
        // so accepting can't swap in a weak secret of the client's choosing.
        var secret = users.GenerateNewAuthenticatorKey();
        var enrolment = Enrolments(dataProtection).Protect($"{invitation.Id:N}:{secret}", EnrolmentLifetime);
        var label = Uri.EscapeDataString($"Access Review:{invitation.Email}");
        var otpauth = $"otpauth://totp/{label}?secret={secret}&issuer=Access%20Review&digits=6&period=30";
        var reset = invitation.UserId is not null;
        var setsPassword = invitation.UserId is not { } userId
            || (await users.FindByIdAsync(userId.ToString()) is { } user && !await users.HasPasswordAsync(user));
        return Results.Ok(new InvitationPreview(
            invitation.Email, invitation.Role, TotpRequired: reset || invitation.Role == Roles.Admin, secret, otpauth,
            enrolment, reset, setsPassword));
    }

    /// <summary>
    /// Joining with the company account instead of a password (#241). The account is made on the way back, by
    /// <see cref="SsoCallback"/>, so giving up at the provider leaves the link usable.
    /// </summary>
    private static async Task<IResult> JoinWithCompanyAccountAsync(
        TokenRequest request, HttpContext context, InvitationService invitations, CompanySignIn company,
        ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        if (!company.Enabled)
        {
            return SsoEndpoints.Off();
        }
        var invitation = await invitations.FindUsableAsync(request.Token, cancellationToken);
        if (invitation is null)
        {
            return NotUsable();
        }
        if (!SsoCallback.CanJoin(invitation))
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "This link needs a password",
                detail: "Admins set a password and an authenticator app, for when the company sign-in is down. So does anyone using a reset link.");
        }
        return await SsoEndpoints.AddressAsync(context, SsoCallback.ToJoin(invitation), loggers);
    }

    private static async Task<IResult> AcceptAsync(
        AcceptRequest request, InvitationService invitations, UserManager<AppUser> users, IUserStore<AppUser> store,
        AppDbContext db, IDataProtectionProvider dataProtection, AuditLog audit, CancellationToken cancellationToken)
    {
        var invitation = await invitations.FindUsableAsync(request.Token, cancellationToken);
        if (invitation is null)
        {
            return NotUsable();
        }
        if (invitation.UserId is { } userId)
        {
            return await AcceptResetAsync(
                invitation, userId, request, invitations, users, store, db, dataProtection, audit, cancellationToken);
        }

        string? secret = null;
        if (!string.IsNullOrEmpty(request.Enrolment) || !string.IsNullOrEmpty(request.Code))
        {
            secret = OpenEnrolment(dataProtection, request.Enrolment, invitation.Id);
            if (secret is null || string.IsNullOrWhiteSpace(request.Code))
            {
                return Invalid("code", "Scan the code again and enter the 6 digits your app shows.");
            }
        }
        if (invitation.Role == Roles.Admin && secret is null)
        {
            return Invalid("code", "Admins must set up an authenticator app before the account is created.");
        }

        // One transaction: claim the token, create the user, attach TOTP. Any failure rolls all
        // of it back and the link stays usable.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await invitations.ClaimAsync(invitation.Id, cancellationToken))
        {
            return NotUsable();
        }

        var user = new AppUser { UserName = invitation.Email, Email = invitation.Email, Role = invitation.Role };
        var created = await users.CreateAsync(user, request.Password ?? "");
        if (!created.Succeeded)
        {
            return Refused(created, "The account wasn't created");
        }

        if (secret is not null)
        {
            await ((IUserAuthenticatorKeyStore<AppUser>)store).SetAuthenticatorKeyAsync(user, secret, cancellationToken);
            await users.UpdateAsync(user);
            var code = request.Code!.Replace(" ", "", StringComparison.Ordinal);
            if (!await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, code))
            {
                return Invalid("code", "That code didn't match. Check the time on your phone and try the next code.");
            }
            await users.SetTwoFactorEnabledAsync(user, true);
        }

        await invitations.RevokeOtherInvitationsAsync(invitation, user.Id, cancellationToken);
        await audit.WriteAsync(user.Id, "invitation.accepted", "invitation", invitation.Id,
            new { UserId = user.Id, user.Role, Totp = secret is not null }, cancellationToken);
        IReadOnlyList<string>? recoveryCodes = null;
        if (secret is not null)
        {
            recoveryCodes = await RecoveryCodes.IssueAsync(users, user, audit, cancellationToken);
            if (recoveryCodes is null)
            {
                return ChangedMeanwhile();
            }
        }
        await transaction.CommitAsync(cancellationToken);
        return Results.Created((string?)null, new Accepted("account_created", recoveryCodes));
    }

    /// <summary>
    /// A TOTP reset link (#184) enrols a new app on an existing account. The link alone isn't
    /// enough: whoever opens it must also know the account's password. Someone who joined with their company
    /// account has none to know, so for them the link sets one (#241).
    /// </summary>
    private static async Task<IResult> AcceptResetAsync(
        Invitation invitation, Guid userId, AcceptRequest request, InvitationService invitations,
        UserManager<AppUser> users, IUserStore<AppUser> store, AppDbContext db, IDataProtectionProvider dataProtection,
        AuditLog audit, CancellationToken cancellationToken)
    {
        var secret = OpenEnrolment(dataProtection, request.Enrolment, invitation.Id);
        if (secret is null || string.IsNullOrWhiteSpace(request.Code))
        {
            return Invalid("code", "Scan the code again and enter the 6 digits your app shows.");
        }
        var user = await users.FindByIdAsync(userId.ToString());
        if (user is null || user.DisabledAt is not null)
        {
            return NotUsable();
        }

        var setsPassword = !await users.HasPasswordAsync(user);
        // Checked before the transaction, so a wrong guess still counts towards lockout.
        if (!setsPassword && (string.IsNullOrEmpty(request.Password) || request.Password.Length > PasswordRules.MaxLength
            || await users.IsLockedOutAsync(user) || !await users.CheckPasswordAsync(user, request.Password)))
        {
            if (!await users.IsLockedOutAsync(user))
            {
                await users.AccessFailedAsync(user);
            }
            return Invalid("password", "That isn't this account's password, or the account is locked for now.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await invitations.ClaimAsync(invitation.Id, cancellationToken))
        {
            return NotUsable();
        }
        if (setsPassword)
        {
            var added = await users.AddPasswordAsync(user, request.Password ?? "");
            if (!added.Succeeded)
            {
                return Refused(added, "The password wasn't set");
            }
        }
        await ((IUserAuthenticatorKeyStore<AppUser>)store).SetAuthenticatorKeyAsync(user, secret, cancellationToken);
        await users.UpdateAsync(user);
        var code = request.Code.Replace(" ", "", StringComparison.Ordinal);
        if (!await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, code))
        {
            return Invalid("code", "That code didn't match. Check the time on your phone and try the next code.");
        }
        var enabled = await users.SetTwoFactorEnabledAsync(user, true);
        if (!enabled.Succeeded)
        {
            return ChangedMeanwhile();
        }
        await users.ResetAccessFailedCountAsync(user);

        await audit.WriteAsync(user.Id, "user.totp_enrolled", "user", user.Id,
            setsPassword ? new { PasswordSet = true } : null, cancellationToken);
        var recoveryCodes = await RecoveryCodes.IssueAsync(users, user, audit, cancellationToken);
        if (recoveryCodes is null)
        {
            return ChangedMeanwhile();
        }
        await transaction.CommitAsync(cancellationToken);
        return Results.Ok(new Accepted("totp_enrolled", recoveryCodes));
    }

    private static string? OpenEnrolment(IDataProtectionProvider dataProtection, string? enrolment, Guid invitationId)
    {
        if (string.IsNullOrEmpty(enrolment))
        {
            return null;
        }
        try
        {
            var parts = Enrolments(dataProtection).Unprotect(enrolment).Split(':', 2);
            return parts.Length == 2 && parts[0] == invitationId.ToString("N") ? parts[1] : null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // Tampered, expired, or sealed by a different key.
            return null;
        }
    }

    private static ITimeLimitedDataProtector Enrolments(IDataProtectionProvider dataProtection) =>
        dataProtection.CreateProtector("access-review.totp-enrolment").ToTimeLimitedDataProtector();

    // Unknown, used and expired tokens get the same answer, so a token can't be probed.
    private static IResult NotUsable() => Results.Problem(
        statusCode: StatusCodes.Status404NotFound,
        title: "This link can't be used",
        detail: "It may have expired or been used already. Ask an admin for a new one.");

    private static IResult ChangedMeanwhile() => Results.Problem(statusCode: StatusCodes.Status409Conflict,
        title: "The account changed while you were enrolling", detail: "Try the link again.");

    private static IResult Refused(IdentityResult result, string title) => Results.ValidationProblem(
        result.Errors.GroupBy(e => e.Code).ToDictionary(g => g.Key, g => g.Select(e => e.Description).ToArray()),
        title: title);

    private static IResult Invalid(string field, string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });
}

internal sealed record InviteRequest(string? Email, string? Role);

internal sealed record InvitationLink(Uri Link, DateTimeOffset ExpiresAt);

internal sealed record TokenRequest(string? Token);

/// <param name="SetsPassword">False when the account has a password already, which the link then asks for.</param>
internal sealed record InvitationPreview(
    string Email, string Role, bool TotpRequired, string TotpSecret, string TotpUri, string Enrolment, bool Reset,
    bool SetsPassword);

/// <param name="RecoveryCodes">Shown this once; null when no authenticator app was set up.</param>
internal sealed record Accepted(string Status, IReadOnlyList<string>? RecoveryCodes);

internal sealed record AcceptRequest(string? Token, string? Password, string? Enrolment, string? Code);
