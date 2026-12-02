using AccessReview.Core.Accounts;
using AccessReview.Core.Database;
using Microsoft.AspNetCore.Identity;

namespace AccessReview.Web;

internal static class IdentitySetup
{
    public static IServiceCollection AddAccessReviewIdentity(
        this IServiceCollection services, Func<IServiceProvider, string?> appConnectionString)
    {
        services.AddDataProtection();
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
            .AddPasswordValidator<PasswordRules>()
            .AddDefaultTokenProviders();
        return services;
    }
}
