using System.Security.Claims;
using AccessReview.Core.Accounts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace AccessReview.Web.Auth;

/// <summary>
/// Starting a trip to the identity provider. Both are POSTs that hand back the address to go to, so they get the
/// same anti-forgery check as everything else. The way back is <see cref="SsoSetup.CallbackPath"/>.
/// </summary>
internal static partial class SsoEndpoints
{
    public static void MapSsoEndpoints(this RouteGroupBuilder auth)
    {
        auth.MapGet("/methods", (CompanySignIn company) => Results.Ok(new SignInMethods(company.Name))).AllowAnonymous();
        auth.MapPost("/sso/start", StartAsync).AllowAnonymous().RequireRateLimiting(AuthSetup.SignInRateLimit);
        auth.MapPost("/sso/link", LinkAsync).RequireAuthorization(Policies.SignedIn)
            .RequireRateLimiting(AuthSetup.SignInRateLimit);
    }

    private static async Task<IResult> StartAsync(
        StartSsoRequest request, HttpContext context, CompanySignIn company, ILoggerFactory loggers) =>
        company.Enabled ? await AddressAsync(context, SsoCallback.ToSignIn(request.Next), loggers) : Off();

    /// <summary>
    /// Asks for the password again, and a code if they have an app. Otherwise a browser left signed in would be
    /// enough for someone to link their own company account and keep the login.
    /// </summary>
    private static async Task<IResult> LinkAsync(
        LinkSsoRequest request, ClaimsPrincipal principal, HttpContext context, UserManager<AppUser> users,
        CompanySignIn company, ILoggerFactory loggers)
    {
        if (!company.Enabled)
        {
            return Off();
        }
        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        if ((await users.GetLoginsAsync(user)).Count > 0)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Your company account is already linked",
                detail: "To link a different one, ask an Admin to remove this link first.");
        }
        if (string.IsNullOrEmpty(request.Password) || (user.TwoFactorEnabled && string.IsNullOrWhiteSpace(request.Code)))
        {
            return Invalid(user.TwoFactorEnabled
                ? "Enter your password and the 6-digit code from your authenticator app."
                : "Enter your password.");
        }
        if (await users.IsLockedOutAsync(user) || !await ProvedAsync(users, user, request))
        {
            if (!await users.IsLockedOutAsync(user))
            {
                await users.AccessFailedAsync(user);
            }
            return Invalid(user.TwoFactorEnabled
                ? "That password or code didn't work. Each code works once, so wait for your app to show the next one."
                : "That password didn't work.");
        }
        await users.ResetAccessFailedCountAsync(user);
        return await AddressAsync(context, SsoCallback.ToLink(user), loggers);
    }

    private static async Task<bool> ProvedAsync(UserManager<AppUser> users, AppUser user, LinkSsoRequest request) =>
        request.Password!.Length <= PasswordRules.MaxLength
        && await users.CheckPasswordAsync(user, request.Password)
        && (!user.TwoFactorEnabled || await users.VerifyTwoFactorTokenAsync(
            user, TokenOptions.DefaultAuthenticatorProvider, AuthEndpoints.Digits(request.Code!)));

    internal static async Task<IResult> AddressAsync(
        HttpContext context, AuthenticationProperties properties, ILoggerFactory loggers)
    {
        try
        {
            await context.ChallengeAsync(SsoSetup.Scheme, properties);
        }
        catch (Exception e) when (e is InvalidOperationException or HttpRequestException or IOException or OpenIdConnectProtocolException)
        {
            LogUnreachable(loggers.CreateLogger(typeof(SsoEndpoints).FullName!), e);
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Couldn't reach the company sign-in",
                detail: "Try again in a minute.");
        }
        // The handler answered with a redirect, which fetch() would follow by itself. The page has to go there instead.
        var address = context.Response.Headers.Location.ToString();
        context.Response.Headers.Remove("Location");
        context.Response.StatusCode = StatusCodes.Status200OK;
        return Results.Ok(new SsoAddress(address));
    }

    internal static IResult Off() => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Company sign-in isn't set up");

    private static IResult Invalid(string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { ["password"] = [message] });

    [LoggerMessage(Level = LogLevel.Error, Message = "The identity provider (Sso:Authority) couldn't be reached or refused the request")]
    private static partial void LogUnreachable(ILogger logger, Exception exception);
}

/// <param name="Sso">The name for the company sign-in button, or null when it's off.</param>
internal sealed record SignInMethods(string? Sso);

internal sealed record StartSsoRequest(string? Next);

internal sealed record LinkSsoRequest(string? Password, string? Code);

internal sealed record SsoAddress(string Url);
