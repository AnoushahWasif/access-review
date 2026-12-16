using AccessReview.Core.Accounts;
using AccessReview.Core.Database;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Web.Accounts;

/// <summary>
/// <c>AccessReview.Web reset-totp --email admin@example.com</c> (#184). Break glass for when no
/// admin can sign in, for example after the second-factor key file is lost. Whoever can run this
/// already has the server and its database credentials, so it asks for nothing more.
/// </summary>
internal static class ResetTotpCommand
{
    public const int Ok = 0;
    public const int Refused = 1;
    public const int Usage = 2;

    public static async Task<int> RunAsync(
        IServiceProvider services, string[] args, TextWriter output, CancellationToken cancellationToken)
    {
        if (args is not ["reset-totp", "--email", var email] || !email.Contains('@', StringComparison.Ordinal))
        {
            await output.WriteLineAsync("Usage: reset-totp --email someone@example.com");
            return Usage;
        }

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var resets = scope.ServiceProvider.GetRequiredService<TotpResetService>();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // The same lock as admin user changes, so this can't interleave with one.
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(7301946207215315)", cancellationToken);

        var user = await users.FindByEmailAsync(email);
        if (user is null)
        {
            await output.WriteLineAsync("Refused: no account has that email.");
            return Refused;
        }
        var issued = await resets.ResetAsync(user, actorId: null, cancellationToken);
        if (issued is null)
        {
            await output.WriteLineAsync("Refused: the account changed while resetting it. Run this again.");
            return Refused;
        }
        await transaction.CommitAsync(cancellationToken);

        await output.WriteLineAsync($"Authenticator cleared for {user.Email}. Their sessions end within a minute.");
        await output.WriteLineAsync($"Enrolment link, single use, valid until {issued.ExpiresAt:u}:");
        await output.WriteLineAsync(issued.Link.ToString());
        if (user.DisabledAt is not null)
        {
            await output.WriteLineAsync("This account is disabled: the link works only after an admin enables it.");
        }
        return Ok;
    }
}
