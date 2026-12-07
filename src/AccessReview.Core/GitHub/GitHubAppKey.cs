using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AccessReview.Core.GitHub;

/// <summary>
/// The GitHub App's private key, used only to sign the short-lived JWT that GitHub swaps for an
/// installation token. Nothing here returns, logs or prints the key (threat I5).
/// </summary>
public sealed class GitHubAppKey : IDisposable
{
    /// <summary>Clocks drift; GitHub recommends backdating <c>iat</c> by a minute.</summary>
    public static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(60);

    /// <summary>GitHub refuses JWTs valid for more than 10 minutes.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(9);

    private readonly RSA _rsa;

    private GitHubAppKey(RSA rsa) => _rsa = rsa;

    /// <summary>Reads the PEM file. Errors name the setting, never the file's contents.</summary>
    public static GitHubAppKey Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string pem;
        try
        {
            pem = File.ReadAllText(path);
        }
        catch (IOException e)
        {
            throw new InvalidOperationException("The GitHub App key file (GitHub:PrivateKeyPath) can't be read.", e);
        }
        catch (UnauthorizedAccessException e)
        {
            throw new InvalidOperationException("The GitHub App key file (GitHub:PrivateKeyPath) can't be read.", e);
        }

        var rsa = RSA.Create();
        try
        {
            // Not passed on as the inner exception: a parse error could quote part of the file.
            try
            {
                rsa.ImportFromPem(pem);
            }
            catch (ArgumentException)
            {
                throw new InvalidOperationException("The GitHub App key file isn't an RSA key in PEM format.");
            }
            try
            {
                rsa.ExportParameters(includePrivateParameters: true);
            }
            catch (CryptographicException)
            {
                throw new InvalidOperationException("The GitHub App key file holds a public key; it needs the private key GitHub generated.");
            }
            return new GitHubAppKey(rsa);
        }
        catch
        {
            rsa.Dispose();
            throw;
        }
    }

    /// <summary>An RS256 JWT for <paramref name="appId"/>, valid from a minute ago for nine minutes.</summary>
    public string CreateJwt(long appId, DateTimeOffset now)
    {
        var header = Encode(new Dictionary<string, string> { ["alg"] = "RS256", ["typ"] = "JWT" });
        var payload = Encode(new Dictionary<string, object>
        {
            ["iat"] = (now - ClockSkew).ToUnixTimeSeconds(),
            ["exp"] = (now + Lifetime).ToUnixTimeSeconds(),
            ["iss"] = appId.ToString(CultureInfo.InvariantCulture),
        });
        var signingInput = $"{header}.{payload}";
        var signature = _rsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{signingInput}.{Base64Url.EncodeToString(signature)}";
    }

    public override string ToString() => "GitHubAppKey(hidden)";

    public void Dispose() => _rsa.Dispose();

    private static string Encode<T>(T value) => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(value));
}
