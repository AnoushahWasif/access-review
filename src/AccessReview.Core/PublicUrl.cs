namespace AccessReview.Core;

/// <summary>
/// Where people reach the app (<c>App:PublicUrl</c>). The web app and the worker build every link they hand
/// out from it, never from a request's Host header, which the client controls (#13).
/// </summary>
public static class PublicUrl
{
    public static bool IsValid(Uri? url, bool isDevelopment) =>
        url is { IsAbsoluteUri: true }
        && (url.Scheme == Uri.UriSchemeHttps || (isDevelopment && url.Scheme == Uri.UriSchemeHttp))
        && string.IsNullOrEmpty(url.Query)
        && string.IsNullOrEmpty(url.Fragment);

    public static Uri Link(Uri publicUrl, string pathAndFragment)
    {
        ArgumentNullException.ThrowIfNull(publicUrl);
        return new($"{publicUrl.GetLeftPart(UriPartial.Path).TrimEnd('/')}/{pathAndFragment}");
    }
}
