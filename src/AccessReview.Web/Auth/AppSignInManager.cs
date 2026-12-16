using System.Globalization;
using System.Security.Claims;
using AccessReview.Core.Accounts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace AccessReview.Web.Auth;

/// <summary>Identity's sign-in, plus the rules Identity doesn't know about.</summary>
internal sealed class AppSignInManager(
    UserManager<AppUser> userManager,
    IHttpContextAccessor contextAccessor,
    IUserClaimsPrincipalFactory<AppUser> claimsFactory,
    IOptions<IdentityOptions> optionsAccessor,
    ILogger<SignInManager<AppUser>> logger,
    IAuthenticationSchemeProvider schemes,
    IUserConfirmation<AppUser> confirmation,
    TimeProvider timeProvider)
    : SignInManager<AppUser>(userManager, contextAccessor, claimsFactory, optionsAccessor, logger, schemes, confirmation)
{
    public override async Task<bool> CanSignInAsync(AppUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (user.DisabledAt is not null)
        {
            return false;
        }
        // S2: an Admin without a second factor can't sign in at all. They enrol through the
        // setup or invitation link instead.
        if (user.Role == Roles.Admin && !user.TwoFactorEnabled)
        {
            return false;
        }
        return await base.CanSignInAsync(user);
    }

    // Identity asks for the second step only if the user also has a usable provider. A key that no longer decrypts
    // (a lost or replaced key file, a row changed in the database) would then mean password-only sign-in. With
    // two-factor on, the TOTP step is always asked for, and it fails instead (#29).
    protected override async Task<bool> IsTwoFactorEnabledAsync(AppUser user) =>
        UserManager.SupportsUserTwoFactor && await UserManager.GetTwoFactorEnabledAsync(user);

    // Runs on every security stamp check (each minute): a disabled user's live session ends here.
    public override async Task<AppUser?> ValidateSecurityStampAsync(ClaimsPrincipal? principal)
    {
        var user = await base.ValidateSecurityStampAsync(principal);
        return user is { DisabledAt: null } ? user : null;
    }

    public override Task SignInWithClaimsAsync(
        AppUser user, AuthenticationProperties? authenticationProperties, IEnumerable<Claim> additionalClaims)
    {
        // Every completed sign-in, password or second factor, passes through here.
        authenticationProperties ??= new AuthenticationProperties();
        authenticationProperties.Items[SessionPolicy.AbsoluteExpiryKey] =
            (timeProvider.GetUtcNow() + SessionPolicy.AbsoluteLifetime).ToString("O", CultureInfo.InvariantCulture);
        return base.SignInWithClaimsAsync(user, authenticationProperties, additionalClaims);
    }
}
