using System.Security.Cryptography;
using System.Text;

namespace AccessReview.Web.Auth;

/// <summary>
/// Keeps TOTP keys and recovery codes unreadable in user_tokens (#29), with a key that lives in a file, not in the
/// database. Data protection's keys are in the database, so they'd be read along with the tokens they protect.
/// </summary>
/// <remarks>
/// Each value is bound to its user: a ciphertext or hash copied into another user's row is refused, so write access
/// to user_tokens can't hand one user's second factor to another.
/// </remarks>
internal sealed class SecondFactorSecrets
{
    // Stored values start with this, so a plaintext value (or a future format) is never taken for one of these.
    private const string Version = "v1:";
    private const int KeyBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    private readonly byte[] _encryptionKey;
    private readonly byte[] _hashKey;

    public SecondFactorSecrets(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != KeyBytes)
        {
            throw new ArgumentException($"The second-factor key must be {KeyBytes} bytes.", nameof(key));
        }
        // One key in the file, a separate subkey for each use.
        _encryptionKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, KeyBytes, info: "access-review totp key"u8.ToArray());
        _hashKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, KeyBytes, info: "access-review recovery code"u8.ToArray());
    }

    /// <summary>Reads a base64 32-byte key from a file; the message says what's wrong, for startup to report.</summary>
    public static SecondFactorSecrets Load(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("App:SecondFactorKeyPath is not set.");
        }
        string text;
        try
        {
            text = File.ReadAllText(path).Trim();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("The second-factor key file (App:SecondFactorKeyPath) can't be read.", e);
        }
        var key = new byte[KeyBytes];
        if (!Convert.TryFromBase64String(text, key, out var written) || written != KeyBytes)
        {
            throw new InvalidOperationException(
                $"The second-factor key file (App:SecondFactorKeyPath) must hold {KeyBytes} random bytes in base64.");
        }
        return new SecondFactorSecrets(key);
    }

    public string ProtectAuthenticatorKey(string authenticatorKey, Guid userId)
    {
        ArgumentNullException.ThrowIfNull(authenticatorKey);
        var plaintext = Encoding.UTF8.GetBytes(authenticatorKey);
        var sealedValue = new byte[NonceBytes + plaintext.Length + TagBytes];
        var nonce = sealedValue.AsSpan(0, NonceBytes);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_encryptionKey, TagBytes);
        aes.Encrypt(nonce, plaintext, sealedValue.AsSpan(NonceBytes, plaintext.Length),
            sealedValue.AsSpan(NonceBytes + plaintext.Length), Bound(userId));
        return Version + Convert.ToBase64String(sealedValue);
    }

    /// <summary>Null when there's nothing stored, or what's stored wasn't sealed for this user with this key.</summary>
    public string? UnprotectAuthenticatorKey(string? stored, Guid userId)
    {
        if (stored is null || !stored.StartsWith(Version, StringComparison.Ordinal))
        {
            return null;
        }
        byte[] sealedValue;
        try
        {
            sealedValue = Convert.FromBase64String(stored[Version.Length..]);
        }
        catch (FormatException)
        {
            return null;
        }
        if (sealedValue.Length < NonceBytes + TagBytes)
        {
            return null;
        }
        var plaintext = new byte[sealedValue.Length - NonceBytes - TagBytes];
        try
        {
            using var aes = new AesGcm(_encryptionKey, TagBytes);
            aes.Decrypt(sealedValue.AsSpan(0, NonceBytes), sealedValue.AsSpan(NonceBytes, plaintext.Length),
                sealedValue.AsSpan(NonceBytes + plaintext.Length), plaintext, Bound(userId));
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }
        return Encoding.UTF8.GetString(plaintext);
    }

    /// <summary>
    /// Recovery codes are only ever compared, so only a keyed hash is kept. Keyed, because the codes are short
    /// enough that a plain hash could be brute-forced from a stolen table.
    /// </summary>
    public string ProtectRecoveryCodes(IEnumerable<string> codes, Guid userId) =>
        Version + string.Join(';', codes.Select(code => HashRecoveryCode(code, userId)));

    /// <summary>The stored hashes; none for a value that isn't in this format.</summary>
    public static List<string> RecoveryCodeHashes(string? stored) =>
        stored is not null && stored.StartsWith(Version, StringComparison.Ordinal)
            ? [.. stored[Version.Length..].Split(';', StringSplitOptions.RemoveEmptyEntries)]
            : [];

    public static string JoinRecoveryCodeHashes(IEnumerable<string> hashes) => Version + string.Join(';', hashes);

    public string HashRecoveryCode(string code, Guid userId)
    {
        ArgumentNullException.ThrowIfNull(code);
        var input = Encoding.UTF8.GetBytes(code);
        var bound = Bound(userId);
        var message = new byte[bound.Length + input.Length];
        bound.CopyTo(message, 0);
        input.CopyTo(message, bound.Length);
        return Convert.ToBase64String(HMACSHA256.HashData(_hashKey, message));
    }

    private static byte[] Bound(Guid userId)
    {
        if (userId == Guid.Empty)
        {
            throw new InvalidOperationException("A second-factor secret needs the user's id.");
        }
        return userId.ToByteArray();
    }
}
