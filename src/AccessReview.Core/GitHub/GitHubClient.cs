using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AccessReview.Core.GitHub;

/// <summary>
/// The few GitHub REST calls a sync needs, on a plain HttpClient (decision 16). One instance per
/// process: it caches installation tokens.
/// </summary>
public sealed partial class GitHubClient(HttpClient http, GitHubAppKey key, GitHubSettings settings, TimeProvider time)
    : IDisposable
{
    public const string ApiVersion = "2022-11-28";
    public const int PageSize = 100;

    /// <summary>100 pages of 100: 10,000 items in one listing is far past this app's size, and a loop guard.</summary>
    public const int MaxPages = 100;

    /// <summary>Renew a token this long before GitHub says it expires, so a long sync doesn't hit the edge.</summary>
    public static readonly TimeSpan TokenMargin = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly Dictionary<long, (string Token, DateTimeOffset ExpiresAt)> _tokens = [];

    public async Task<T> GetAsync<T>(long installationId, string path, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(installationId, Url(path), cancellationToken);
        return (await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken))!;
    }

    /// <summary>Every item of a listing, following <c>Link: rel="next"</c> up to <see cref="MaxPages"/>.</summary>
    public async IAsyncEnumerable<T> ListAsync<T>(
        long installationId, string path, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var next = Url(path + (path.Contains('?', StringComparison.Ordinal) ? "&" : "?") + $"per_page={PageSize}");
        for (var page = 1; next is not null; page++)
        {
            if (page > MaxPages)
            {
                throw new GitHubException($"{path} has more than {MaxPages} pages; stopping rather than syncing part of it.");
            }
            List<T> items;
            using (var response = await SendAsync(installationId, next, cancellationToken))
            {
                items = (await response.Content.ReadFromJsonAsync<List<T>>(Json, cancellationToken))!;
                next = NextPage(response);
            }
            foreach (var item in items)
            {
                yield return item;
            }
        }
    }

    /// <summary>An installation token, from the cache while it has more than <see cref="TokenMargin"/> left.</summary>
    public async Task<string> InstallationTokenAsync(long installationId, CancellationToken cancellationToken)
    {
        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            var now = time.GetUtcNow();
            if (_tokens.TryGetValue(installationId, out var cached) && cached.ExpiresAt - TokenMargin > now)
            {
                return cached.Token;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, Url($"app/installations/{installationId}/access_tokens"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.CreateJwt(settings.AppId, now));
            using var response = await SendRawAsync(request, cancellationToken);
            var body = (await response.Content.ReadFromJsonAsync<InstallationToken>(Json, cancellationToken))!;

            // The app is read-only by design (decision 4, SR16). An installation that grants more
            // was set up wrongly, and the sync shouldn't run with power it doesn't need.
            var writable = body.Permissions?.Where(p => p.Value != "read").Select(p => p.Key).ToList() ?? [];
            if (writable.Count > 0)
            {
                throw new GitHubException(
                    $"The GitHub App has more than read access ({string.Join(", ", writable)}). Set every permission to read-only and reinstall.");
            }
            _tokens[installationId] = (body.Token, body.ExpiresAt);
            return body.Token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<HttpResponseMessage> SendAsync(long installationId, Uri url, CancellationToken cancellationToken)
    {
        var token = await InstallationTokenAsync(installationId, cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await SendRawAsync(request, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", ApiVersion);
        request.Headers.UserAgent.ParseAdd("access-review");
        var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var status = response.StatusCode;
            response.Dispose();
            // The path only: query strings can carry ids, and the request never holds the token in the URL.
            throw new GitHubException(
                string.Create(CultureInfo.InvariantCulture, $"GitHub answered {(int)status} to {request.Method} {request.RequestUri?.AbsolutePath}."),
                status);
        }
        return response;
    }

    public void Dispose() => _tokenLock.Dispose();

    private Uri Url(string path) => new(settings.ApiBaseUrl, path.TrimStart('/'));

    /// <summary>The next page from the Link header, only if it's on the same API host: it will carry our token.</summary>
    private Uri? NextPage(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Link", out var links))
        {
            return null;
        }
        foreach (Match match in LinkPart().Matches(string.Join(",", links)))
        {
            if (match.Groups["rel"].Value != "next")
            {
                continue;
            }
            var next = new Uri(match.Groups["url"].Value, UriKind.Absolute);
            if (next.Scheme != settings.ApiBaseUrl.Scheme
                || !string.Equals(next.Authority, settings.ApiBaseUrl.Authority, StringComparison.OrdinalIgnoreCase))
            {
                throw new GitHubException("GitHub's next-page link points at another host; not following it with our token.");
            }
            return next;
        }
        return null;
    }

    [GeneratedRegex(@"<(?<url>[^>]+)>\s*;\s*rel=""(?<rel>[a-z]+)""")]
    private static partial Regex LinkPart();

    internal sealed record InstallationToken(string Token, DateTimeOffset ExpiresAt, Dictionary<string, string>? Permissions);
}
