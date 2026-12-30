using AccessReview.Core.Accounts;
using AccessReview.Core.Approvals;
using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AccessReview.Web.Accounts;

internal sealed record IssuedLink(Uri Link, DateTimeOffset ExpiresAt);

/// <summary>A link that can still be used. Never the token: only its hash is kept.</summary>
internal sealed record PendingInvitation(
    Guid Id, string Email, string Role, bool Reset, Guid? CreatedBy, string? CreatedByEmail, DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt);

internal sealed class InvitationService(
    AppDbContext db, UserManager<AppUser> users, IOptions<AppSettings> settings, TimeProvider time, AuditLog audit)
{
    public static readonly TimeSpan InvitationLifetime = TimeSpan.FromHours(72);
    public static readonly TimeSpan SetupLinkLifetime = TimeSpan.FromHours(24);
    public static readonly TimeSpan ResetLinkLifetime = TimeSpan.FromHours(24);

    // Why a link was revoked, in its audit event.
    public const string RevokedByAdmin = "revoked_by_admin";
    public const string AnotherAccepted = "another_invitation_accepted";

    /// <summary>Run inside a transaction: the invitation and its audit event commit together.</summary>
    public Task<IssuedLink> IssueAsync(
        string email, string role, Actor? createdBy, TimeSpan lifetime, CancellationToken cancellationToken) =>
        IssueAsync(email, role, createdBy, lifetime, resetUserId: null, cancellationToken);

    /// <summary>
    /// A link that enrols a new authenticator for an existing account (#184), and sets a password if it has none. Any earlier reset
    /// link for the same user stops working. Run inside a transaction.
    /// </summary>
    public async Task<IssuedLink> IssueResetAsync(AppUser user, Guid? createdBy, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await db.Invitations
            .Where(i => i.UserId == user.Id && i.UsedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(i => i.UsedAt, now), cancellationToken);
        return await IssueAsync(user.Email!, user.Role, createdBy is { } admin ? new Actor(admin) : null, ResetLinkLifetime, user.Id, cancellationToken);
    }

    private async Task<IssuedLink> IssueAsync(
        string email, string role, Actor? createdBy, TimeSpan lifetime, Guid? resetUserId,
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
            CreatedBy = createdBy?.Id,
            UserId = resetUserId,
        };
        db.Invitations.Add(invitation);
        await db.SaveChangesAsync(cancellationToken);
        // Never the token, which auditors could read, nor the email, which the log could never
        // erase (#52). The invitation row keeps the email and the audit page looks it up.
        var data = new { invitation.Role, invitation.ExpiresAt };
        await audit.WriteAsync(createdBy?.Id, "invitation.created", "invitation", invitation.Id,
            createdBy is null ? data : createdBy.AuditData(data), cancellationToken);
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

    /// <summary>The same check for someone who showed the token before their trip to the identity provider.</summary>
    public async Task<Invitation?> FindUsableAsync(Guid id, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        return await db.Invitations.AsNoTracking()
            .SingleOrDefaultAsync(i => i.Id == id && i.UsedAt == null && i.ExpiresAt > now, cancellationToken);
    }

    public async Task<List<PendingInvitation>> PendingAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        return await (from i in db.Invitations.AsNoTracking()
                      where i.UsedAt == null && i.ExpiresAt > now
                      join u in db.Users on i.CreatedBy equals (Guid?)u.Id into creators
                      from u in creators.DefaultIfEmpty()
                      orderby i.CreatedAt, i.Id
                      select new PendingInvitation(
                          i.Id, i.Email, i.Role, i.UserId != null, i.CreatedBy, u == null ? null : u.Email, i.CreatedAt,
                          i.ExpiresAt)).ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Stops a pending link from working by moving its expiry to now (#33). False if it was already
    /// used, expired or revoked, or never existed. Run inside a transaction, so the audit event commits
    /// with it. A revoke and an accept racing on one link can't both win: each is a conditional update
    /// of the same row.
    /// </summary>
    public async Task<bool> RevokeAsync(Guid id, Guid revokedBy, string reason, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var pending = await db.Invitations.AsNoTracking()
            .Where(i => i.Id == id && i.UsedAt == null && i.ExpiresAt > now)
            .Select(i => new { i.Role, i.ExpiresAt, Reset = i.UserId != null })
            .SingleOrDefaultAsync(cancellationToken);
        if (pending is null)
        {
            return false;
        }
        var revoked = await db.Invitations
            .Where(i => i.Id == id && i.UsedAt == null && i.ExpiresAt > now)
            .ExecuteUpdateAsync(set => set.SetProperty(i => i.ExpiresAt, now), cancellationToken);
        if (revoked != 1)
        {
            return false;
        }
        await audit.WriteAsync(revokedBy, "invitation.revoked", "invitation", id,
            new { pending.Role, pending.Reset, WasExpiringAt = pending.ExpiresAt, Reason = reason }, cancellationToken);
        return true;
    }

    /// <summary>
    /// After one invitation for an email is accepted, the others for the same email can only fail with
    /// "DuplicateEmail", so they're revoked. TOTP reset links belong to an existing account and are kept.
    /// </summary>
    public async Task RevokeOtherInvitationsAsync(Invitation accepted, Guid newUserId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var others = await db.Invitations.AsNoTracking()
            .Where(i => i.NormalizedEmail == accepted.NormalizedEmail && i.Id != accepted.Id && i.UserId == null
                && i.UsedAt == null && i.ExpiresAt > now)
            .OrderBy(i => i.Id)
            .Select(i => i.Id)
            .ToListAsync(cancellationToken);
        foreach (var id in others)
        {
            await RevokeAsync(id, newUserId, AnotherAccepted, cancellationToken);
        }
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
