using System.Threading.RateLimiting;
using AccessReview.Core.Accounts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AccessReview.Web.Auth;

internal static class AuthSetup
{
    public const string SignInRateLimit = "sign-in";
    public const string JobRateLimit = "jobs";

    public static IServiceCollection AddAccessReviewAuth(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpContextAccessor();
        services.AddSingleton<DummyPasswordHash>();
        services.AddAuthorizationBuilder()
            // An endpoint that forgets to declare a policy is closed, not open (threat E3).
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
            .AddPolicy(Policies.SignedIn, policy => policy.RequireAuthenticatedUser())
            .AddPolicy(Policies.Admin, policy => policy
                .RequireAuthenticatedUser()
                .RequireClaim(AppClaimsFactory.RoleClaim, Roles.Admin))
            .AddPolicy(Policies.AdminOrAuditor, policy => policy
                .RequireAuthenticatedUser()
                .RequireClaim(AppClaimsFactory.RoleClaim, Roles.Admin, Roles.Auditor))
            .AddPolicy(Policies.Reviewer, policy => policy
                .RequireAuthenticatedUser()
                .RequireClaim(AppClaimsFactory.RoleClaim, Roles.Admin, Roles.Member));

        services.AddAuthentication(IdentityConstants.ApplicationScheme)
            .AddIdentityCookies(cookies =>
            {
                cookies.ApplicationCookie!.Configure<TimeProvider>(ConfigureSessionCookie);
                cookies.TwoFactorUserIdCookie!.Configure<TimeProvider>((options, timeProvider) =>
                {
                    // Lives between the password step and the TOTP step only.
                    Harden(options.Cookie, "__Host-ar-2fa");
                    options.ExpireTimeSpan = TimeSpan.FromMinutes(5);
                    options.TimeProvider = timeProvider;
                });
            });

        services.AddOptions<SecurityStampValidatorOptions>().Configure<TimeProvider>((options, timeProvider) =>
        {
            options.ValidationInterval = SessionPolicy.SecurityStampInterval;
            options.TimeProvider = timeProvider;
        });

        services.AddAntiforgery(options =>
        {
            options.HeaderName = CsrfProtection.HeaderName;
            Harden(options.Cookie, "__Host-ar-xsrf");
        });

        // Lockout is per account; this is per client, against trying one password on many accounts.
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(SignInRateLimit, context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
            // SR8, threat D3: per user, because these endpoints are behind sign-in, and a
            // proxy would put every user behind one IP (#12).
            options.AddPolicy(JobRateLimit, context => RateLimitPartition.GetFixedWindowLimiter(
                context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "anonymous",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
        });
        return services;
    }

    private static void ConfigureSessionCookie(CookieAuthenticationOptions options, TimeProvider timeProvider)
    {
        Harden(options.Cookie, "__Host-ar-session");
        options.ExpireTimeSpan = SessionPolicy.IdleTimeout;
        options.SlidingExpiration = true;
        options.TimeProvider = timeProvider;

        // An API answers 401/403; it doesn't redirect to a login page.
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
        options.Events.OnValidatePrincipal = async context =>
        {
            var now = context.HttpContext.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
            if (SessionPolicy.IsPastAbsoluteExpiry(context.Properties, now))
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
                return;
            }
            await SecurityStampValidator.ValidatePrincipalAsync(context);
        };
    }

    // Decision 5. The __Host- prefix makes browsers refuse the cookie unless it is Secure, has
    // Path=/ and no Domain, so a sibling subdomain can't set or overwrite it.
    private static void Harden(CookieBuilder cookie, string name)
    {
        cookie.Name = name;
        cookie.HttpOnly = true;
        cookie.SecurePolicy = CookieSecurePolicy.Always;
        cookie.SameSite = SameSiteMode.Strict;
        cookie.Path = "/";
    }
}
