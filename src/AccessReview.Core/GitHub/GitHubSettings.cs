namespace AccessReview.Core.GitHub;

/// <summary>The <c>GitHub</c> configuration section. The key is a file path, never the key itself (SR16).</summary>
public sealed class GitHubSettings
{
    public long AppId { get; set; }

    /// <summary>
    /// Path to the App's private key (.pem). A file rather than an environment variable: a PEM in
    /// the environment ends up in process listings, crash dumps and "print the config" debugging.
    /// </summary>
    public string? PrivateKeyPath { get; set; }

    /// <summary>github.com by default; a GitHub Enterprise Server URL ends in /api/v3/.</summary>
    public Uri ApiBaseUrl { get; set; } = new("https://api.github.com/");

    /// <summary>Everything wrong with these settings, as messages that never include the key.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (AppId <= 0)
        {
            problems.Add("GitHub:AppId must be the App's numeric id.");
        }
        if (string.IsNullOrWhiteSpace(PrivateKeyPath))
        {
            problems.Add("GitHub:PrivateKeyPath must point to the App's private key file.");
        }
        else if (!File.Exists(PrivateKeyPath))
        {
            problems.Add("GitHub:PrivateKeyPath points to a file that doesn't exist.");
        }
        if (ApiBaseUrl is not { IsAbsoluteUri: true } || ApiBaseUrl.Scheme != Uri.UriSchemeHttps
            || !ApiBaseUrl.AbsolutePath.EndsWith('/'))
        {
            problems.Add("GitHub:ApiBaseUrl must be an https URL ending in '/'.");
        }
        return problems;
    }
}
