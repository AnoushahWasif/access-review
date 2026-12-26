using AccessReview.Core.Accounts;
using AccessReview.Core.Database;
using AccessReview.Web.Auth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AccessReview.Web;

internal static class IdentitySetup
{
    public static IServiceCollection AddAccessReviewIdentity(
        this IServiceCollection services,
        Func<IServiceProvider, string?> appConnectionString,
        Func<IServiceProvider, string?> secondFactorKeyPath,
        Func<IServiceProvider, string[]>? oldSecondFactorKeyPaths = null)
    {
        services.AddSingleton(provider => SecondFactorSecrets.Load(
            secondFactorKeyPath(provider), oldSecondFactorKeyPaths?.Invoke(provider) ?? []));
        // Shared with the worker later, and kept in the database so restarts keep sessions valid.
        services.AddDataProtection()
            .SetApplicationName("access-review")
            .PersistKeysToDbContext<AppDbContext>();
        // The authenticator provider reads the clock; tests swap in their own.
        services.TryAddSingleton(TimeProvider.System);
        services.AddDbContext<AppDbContext>((provider, options) =>
            AppDbContext.Configure(options, appConnectionString(provider)));

        services.AddIdentityCore<AppUser>(options =>
            {
                PasswordRules.Apply(options.Password);
                // SR1: 5 tries, then 15 minutes.
                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
                options.Lockout.AllowedForNewUsers = true;
                options.User.RequireUniqueEmail = true;
            })
            .AddEntityFrameworkStores<AppDbContext>()
            // Registered after the EF store, so it's the one resolved (#29).
            .AddUserStore<AppUserStore>()
            .AddPasswordValidator<PasswordRules>()
            .AddSignInManager<AppSignInManager>()
            .AddClaimsPrincipalFactory<AppClaimsFactory>()
            .AddDefaultTokenProviders()
            // Replaces the default authenticator provider under the same name, for sign-in and enrolment (#31).
            .AddTokenProvider<OneTimeAuthenticatorTokenProvider>(TokenOptions.DefaultAuthenticatorProvider);
        return services;
    }
}
