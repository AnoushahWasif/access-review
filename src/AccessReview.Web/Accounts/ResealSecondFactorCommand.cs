using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using AccessReview.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Web.Accounts;

/// <summary>
/// <c>AccessReview.Web reseal-second-factor</c> (#188). Run after changing the second-factor key, with the old one
/// listed in App:OldSecondFactorKeyPaths: it moves every stored authenticator key to the current key, so the old
/// file can be removed. Nobody is signed out and nobody re-enrols. Running it again changes nothing.
/// </summary>
internal static class ResealSecondFactorCommand
{
    public const int Ok = 0;
    public const int Unreadable = 1;
    public const int Usage = 2;

    public static async Task<int> RunAsync(
        IServiceProvider services, string[] args, TextWriter output, CancellationToken cancellationToken)
    {
        if (args is not ["reseal-second-factor"])
        {
            await output.WriteLineAsync("Usage: reseal-second-factor");
            return Usage;
        }

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var secrets = scope.ServiceProvider.GetRequiredService<SecondFactorSecrets>();
        var audit = scope.ServiceProvider.GetRequiredService<AuditLog>();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Locked, so a reset or a new enrolment waits and then wins, and is never overwritten with the older key.
        var tokens = await db.UserTokens.FromSql($"""
            SELECT * FROM user_tokens
            WHERE login_provider = {AppUserStore.TokenLoginProvider} AND name = {AppUserStore.AuthenticatorKeyName}
            ORDER BY user_id FOR UPDATE
            """).ToListAsync(cancellationToken);
        var resealed = 0;
        var unreadable = new List<Guid>();
        foreach (var token in tokens)
        {
            if (secrets.IsSealedWithCurrentKey(token.Value, token.UserId))
            {
                continue;
            }
            if (secrets.UnprotectAuthenticatorKey(token.Value, token.UserId) is { } key)
            {
                token.Value = secrets.ProtectAuthenticatorKey(key, token.UserId);
                resealed++;
            }
            else
            {
                unreadable.Add(token.UserId);
            }
        }
        await db.SaveChangesAsync(cancellationToken);
        if (resealed > 0)
        {
            await audit.WriteAsync(null, "second_factor.resealed", "second_factor_key", null,
                new { resealed, unreadable = unreadable.Count }, cancellationToken);
        }
        var withCodes = await db.UserTokens.CountAsync(
            t => t.LoginProvider == AppUserStore.TokenLoginProvider && t.Name == AppUserStore.RecoveryCodesName, cancellationToken);
        var emails = await db.Users.Where(u => unreadable.Contains(u.Id)).OrderBy(u => u.Email).Select(u => u.Email)
            .ToListAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        await output.WriteLineAsync($"Authenticator keys: {tokens.Count} stored, {resealed} moved to the current key.");
        if (withCodes > 0)
        {
            await output.WriteLineAsync(
                $"Users with recovery codes: {withCodes}. Codes made under an old key stop working once that key is removed.");
        }
        if (unreadable.Count > 0)
        {
            await output.WriteLineAsync(
                $"{unreadable.Count} can't be read with any configured key. If a key file is missing from App:OldSecondFactorKeyPaths, add it and run this again. Otherwise reset these users:");
            foreach (var email in emails)
            {
                await output.WriteLineAsync($"  {email}");
            }
            return Unreadable;
        }
        await output.WriteLineAsync("No authenticator key needs an old key any more.");
        return Ok;
    }
}
