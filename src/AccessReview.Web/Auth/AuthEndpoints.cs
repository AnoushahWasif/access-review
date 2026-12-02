using AccessReview.Core.Accounts;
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
        return auth;
    }

    private static async Task<IResult> LoginAsync(
        LoginRequest request, SignInManager<AppUser> signIn, UserManager<AppUser> users, DummyPasswordHash dummy)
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

    private static async Task<IResult> TotpAsync(TotpRequest request, SignInManager<AppUser> signIn)
    {
        SignInResult result;
        if (!string.IsNullOrWhiteSpace(request.RecoveryCode))
        {
            result = await signIn.TwoFactorRecoveryCodeSignInAsync(request.RecoveryCode.Replace(" ", "", StringComparison.Ordinal));
        }
        else if (!string.IsNullOrWhiteSpace(request.Code))
        {
            var code = request.Code.Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
            result = await signIn.TwoFactorAuthenticatorSignInAsync(code, isPersistent: false, rememberClient: false);
        }
        else
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["code"] = ["Enter the 6-digit code from your authenticator app, or a recovery code."],
            });
        }
        return result.Succeeded ? Results.Ok(new SignInStatus("signed_in")) : SignInFailed();
    }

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
        return Results.Ok(new CurrentUser(user.Id, user.Email!, user.Role, user.TwoFactorEnabled, token));
    }

    // SR1: one answer for unknown email, wrong password, locked, disabled, and admin without TOTP.
    private static IResult SignInFailed() => Results.Problem(
        statusCode: StatusCodes.Status401Unauthorized,
        title: "Sign-in failed",
        detail: "The email or password is wrong, or this account can't sign in right now.");
}

internal sealed record LoginRequest(string? Email, string? Password);

internal sealed record TotpRequest(string? Code, string? RecoveryCode);

internal sealed record SignInStatus(string Status);

internal sealed record CsrfToken(string Token);

internal sealed record CurrentUser(Guid Id, string Email, string Role, bool TotpEnabled, string CsrfToken);
