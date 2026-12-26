namespace AccessReview.Web;

internal sealed class AppSettings
{
    /// <summary>
    /// Where people reach the app. Every link the app hands out is built from this, never from
    /// the request's Host header, which the client controls (#13).
    /// </summary>
    public Uri? PublicUrl { get; set; }

    /// <summary>An IANA id such as "Asia/Karachi" for the organisation's calendar dates. Unset is UTC.</summary>
    public string? TimeZone { get; set; }

    /// <summary>
    /// A file holding the key that seals TOTP keys and hashes recovery codes (#29). It stays outside the database,
    /// so a copy of the database alone doesn't give anyone a second factor. Losing it means everyone re-enrols.
    /// </summary>
    public string? SecondFactorKeyPath { get; set; }

    /// <summary>
    /// Keys replaced by the one above, still used to read what they sealed (#188). Once reseal-second-factor has
    /// moved everything to the current key, they can go.
    /// </summary>
    public string[] OldSecondFactorKeyPaths { get; set; } = [];

    /// <summary>
    /// Addresses or CIDR networks of the proxies in front of the app. Only these may say, through forwarded
    /// headers, which client and scheme a request really came from (#12). Empty when Kestrel faces clients directly.
    /// </summary>
    public string[] TrustedProxies { get; set; } = [];

    public static bool IsValidSecondFactorKey(string? path)
    {
        try
        {
            Auth.SecondFactorSecrets.Load(path);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public Uri Link(string pathAndFragment) =>
        new($"{PublicUrl!.GetLeftPart(UriPartial.Path).TrimEnd('/')}/{pathAndFragment}");

    public static bool IsValidPublicUrl(Uri? url, bool isDevelopment) =>
        url is { IsAbsoluteUri: true }
        && (url.Scheme == Uri.UriSchemeHttps || (isDevelopment && url.Scheme == Uri.UriSchemeHttp))
        && string.IsNullOrEmpty(url.Query)
        && string.IsNullOrEmpty(url.Fragment);
}
