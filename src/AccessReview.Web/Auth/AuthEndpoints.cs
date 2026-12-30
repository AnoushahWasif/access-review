using System.Security.Claims;
using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;

namespace AccessReview.Web.Auth;

internal static class AuthEndpoints
{
    public static RouteGroupBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/api/v1/auth");
        auth.MapGet("/csrf", (HttpContext context, IAntiforgery antiforgery) =>
            Results.Ok(new CsrfToken(antiforgery.GetAndStoreTokens(context).RequestToken!))).AllowAnonymous();
        auth.MapPost("/login", LoginAsync).AllowAnonymous().RequireRateLimiting(AuthSetup.SignInRateLimit);
        // Between the password and the TOTP step there's only the short-lived 2FA cookie, not a session.
        auth.MapPost("/totp", TotpAsync).AllowAnonymous().RequireRateLimiting(AuthSetup.SignInRateLimit);
        auth.MapPost("/logout", LogoutAsync).RequireAuthorization(Policies.SignedIn);
        auth.MapGet("/me", MeAsync).RequireAuthorization(Policies.SignedIn);
        auth.MapGet("/recovery-codes", CountRecoveryCodesAsync).RequireAuthorization(Policies.SignedIn);
        auth.MapPost("/recovery-codes", NewRecoveryCodesAsync).RequireAuthorization(Policies.SignedIn)
            .RequireRateLimiting(AuthSetup.SignInRateLimit);
        auth.MapSsoEndpoints();
        return auth;
    }

    private static async Task<IResult> LoginAsync(
        LoginRequest request, SignInManager<AppUser> signIn, UserManager<AppUser> users, DummyPasswordHash dummy,
        CompanySignIn company)
    {
        if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrEmpty(request.Password))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["email"] = ["Enter your email and password."],
            });
        }
        // Too long to be real: refuse without hashing it (PasswordRules.MaxLength).
        if (request.Email.Length > 320 || request.Password.Length > PasswordRules.MaxLength)
        {
            return SignInFailed();
        }

        var user = await users.FindByEmailAsync(request.Email);
        if (user is null)
        {
            dummy.SpendTheSameTime(request.Password);
            return SignInFailed();
        }

        // Or someone removed at the identity provider could still get in with the password they had before.
        if (company.Enabled && (await users.GetLoginsAsync(user)).Count > 0)
        {
            dummy.SpendTheSameTime(request.Password);
            return SignInFailed();
        }

        var result = await signIn.PasswordSignInAsync(user, request.Password, isPersistent: false, lockoutOnFailure: true);
        if (result.Succeeded)
        {
            return Results.Ok(new SignInStatus("signed_in"));
        }
        if (result.RequiresTwoFactor)
        {
            return Results.Ok(new SignInStatus("totp_required"));
        }
        if (result.IsLockedOut || result.IsNotAllowed)
        {
            // Identity returns these before checking the password; match the wrong-password timing.
            dummy.SpendTheSameTime(request.Password);
        }
        return SignInFailed();
    }

    private static async Task<IResult> TotpAsync(
        TotpRequest request, SignInManager<AppUser> signIn, UserManager<AppUser> users, AppDbContext db, AuditLog audit,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(request.RecoveryCode))
        {
            return await RecoverAsync(request.RecoveryCode, signIn, users, db, audit, cancellationToken);
        }
        if (string.IsNullOrWhiteSpace(request.Code))
        {
            return InvalidCode("Enter the 6-digit code from your authenticator app, or a recovery code.");
        }
        var result = await signIn.TwoFactorAuthenticatorSignInAsync(Digits(request.Code), isPersistent: false, rememberClient: false);
        return result.Succeeded ? Results.Ok(new SignInStatus("signed_in")) : SignInFailed();
    }

    private static async Task<IResult> RecoverAsync(
        string typed, SignInManager<AppUser> signIn, UserManager<AppUser> users, AppDbContext db, AuditLog audit,
        CancellationToken cancellationToken)
    {
        // Identity checks these for an authenticator code but not for a recovery code, so someone disabled or
        // locked out after the password step would still get in.
        var user = await signIn.GetTwoFactorAuthenticationUserAsync();
        if (user is null || !await signIn.CanSignInAsync(user) || await users.IsLockedOutAsync(user))
        {
            return SignInFailed();
        }

        // The code is used up only if its audit event is written too.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var result = await signIn.TwoFactorRecoveryCodeSignInAsync(RecoveryCodes.Normalize(typed));
        if (!result.Succeeded)
        {
            return SignInFailed();
        }
        await audit.WriteAsync(user.Id, "user.recovery_code_used", "user", user.Id,
            new { Left = await users.CountRecoveryCodesAsync(user) }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Ok(new SignInStatus("signed_in"));
    }

    private static async Task<IResult> CountRecoveryCodesAsync(ClaimsPrincipal principal, UserManager<AppUser> users)
    {
        var user = await users.GetUserAsync(principal);
        return user is null
            ? Results.Unauthorized()
            : Results.Ok(new RecoveryCodesLeft(await users.CountRecoveryCodesAsync(user)));
    }

    /// <summary>
    /// New codes replace the old ones. A current authenticator code is needed as well as the session, so a browser
    /// left signed in isn't enough to walk away with a second factor.
    /// </summary>
    private static async Task<IResult> NewRecoveryCodesAsync(
        NewRecoveryCodesRequest request, ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db,
        AuditLog audit, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Code))
        {
            return InvalidCode("Enter the 6-digit code from your authenticator app.");
        }
        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        if (!user.TwoFactorEnabled)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "You don't sign in with an authenticator app", detail: "Recovery codes only stand in for one.");
        }

        // Checked before the transaction, so a wrong guess still counts towards lockout.
        if (await users.IsLockedOutAsync(user)
            || !await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, Digits(request.Code)))
        {
            if (!await users.IsLockedOutAsync(user))
            {
                await users.AccessFailedAsync(user);
            }
            return InvalidCode("That code didn't work. Each code works once, so wait for your app to show the next one.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var codes = await RecoveryCodes.IssueAsync(users, user, audit, cancellationToken);
        if (codes is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "Your account changed meanwhile", detail: "Try again with your app's next code.");
        }
        await transaction.CommitAsync(cancellationToken);
        return Results.Ok(new NewRecoveryCodes(codes));
    }

    internal static string Digits(string code) =>
        code.Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);

    private static IResult InvalidCode(string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { ["code"] = [message] });

    private static async Task<IResult> LogoutAsync(SignInManager<AppUser> signIn)
    {
        await signIn.SignOutAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> MeAsync(HttpContext context, UserManager<AppUser> users, IAntiforgery antiforgery)
    {
        var user = await users.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        // A fresh token bound to this user; the one fetched before signing in no longer validates.
        var token = antiforgery.GetAndStoreTokens(context).RequestToken!;
        return Results.Ok(new CurrentUser(user.Id, user.Email!, user.Role, user.TwoFactorEnabled,
            (await users.GetLoginsAsync(user)).Count > 0, token));
    }

    // SR1: one answer for unknown email, wrong password, locked, disabled, and admin without TOTP.
    private static IResult SignInFailed() => Results.Problem(
        statusCode: StatusCodes.Status401Unauthorized,
        title: "Sign-in failed",
        detail: "The email or password is wrong, or this account can't sign in right now.");
}

internal sealed record LoginRequest(string? Email, string? Password);

internal sealed record TotpRequest(string? Code, string? RecoveryCode);

internal sealed record NewRecoveryCodesRequest(string? Code);

internal sealed record NewRecoveryCodes(IReadOnlyList<string> RecoveryCodes);

internal sealed record RecoveryCodesLeft(int Left);

internal sealed record SignInStatus(string Status);

internal sealed record CsrfToken(string Token);

internal sealed record CurrentUser(Guid Id, string Email, string Role, bool TotpEnabled, bool SsoLinked, string CsrfToken);
