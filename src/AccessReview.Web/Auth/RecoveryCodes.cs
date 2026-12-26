using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using Microsoft.AspNetCore.Identity;

namespace AccessReview.Web.Auth;

/// <summary>One-time codes that stand in for the authenticator app when the phone is lost (#222).</summary>
internal static class RecoveryCodes
{
    public const int Count = 10;
    private const int HalfLength = 5;

    /// <summary>
    /// Replaces the user's codes and returns the new ones, which can't be read again: only hashes are kept. Null when
    /// the user changed meanwhile. Call it inside the transaction that makes the rest of the change.
    /// </summary>
    public static async Task<IReadOnlyList<string>?> IssueAsync(
        UserManager<AppUser> users, AppUser user, AuditLog audit, CancellationToken cancellationToken)
    {
        var codes = await users.GenerateNewTwoFactorRecoveryCodesAsync(user, Count);
        if (codes is null)
        {
            return null;
        }
        await audit.WriteAsync(user.Id, "user.recovery_codes_made", "user", user.Id, new { Count }, cancellationToken);
        return [.. codes];
    }

    /// <summary>The code as it was issued ("ABCDE-FGHJK"), however it was typed: lower case, spaces, no dash.</summary>
    public static string Normalize(string typed)
    {
        var kept = string.Concat(typed.Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant();
        return kept.Length == 2 * HalfLength ? $"{kept[..HalfLength]}-{kept[HalfLength..]}" : kept;
    }
}
