using System.Security.Claims;
using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using AccessReview.Web.Accounts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace AccessReview.Web.Auth;

/// <summary>
/// What happens once the identity provider has said who someone is: they're signed in to the login linked to that
/// identity, or, if they asked for it while signed in, the two get linked. Someone holding an invitation gets a new
/// login linked to that identity. Emails are never compared (decision 25).
/// </summary>
internal sealed class SsoCallback(
    SignInManager<AppUser> signIn, UserManager<AppUser> users, AppDbContext db, AuditLog audit,
    InvitationService invitations, IOptions<AppSettings> settings)
{
    public const string IssuerClaim = "iss";
    private const string SubjectClaim = "sub";

    // Outcomes, which the web app turns into words.
    public const string Done = "done";
    public const string TotpRequired = "totp";
    public const string NotLinked = "not-linked";
    public const string Linked = "linked";
    public const string Taken = "taken";
    public const string Cancelled = "cancelled";
    public const string Failed = "failed";
    public const string Unusable = "unusable";

    // These travel to the provider and back sealed inside "state", which only the browser that started can use.
    private const string NextKey = "access-review.next";
    private const string LinkUserKey = "access-review.link-user";
    private const string LinkStampKey = "access-review.link-stamp";
    private const string InvitationKey = "access-review.invitation";
    private const int MaxNext = 500;

    public static AuthenticationProperties ToSignIn(string? next)
    {
        var properties = new AuthenticationProperties { RedirectUri = "/" };
        if (next is { Length: > 0 and <= MaxNext })
        {
            properties.Items[NextKey] = next;
        }
        return properties;
    }

    /// <param name="user">Signed in, and has just proved it again.</param>
    public static AuthenticationProperties ToLink(AppUser user) => new()
    {
        RedirectUri = "/",
        Items = { [LinkUserKey] = user.Id.ToString(), [LinkStampKey] = user.SecurityStamp },
    };

    /// <param name="invitation">Found by its token, so whoever is asking holds the link.</param>
    public static AuthenticationProperties ToJoin(Invitation invitation) => new()
    {
        RedirectUri = "/",
        Items = { [InvitationKey] = invitation.Id.ToString() },
    };

    /// <summary>Not Admins, who need a password and an app for when the provider is down, and not reset links.</summary>
    public static bool CanJoin(Invitation invitation) => invitation.UserId is null && invitation.Role != Roles.Admin;

    public async Task<Uri> CompleteAsync(
        ClaimsPrincipal? principal, AuthenticationProperties? properties, CancellationToken cancellationToken)
    {
        var issuer = principal?.FindFirst(IssuerClaim)?.Value;
        var subject = principal?.FindFirst(SubjectClaim)?.Value;
        if (string.IsNullOrEmpty(issuer) || string.IsNullOrEmpty(subject))
        {
            return Page(properties, Failed);
        }
        if (Item(properties, InvitationKey) is { } invitationId)
        {
            return Page(properties, await JoinAsync(Guid.Parse(invitationId), issuer, subject, cancellationToken));
        }
        return Page(properties, Item(properties, LinkUserKey) is { } userId
            ? await LinkAsync(userId, Item(properties, LinkStampKey), issuer, subject, cancellationToken)
            : await SignInAsync(issuer, subject));
    }

    private async Task<string> SignInAsync(string issuer, string subject)
    {
        if (await users.FindByLoginAsync(issuer, subject) is null)
        {
            return NotLinked;
        }
        // Stands in for the password only. Someone with an authenticator app is still asked for a code: the provider
        // doesn't reliably say whether it asked for a second factor itself.
        var result = await signIn.ExternalLoginSignInAsync(issuer, subject, isPersistent: false, bypassTwoFactor: false);
        return result.Succeeded ? Done : result.RequiresTwoFactor ? TotpRequired : Failed;
    }

    private async Task<string> LinkAsync(
        string userId, string? stamp, string issuer, string subject, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await UserEndpoints.LockUserChangesAsync(db, cancellationToken);
        var user = await users.FindByIdAsync(userId);
        // The stamp changes when they're disabled, get a new role or reset their app, so an old request can't outlive that.
        if (user is null || user.SecurityStamp != stamp || !await signIn.CanSignInAsync(user)
            || await users.IsLockedOutAsync(user) || (await users.GetLoginsAsync(user)).Count > 0)
        {
            return Failed;
        }
        if (await users.FindByLoginAsync(issuer, subject) is not null)
        {
            return Taken;
        }
        var added = await users.AddLoginAsync(user, new UserLoginInfo(issuer, subject, null));
        // Their other sessions came from the password, which no longer works.
        if (!added.Succeeded || !(await users.UpdateSecurityStampAsync(user)).Succeeded)
        {
            return Failed;
        }
        await audit.WriteAsync(user.Id, "user.sso_linked", "user", user.Id, new { Issuer = issuer }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await signIn.SignInAsync(user, isPersistent: false);
        return Linked;
    }

    /// <summary>Everything commits together, so a refusal leaves the invitation usable.</summary>
    private async Task<string> JoinAsync(Guid invitationId, string issuer, string subject, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await UserEndpoints.LockUserChangesAsync(db, cancellationToken);
        // Looked up again: it may have been used or revoked while they were at the provider.
        var invitation = await invitations.FindUsableAsync(invitationId, cancellationToken);
        if (invitation is null || !CanJoin(invitation))
        {
            return Unusable;
        }
        if (await users.FindByLoginAsync(issuer, subject) is not null)
        {
            return Taken;
        }
        if (!await invitations.ClaimAsync(invitation.Id, cancellationToken))
        {
            return Unusable;
        }
        var user = new AppUser { UserName = invitation.Email, Email = invitation.Email, Role = invitation.Role };
        if (!(await users.CreateAsync(user)).Succeeded
            || !(await users.AddLoginAsync(user, new UserLoginInfo(issuer, subject, null))).Succeeded)
        {
            return Failed;
        }
        await invitations.RevokeOtherInvitationsAsync(invitation, user.Id, cancellationToken);
        await audit.WriteAsync(user.Id, "invitation.accepted", "invitation", invitation.Id,
            new { UserId = user.Id, user.Role, Totp = false }, cancellationToken);
        await audit.WriteAsync(user.Id, "user.sso_linked", "user", user.Id, new { Issuer = issuer }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await signIn.SignInAsync(user, isPersistent: false);
        return Done;
    }

    /// <summary>The page of the web app to land on. Where they were headed goes along as text, and the web app checks it.</summary>
    public Uri Page(AuthenticationProperties? properties, string outcome)
    {
        if (Item(properties, LinkUserKey) is not null)
        {
            return settings.Value.Link($"account?sso={outcome}");
        }
        if (outcome != Done && Item(properties, InvitationKey) is not null)
        {
            return settings.Value.Link($"accept?sso={outcome}");
        }
        var next = Item(properties, NextKey);
        return settings.Value.Link($"sign-in?sso={outcome}{(next is null ? "" : $"&next={Uri.EscapeDataString(next)}")}");
    }

    private static string? Item(AuthenticationProperties? properties, string key) =>
        properties is not null && properties.Items.TryGetValue(key, out var value) ? value : null;
}
