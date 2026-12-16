using System.Security.Cryptography;
using System.Text;
using AccessReview.Core.Accounts;
using AccessReview.Core.Database;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;

namespace AccessReview.Web.Auth;

/// <summary>Identity's EF store, with the authenticator key sealed and recovery codes hashed in user_tokens (#29).</summary>
internal sealed class AppUserStore(AppDbContext context, SecondFactorSecrets secrets, IdentityErrorDescriber? describer = null)
    : UserOnlyStore<AppUser, AppDbContext, Guid>(context, describer)
{
    // The names Identity's own store uses, so the rows stay where Identity expects them.
    internal const string TokenLoginProvider = "[AspNetUserStore]";
    internal const string AuthenticatorKeyName = "AuthenticatorKey";
    internal const string RecoveryCodesName = "RecoveryCodes";

    public override Task SetAuthenticatorKeyAsync(AppUser user, string key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        return SetTokenAsync(user, TokenLoginProvider, AuthenticatorKeyName,
            secrets.ProtectAuthenticatorKey(key, user.Id), cancellationToken);
    }

    public override async Task<string?> GetAuthenticatorKeyAsync(AppUser user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        var stored = await GetTokenAsync(user, TokenLoginProvider, AuthenticatorKeyName, cancellationToken);
        return secrets.UnprotectAuthenticatorKey(stored, user.Id);
    }

    public override Task ReplaceCodesAsync(AppUser user, IEnumerable<string> recoveryCodes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        return SetTokenAsync(user, TokenLoginProvider, RecoveryCodesName,
            secrets.ProtectRecoveryCodes(recoveryCodes, user.Id), cancellationToken);
    }

    public override async Task<bool> RedeemCodeAsync(AppUser user, string code, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(code);
        var hashes = SecondFactorSecrets.RecoveryCodeHashes(
            await GetTokenAsync(user, TokenLoginProvider, RecoveryCodesName, cancellationToken));
        var wanted = Encoding.ASCII.GetBytes(secrets.HashRecoveryCode(code, user.Id));
        var index = hashes.FindIndex(h => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(h), wanted));
        if (index < 0)
        {
            return false;
        }
        hashes.RemoveAt(index);
        await SetTokenAsync(user, TokenLoginProvider, RecoveryCodesName,
            SecondFactorSecrets.JoinRecoveryCodeHashes(hashes), cancellationToken);
        return true;
    }

    public override async Task<int> CountCodesAsync(AppUser user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        return SecondFactorSecrets.RecoveryCodeHashes(
            await GetTokenAsync(user, TokenLoginProvider, RecoveryCodesName, cancellationToken)).Count;
    }
}
