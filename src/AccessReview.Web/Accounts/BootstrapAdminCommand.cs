using AccessReview.Core.Accounts;
using AccessReview.Core.Database;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Web.Accounts;

/// <summary>
/// <c>AccessReview.Web bootstrap-admin --email you@example.com</c> (S1, SR5). The only way to
/// create the first admin: there's no "first visitor becomes admin" page to race for.
/// </summary>
internal static class BootstrapAdminCommand
{
    public const int Ok = 0;
    public const int Refused = 1;
    public const int Usage = 2;

    public static async Task<int> RunAsync(
        IServiceProvider services, string[] args, TextWriter output, CancellationToken cancellationToken)
    {
        if (args is not ["bootstrap-admin", "--email", var email] || !email.Contains('@', StringComparison.Ordinal))
        {
            await output.WriteLineAsync("Usage: bootstrap-admin --email admin@example.com");
            return Usage;
        }

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var invitations = scope.ServiceProvider.GetRequiredService<InvitationService>();
        var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Two runs at once queue here, so they can't both see an empty install.
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(7301946207215314)", cancellationToken);

        if (await db.Users.AnyAsync(cancellationToken))
        {
            await output.WriteLineAsync(
                "Refused: this install already has users. Admins invite people from the app.");
            return Refused;
        }
        if (await db.Invitations.AnyAsync(i => i.UsedAt == null && i.ExpiresAt > now, cancellationToken))
        {
            await output.WriteLineAsync(
                "Refused: a setup link was already issued and is still valid. Use it, or run this again after it expires.");
            return Refused;
        }

        var issued = await invitations.IssueAsync(
            email, Roles.Admin, createdBy: null, InvitationService.SetupLinkLifetime, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        await output.WriteLineAsync($"Setup link for {email}, single use, valid until {issued.ExpiresAt:u}:");
        await output.WriteLineAsync(issued.Link.ToString());
        return Ok;
    }
}
