using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace AccessReview.Core.Accounts;

public sealed class Invitation
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Email { get; set; }
    public required string NormalizedEmail { get; set; }
    public required string Role { get; set; }
    public required byte[] TokenHash { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
    public Guid? CreatedBy { get; set; }
    /// <summary>Set on a TOTP reset link: the existing account it re-enrols.</summary>
    public Guid? UserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>256-bit random tokens, URL-safe, kept only as a SHA-256 in the database (SR4).</summary>
public static class InvitationToken
{
    // 32 bytes in unpadded base64url.
    private const int Length = 43;

    public static string New() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    public static byte[] Hash(string token) => SHA256.HashData(Encoding.ASCII.GetBytes(token));

    /// <summary>Cheap shape check, so junk input never reaches the database.</summary>
    public static bool LooksValid(string? token) =>
        token is { Length: Length } && Base64Url.IsValid(token);
}
