using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using AccessReview.Web.Auth;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AccessReview.Tests.Auth;

/// <summary>
/// The company's identity provider, played by the test: discovery, keys and the token endpoint, checked as strictly
/// as a real one. The browser's visit to its sign-in page is <see cref="Approve"/>.
/// </summary>
public sealed class FakeIdentityProvider : HttpMessageHandler
{
    public const string Issuer = "https://idp.example.test/tenant";
    public const string ClientId = "access-review";
    public const string Secret = "planted-client-secret";
    private readonly RSA _key = RSA.Create(2048);
    private readonly Dictionary<string, (string Subject, IReadOnlyDictionary<string, string> Request)> _codes = [];

    public bool Down { get; set; }

    /// <summary>What to get wrong in the next ID token.</summary>
    public string? Fault { get; set; }

    public static IEnumerable<(string Key, string Value)> Settings()
    {
        var secret = Path.Combine(Path.GetTempPath(), $"access-review-sso-{Guid.NewGuid():N}");
        File.WriteAllText(secret, Secret + "\n");
        return
        [
            ("Sso:Authority", Issuer), ("Sso:ClientId", ClientId), ("Sso:ClientSecretPath", secret), ("Sso:Name", "Example ID"),
        ];
    }

    public void Install(IServiceCollection services) =>
        services.Configure<OpenIdConnectOptions>(SsoSetup.Scheme, options => options.BackchannelHttpHandler = this);

    /// <summary>The person signs in at the provider as <paramref name="subject"/>; returns the address they're sent back to.</summary>
    public string Approve(string address, string subject)
    {
        var request = Query(address);
        var code = Guid.NewGuid().ToString("N");
        _codes[code] = (subject, request);
        return $"{SsoSetup.CallbackPath}?code={code}&state={Uri.EscapeDataString(request["state"])}";
    }

    public static Dictionary<string, string> Query(string address) =>
        QueryHelpers.ParseQuery(new Uri(address).Query).ToDictionary(p => p.Key, p => p.Value.ToString());

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Down)
        {
            throw new HttpRequestException("The provider is down.");
        }
        return request.RequestUri!.AbsolutePath switch
        {
            "/tenant/.well-known/openid-configuration" => Json(new
            {
                issuer = Issuer,
                authorization_endpoint = Issuer + "/authorize",
                token_endpoint = Issuer + "/token",
                jwks_uri = Issuer + "/keys",
            }),
            "/tenant/keys" => Json(new { keys = new[] { PublicKey() } }),
            "/tenant/token" => Token(QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken))
                .ToDictionary(p => p.Key, p => p.Value.ToString())),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _key.Dispose();
        }
        base.Dispose(disposing);
    }

    private HttpResponseMessage Token(Dictionary<string, string> form)
    {
        // Each code works once, and only with the PKCE verifier behind the challenge it was asked for with.
        if (!_codes.Remove(form["code"], out var approved)
            || form["client_id"] != ClientId || form["client_secret"] != Secret
            || form["redirect_uri"] != approved.Request["redirect_uri"]
            || Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"]))) != approved.Request["code_challenge"])
        {
            return Json(new { error = "invalid_grant" }, HttpStatusCode.BadRequest);
        }
        return Json(new { access_token = "unused", token_type = "Bearer", id_token = IdToken(approved.Subject, approved.Request["nonce"]) });
    }

    private string IdToken(string subject, string nonce)
    {
        using var otherKey = RSA.Create(2048);
        var signWith = Fault == "signature" ? otherKey : _key;
        var now = DateTime.UtcNow;
        var issued = Fault == "expired" ? now.AddHours(-2) : now;
        var credentials = new SigningCredentials(
            new RsaSecurityKey(signWith) { KeyId = "k1", CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false } },
            SecurityAlgorithms.RsaSha256);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Fault == "issuer" ? "https://other.example.test" : Issuer,
            Audience = Fault == "audience" ? "another-app" : ClientId,
            IssuedAt = issued,
            NotBefore = issued,
            Expires = issued.AddHours(1),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = subject,
                ["nonce"] = Fault == "nonce" ? "somebody-elses" : nonce,
                // A provider may send one anyway, and at some of them people can type in whatever they like.
                ["email"] = "lead@example.test",
                ["email_verified"] = true,
            },
            SigningCredentials = credentials,
        });
    }

    private object PublicKey()
    {
        var key = _key.ExportParameters(includePrivateParameters: false);
        return new
        {
            kty = "RSA",
            use = "sig",
            alg = "RS256",
            kid = "k1",
            n = Base64UrlEncoder.Encode(key.Modulus!),
            e = Base64UrlEncoder.Encode(key.Exponent!),
        };
    }

    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(body) };
}
