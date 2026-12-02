using System.Security.Claims;
using AccessReview.Core.Accounts;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace AccessReview.Web.Auth;

/// <summary>Puts the user's role in the session. It's rebuilt at every security stamp check, so a role change applies within a minute.</summary>
internal sealed class AppClaimsFactory(UserManager<AppUser> users, IOptions<IdentityOptions> options)
    : UserClaimsPrincipalFactory<AppUser>(users, options)
{
    public const string RoleClaim = "access-review:role";

    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(AppUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var identity = await base.GenerateClaimsAsync(user);
        identity.AddClaim(new Claim(RoleClaim, user.Role));
        return identity;
    }
}

internal static class Policies
{
    public const string Admin = "admin";
}
