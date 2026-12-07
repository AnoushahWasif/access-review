using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessReview.Core.GitHub;

namespace AccessReview.Tests.GitHub;

/// <summary>Keys are generated per test and written to temp files; no key is ever committed.</summary>
public sealed class GitHubAppKeyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ar-gh-").FullName;
    private readonly RSA _rsa = RSA.Create(2048);

    public void Dispose()
    {
        _rsa.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private string WriteFile(string text)
    {
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.pem");
        File.WriteAllText(path, text);
        return path;
    }

    private string PrivateKeyFile() => WriteFile(_rsa.ExportRSAPrivateKeyPem());

    [Fact]
    public void TheJwtIsSignedByTheKeyAndCarriesGitHubsClaims()
    {
        using var key = GitHubAppKey.Load(PrivateKeyFile());
        var now = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);

        var jwt = key.CreateJwt(123456, now);

        var parts = jwt.Split('.');
        Assert.Equal(3, parts.Length);
        Assert.True(_rsa.VerifyData(
            Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Base64Url.DecodeFromChars(parts[2]),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var header = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0])).RootElement;
        var claims = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1])).RootElement;
        Assert.Equal("RS256", header.GetProperty("alg").GetString());
        Assert.Equal("123456", claims.GetProperty("iss").GetString());
        Assert.Equal(now.AddSeconds(-60).ToUnixTimeSeconds(), claims.GetProperty("iat").GetInt64());
        Assert.Equal(now.AddMinutes(9).ToUnixTimeSeconds(), claims.GetProperty("exp").GetInt64());
    }

    [Fact]
    public void APkcs8KeyWorksToo()
    {
        using var key = GitHubAppKey.Load(WriteFile(_rsa.ExportPkcs8PrivateKeyPem()));

        Assert.NotEmpty(key.CreateJwt(1, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void APublicKeyIsRefusedWithAReason()
    {
        var error = Assert.Throws<InvalidOperationException>(() => GitHubAppKey.Load(WriteFile(_rsa.ExportSubjectPublicKeyInfoPem())));

        Assert.Contains("public key", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AFileThatIsNotAKeyIsRefusedWithoutQuotingIt()
    {
        const string contents = "private-notes-that-must-not-be-echoed-0123456789";

        var error = Assert.Throws<InvalidOperationException>(() => GitHubAppKey.Load(WriteFile(contents)));

        Assert.DoesNotContain(contents, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingFileIsAClearError()
    {
        var error = Assert.Throws<InvalidOperationException>(() => GitHubAppKey.Load(Path.Combine(_dir, "missing.pem")));

        Assert.Contains("GitHub:PrivateKeyPath", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheKeyNeverPrints()
    {
        using var key = GitHubAppKey.Load(PrivateKeyFile());

        Assert.Equal("GitHubAppKey(hidden)", key.ToString());
    }

    [Theory]
    [InlineData(0L, "key.pem", "https://api.github.com/", "AppId")]
    [InlineData(1L, null, "https://api.github.com/", "PrivateKeyPath")]
    [InlineData(1L, "missing.pem", "https://api.github.com/", "doesn't exist")]
    [InlineData(1L, "key.pem", "http://api.github.com/", "ApiBaseUrl")]
    [InlineData(1L, "key.pem", "https://ghe.example.test/api/v3", "ApiBaseUrl")]
    public void BadSettingsAreReported(long appId, string? keyFile, string baseUrl, string expected)
    {
        var existing = WriteFile("x");
        var settings = new GitHubSettings
        {
            AppId = appId,
            PrivateKeyPath = keyFile switch { null => null, "key.pem" => existing, _ => Path.Combine(_dir, keyFile) },
            ApiBaseUrl = new Uri(baseUrl),
        };

        Assert.Contains(settings.Problems(), p => p.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void GoodSettingsHaveNoProblems()
    {
        var settings = new GitHubSettings { AppId = 1, PrivateKeyPath = PrivateKeyFile() };

        Assert.Empty(settings.Problems());
    }
}
