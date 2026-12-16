using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AccessReview.Web.Accounts;

internal sealed record IssuedLink(Uri Link, DateTimeOffset ExpiresAt);

internal sealed class InvitationService(
    AppDbContext db, UserManager<AppUser> users, IOptions<AppSettings> settings, TimeProvider time, AuditLog audit)
{
    public static readonly TimeSpan InvitationLifetime = TimeSpan.FromHours(72);
    public static readonly TimeSpan SetupLinkLifetime = TimeSpan.FromHours(24);
    public static readonly TimeSpan ResetLinkLifetime = TimeSpan.FromHours(24);

    /// <summary>Run inside a transaction: the invitation and its audit event commit together.</summary>
    public Task<IssuedLink> IssueAsync(
        string email, string role, Guid? createdBy, TimeSpan lifetime, CancellationToken cancellationToken) =>
        IssueAsync(email, role, createdBy, lifetime, resetUserId: null, cancellationToken);

    /// <summary>
    /// A link that enrols a new authenticator for an existing account (#184). Any earlier reset
    /// link for the same user stops working. Run inside a transaction.
    /// </summary>
    public async Task<IssuedLink> IssueResetAsync(AppUser user, Guid? createdBy, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await db.Invitations
            .Where(i => i.UserId == user.Id && i.UsedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(i => i.UsedAt, now), cancellationToken);
        return await IssueAsync(user.Email!, user.Role, createdBy, ResetLinkLifetime, user.Id, cancellationToken);
    }

    private async Task<IssuedLink> IssueAsync(
        string email, string role, Guid? createdBy, TimeSpan lifetime, Guid? resetUserId,
        CancellationToken cancellationToken)
    {
        var token = InvitationToken.New();
        var invitation = new Invitation
        {
            Email = email.Trim(),
            NormalizedEmail = users.NormalizeEmail(email.Trim()),
            Role = role,
            TokenHash = InvitationToken.Hash(token),
            ExpiresAt = time.GetUtcNow() + lifetime,
            CreatedBy = createdBy,
            UserId = resetUserId,
        };
        db.Invitations.Add(invitation);
        await db.SaveChangesAsync(cancellationToken);
        // Never the token, which auditors could read, nor the email, which the log could never
        // erase (#52). The invitation row keeps the email and the audit page looks it up.
        await audit.WriteAsync(createdBy, "invitation.created", "invitation", invitation.Id,
            new { invitation.Role, invitation.ExpiresAt }, cancellationToken);
        // After '#': browsers don't send the fragment to the server, so the token stays out of
        // access logs, proxies and Referer headers. The page posts it in a request body instead.
        return new IssuedLink(settings.Value.Link($"accept#token={token}"), invitation.ExpiresAt);
    }

    /// <summary>The invitation if the token is real, unused and unexpired; otherwise null, whatever the reason.</summary>
    public async Task<Invitation?> FindUsableAsync(string? token, CancellationToken cancellationToken)
    {
        if (!InvitationToken.LooksValid(token))
        {
            return null;
        }
        var hash = InvitationToken.Hash(token!);
        var now = time.GetUtcNow();
        return await db.Invitations.AsNoTracking()
            .SingleOrDefaultAsync(i => i.TokenHash == hash && i.UsedAt == null && i.ExpiresAt > now, cancellationToken);
    }

    /// <summary>
    /// Marks the invitation used if nobody else has. Run inside the transaction that creates the
    /// user: two requests with the same token can't both get 1 here.
    /// </summary>
    public async Task<bool> ClaimAsync(Guid invitationId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var claimed = await db.Invitations
            .Where(i => i.Id == invitationId && i.UsedAt == null && i.ExpiresAt > now)
            .ExecuteUpdateAsync(set => set.SetProperty(i => i.UsedAt, now), cancellationToken);
        return claimed == 1;
    }
}
