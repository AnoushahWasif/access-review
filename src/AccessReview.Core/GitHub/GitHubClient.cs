using System.Globalization;
using System.Net;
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

    /// <summary>Tries per request, counting the first: rate-limit waits and server-error retries share it.</summary>
    public const int MaxAttempts = 4;

    /// <summary>
    /// The longest a sync will sit waiting for a rate limit to reset. Past that it fails cleanly and
    /// changes nothing (SR13). Kept under the 5-minute job lease: a longer wait would let another
    /// worker claim the same sync and run it alongside this one, until leases are renewed (#55).
    /// </summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(3);

    /// <summary>GitHub's advice when a secondary limit gives no retry-after: wait at least a minute.</summary>
    public static readonly TimeSpan SecondaryLimitWait = TimeSpan.FromMinutes(1);

    public static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(2);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    /// <summary>How the client waits. Tests swap it to record waits instead of sleeping.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = (wait, token) => Task.Delay(wait, time, token);
    private readonly Dictionary<long, (string Token, DateTimeOffset ExpiresAt)> _tokens = [];

    public async Task<T> GetAsync<T>(long installationId, string path, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(installationId, Url(path), cancellationToken);
        return (await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken))!;
    }

    /// <summary>A call made as the App itself (JWT), not as an installation: for /app/... endpoints.</summary>
    public async Task<T> AppGetAsync<T>(string path, CancellationToken cancellationToken)
    {
        var url = Url(path);
        using var response = await SendRawAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.CreateJwt(settings.AppId, time.GetUtcNow()));
            return request;
        }, cancellationToken);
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

            var url = Url($"app/installations/{installationId}/access_tokens");
            HttpResponseMessage response;
            try
            {
                response = await SendRawAsync(() =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Post, url);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.CreateJwt(settings.AppId, time.GetUtcNow()));
                    return request;
                }, cancellationToken);
            }
            catch (GitHubException e) when (e.Status == HttpStatusCode.Unauthorized)
            {
                throw new GitHubException(
                    "GitHub refused the App's credentials. Check GitHub:AppId, that the key file is the App's current key, and that this server's clock is right.",
                    e);
            }
            catch (GitHubException e) when (e.Status == HttpStatusCode.NotFound)
            {
                throw new GitHubException("The GitHub App isn't installed on this organisation any more. Install it again, then sync.", e);
            }
            using var owned = response;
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
        return await SendRawAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return request;
        }, cancellationToken);
    }

    /// <summary>
    /// Sends a request built fresh for each try, waiting out rate limits and retrying server errors
    /// (threat D2). Anything else, or running out of tries, is a <see cref="GitHubException"/>.
    /// </summary>
    private async Task<HttpResponseMessage> SendRawAsync(Func<HttpRequestMessage> build, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = build();
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", ApiVersion);
            request.Headers.UserAgent.ParseAdd("access-review");
            var what = $"{request.Method} {request.RequestUri?.AbsolutePath}";

            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, cancellationToken);
            }
            catch (HttpRequestException e)
            {
                if (attempt == MaxAttempts)
                {
                    throw new GitHubException($"Couldn't reach GitHub for {what} after {MaxAttempts} tries.", e);
                }
                await Delay(Backoff(attempt), cancellationToken);
                continue;
            }
            if (response.IsSuccessStatusCode)
            {
                return response;
            }

            var status = response.StatusCode;
            var (wait, reason) = await RetryAfterAsync(response, attempt, cancellationToken);
            response.Dispose();
            if (wait is null || attempt == MaxAttempts)
            {
                // The path only: the token is in a header, never in the URL or this message.
                throw new GitHubException(
                    string.Create(CultureInfo.InvariantCulture, $"GitHub answered {(int)status} to {what}.{(reason is null ? "" : " " + reason)}"),
                    status);
            }
            await Delay(wait.Value, cancellationToken);
        }
    }

    /// <summary>How long to wait before trying again, or null if this response isn't worth retrying.</summary>
    private async Task<(TimeSpan? Wait, string? Reason)> RetryAfterAsync(
        HttpResponseMessage response, int attempt, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        if (status >= 500)
        {
            return (Backoff(attempt), null);
        }
        if (status is not (403 or 429))
        {
            return (null, null);
        }

        TimeSpan wait;
        if (response.Headers.RetryAfter is { } retryAfter)
        {
            // A secondary limit: GitHub says exactly how long.
            wait = retryAfter.Delta ?? (retryAfter.Date is { } date ? date - time.GetUtcNow() : SecondaryLimitWait);
        }
        else if (Header(response, "x-ratelimit-remaining") == "0"
            && long.TryParse(Header(response, "x-ratelimit-reset"), NumberStyles.None, CultureInfo.InvariantCulture, out var reset))
        {
            // The primary hourly limit: wait for the reset, plus a second for clock edges.
            wait = DateTimeOffset.FromUnixTimeSeconds(reset) - time.GetUtcNow() + TimeSpan.FromSeconds(1);
        }
        else if (status == 429
            || (await response.Content.ReadAsStringAsync(cancellationToken)).Contains("secondary rate limit", StringComparison.OrdinalIgnoreCase))
        {
            wait = SecondaryLimitWait;
        }
        else
        {
            // A plain 403: missing permission, not a limit. Retrying won't change it.
            return (null, null);
        }

        if (wait < TimeSpan.Zero)
        {
            wait = TimeSpan.Zero;
        }
        if (wait > MaxWait)
        {
            var at = (time.GetUtcNow() + wait).ToString("u", CultureInfo.InvariantCulture);
            return (null, $"Rate limited until {at}; the sync stopped and changed nothing. Run it again after that.");
        }
        return (wait, null);
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    /// <summary>2 s, 4 s, 8 s.</summary>
    private static TimeSpan Backoff(int attempt) => FirstBackoff * Math.Pow(2, attempt - 1);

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
