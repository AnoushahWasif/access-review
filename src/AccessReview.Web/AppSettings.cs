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

    public Uri Link(string pathAndFragment) =>
        new($"{PublicUrl!.GetLeftPart(UriPartial.Path).TrimEnd('/')}/{pathAndFragment}");

    public static bool IsValidPublicUrl(Uri? url, bool isDevelopment) =>
        url is { IsAbsoluteUri: true }
        && (url.Scheme == Uri.UriSchemeHttps || (isDevelopment && url.Scheme == Uri.UriSchemeHttp))
        && string.IsNullOrEmpty(url.Query)
        && string.IsNullOrEmpty(url.Fragment);
}
