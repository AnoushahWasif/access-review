using System.Net;
using System.Security.Cryptography;
using System.Text;
using AccessReview.Core.GitHub;

namespace AccessReview.Tests.GitHub;

/// <summary>
/// Stands in for api.github.com with fixture responses in GitHub's documented shapes. Responses
/// queue per route; the last one repeats. Unknown routes are 404, like GitHub.
/// </summary>
internal sealed class FakeGitHub : HttpMessageHandler
{
    public const string BaseUrl = "https://api.github.test/";
    public const long Installation = 42;

    private readonly Dictionary<string, Queue<Func<HttpResponseMessage>>> _routes = new(StringComparer.Ordinal);

    public sealed record Seen(string Method, string PathAndQuery, string? Authorization, string? Accept, string? ApiVersion, string? UserAgent);

    public List<Seen> Requests { get; } = [];

    public FakeGitHub On(string method, string pathAndQuery, HttpStatusCode status, string body = "[]", params (string Name, string Value)[] headers)
    {
        var key = $"{method} {pathAndQuery}";
        if (!_routes.TryGetValue(key, out var queue))
        {
            _routes[key] = queue = new Queue<Func<HttpResponseMessage>>();
        }
        queue.Enqueue(() =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            foreach (var (name, value) in headers)
            {
                response.Headers.TryAddWithoutValidation(name, value);
            }
            return response;
        });
        return this;
    }

    /// <summary>The next request to this route fails as if the network dropped.</summary>
    public FakeGitHub Unreachable(string method, string pathAndQuery)
    {
        var key = $"{method} {pathAndQuery}";
        if (!_routes.TryGetValue(key, out var queue))
        {
            _routes[key] = queue = new Queue<Func<HttpResponseMessage>>();
        }
        queue.Enqueue(() => throw new HttpRequestException("Connection reset by peer"));
        return this;
    }

    /// <summary>A read-only installation token valid for an hour from <paramref name="now"/>.</summary>
    public FakeGitHub WithToken(DateTimeOffset now, string token = "installation-token-1", string permissions = """{"members":"read","metadata":"read"}""") =>
        On("POST", $"/app/installations/{Installation}/access_tokens", HttpStatusCode.Created,
            $$"""{"token":"{{token}}","expires_at":"{{now.AddHours(1):O}}","permissions":{{permissions}}}""");

    public int Count(string method, string path) => Requests.Count(r => r.Method == method && r.PathAndQuery.StartsWith(path, StringComparison.Ordinal));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var pathAndQuery = request.RequestUri!.PathAndQuery;
        Requests.Add(new Seen(
            request.Method.Method, pathAndQuery, request.Headers.Authorization?.ToString(),
            request.Headers.Accept.ToString(), request.Headers.TryGetValues("X-GitHub-Api-Version", out var v) ? v.Single() : null,
            request.Headers.UserAgent.ToString()));

        if (_routes.TryGetValue($"{request.Method.Method} {pathAndQuery}", out var queue) && queue.Count > 0)
        {
            var respond = queue.Count > 1 ? queue.Dequeue() : queue.Peek();
            return Task.FromResult(respond());
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"message":"Not Found"}""") });
    }

    /// <summary>A client on this fake, with an App key generated for the test.</summary>
    public GitHubClient Client(TimeProvider time)
    {
        var path = Path.Combine(Path.GetTempPath(), $"ar-gh-{Guid.NewGuid():N}.pem");
        using (var rsa = RSA.Create(2048))
        {
            File.WriteAllText(path, rsa.ExportRSAPrivateKeyPem());
        }
        try
        {
            var settings = new GitHubSettings { AppId = 7, PrivateKeyPath = path, ApiBaseUrl = new Uri(BaseUrl) };
            return new GitHubClient(new HttpClient(this, disposeHandler: false), GitHubAppKey.Load(path), settings, time);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
