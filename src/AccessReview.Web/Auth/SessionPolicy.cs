using System.Globalization;
using Microsoft.AspNetCore.Authentication;

namespace AccessReview.Web.Auth;

/// <summary>Decision 5: 30 minutes idle, 8 hours absolute, whatever the activity.</summary>
internal static class SessionPolicy
{
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan AbsoluteLifetime = TimeSpan.FromHours(8);
    public static readonly TimeSpan SecurityStampInterval = TimeSpan.FromMinutes(1);

    // Kept in the ticket's properties, not its claims: sliding renewal and the security stamp
    // check both rebuild the claims, but carry the properties over unchanged.
    public const string AbsoluteExpiryKey = "access-review.absolute-expiry";

    public static bool IsPastAbsoluteExpiry(AuthenticationProperties properties, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(properties);
        // No expiry recorded means a ticket this code didn't issue: treat it as expired.
        return !properties.Items.TryGetValue(AbsoluteExpiryKey, out var value)
            || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiry)
            || now >= expiry;
    }
}
