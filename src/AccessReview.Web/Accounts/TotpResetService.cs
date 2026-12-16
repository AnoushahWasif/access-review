using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Web.Auth;
using Microsoft.AspNetCore.Identity;

namespace AccessReview.Web.Accounts;

/// <summary>
/// Clears a user's authenticator and recovery codes and issues a link to enrol a new one (#184).
/// Used by the admin endpoint and by the reset-totp command for when no admin can sign in.
/// </summary>
internal sealed class TotpResetService(UserManager<AppUser> users, InvitationService invitations, AuditLog audit)
{
    /// <summary>Run inside a transaction. Null if the user changed under us and nothing should commit.</summary>
    public async Task<IssuedLink?> ResetAsync(AppUser user, Guid? actorId, CancellationToken cancellationToken)
    {
        // Removing the rows doesn't need to decrypt them, so this works after the key file is lost.
        var removedKey = await users.RemoveAuthenticationTokenAsync(
            user, AppUserStore.TokenLoginProvider, AppUserStore.AuthenticatorKeyName);
        var removedCodes = await users.RemoveAuthenticationTokenAsync(
            user, AppUserStore.TokenLoginProvider, AppUserStore.RecoveryCodesName);
        // The used-step marker belongs to the old key; codes from the new one start fresh.
        var removedStep = await users.RemoveAuthenticationTokenAsync(
            user, AppUserStore.TokenLoginProvider, OneTimeAuthenticatorTokenProvider.LastStepTokenName);
        // Also gives them a new security stamp, so their sessions end at the next stamp check.
        var turnedOff = await users.SetTwoFactorEnabledAsync(user, false);
        if (!removedKey.Succeeded || !removedCodes.Succeeded || !removedStep.Succeeded || !turnedOff.Succeeded)
        {
            return null;
        }

        // Last before commit: the audit lock is held from the first audit write until the commit.
        var issued = await invitations.IssueResetAsync(user, actorId, cancellationToken);
        await audit.WriteAsync(actorId, "user.totp_reset", "user", user.Id, null, cancellationToken);
        return issued;
    }
}
