using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AccessReview.Core.Accounts;
using Microsoft.AspNetCore.Identity;

namespace AccessReview.Web.Auth;

/// <summary>
/// Identity's authenticator check (RFC 6238, two 30-second steps of drift either way), except that each step is
/// accepted once per user (#31). Identity's own provider accepts the same code again until its window ends, so a
/// code read over a shoulder or relayed by a phishing page would sign in a second time.
/// </summary>
internal sealed class OneTimeAuthenticatorTokenProvider(TimeProvider timeProvider) : AuthenticatorTokenProvider<AppUser>
{
    // Identity keeps the authenticator key and recovery codes under this login provider in user_tokens.
    private const string TokenLoginProvider = "[AspNetUserStore]";
    internal const string LastStepTokenName = "LastAuthenticatorStep";
    private const int StepSeconds = 30;
    private const int DriftSteps = 2;

    public override async Task<bool> ValidateAsync(
        string purpose, string token, UserManager<AppUser> manager, AppUser user)
    {
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentNullException.ThrowIfNull(user);
        if (token is not { Length: 6 } || !token.All(char.IsAsciiDigit))
        {
            return false;
        }
        var key = Base32Decode(await manager.GetAuthenticatorKeyAsync(user));
        if (key is null)
        {
            return false;
        }

        var now = timeProvider.GetUtcNow().ToUnixTimeSeconds() / StepSeconds;
        long? matched = null;
        for (var step = now - DriftSteps; step <= now + DriftSteps; step++)
        {
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(key, step)), Encoding.ASCII.GetBytes(token)))
            {
                matched = step;
            }
        }
        if (matched is null)
        {
            return false;
        }

        // At or before the last accepted step: the same code again, or an older one still inside the drift.
        var last = await manager.GetAuthenticationTokenAsync(user, TokenLoginProvider, LastStepTokenName);
        if (long.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out var lastStep) && matched <= lastStep)
        {
            return false;
        }

        // The save also checks the user's concurrency stamp, so of two requests racing with one code, the second
        // fails here instead of both signing in.
        var saved = await manager.SetAuthenticationTokenAsync(
            user, TokenLoginProvider, LastStepTokenName, matched.Value.ToString(CultureInfo.InvariantCulture));
        return saved.Succeeded;
    }

    [SuppressMessage("Security", "CA5350:Do Not Use Weak Cryptographic Algorithms",
        Justification = "RFC 6238 uses HMAC-SHA1, which is what authenticator apps compute.")]
    private static string Code(byte[] key, long step)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> hash = stackalloc byte[HMACSHA1.HashSizeInBytes];
        HMACSHA1.HashData(key, counter, hash);
        var offset = hash[^1] & 0x0F;
        var value = BinaryPrimitives.ReadInt32BigEndian(hash[offset..]) & 0x7FFFFFFF;
        return (value % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }

    /// <summary>RFC 4648 base32, as Identity writes authenticator keys; null for anything else.</summary>
    internal static byte[]? Base32Decode(string? text)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }
        var bytes = new List<byte>(text.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (var c in text.TrimEnd('='))
        {
            var index = alphabet.IndexOf(char.ToUpperInvariant(c), StringComparison.Ordinal);
            if (index < 0)
            {
                return null;
            }
            buffer = ((buffer << 5) | index) & 0xFFFF;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                bytes.Add((byte)(buffer >> bits));
            }
        }
        return [.. bytes];
    }
}
