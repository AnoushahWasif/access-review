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

    /// <summary>
    /// Whether closing early, reassigning items, and giving someone the Admin or Auditor role need a second
    /// Admin (#3). A setting on the server and not in the app, so an Admin can't switch it off.
    /// </summary>
    public bool RequireApproval { get; set; }

    /// <summary>
    /// A folder where the worker saves the audit log's latest hash each day, and the chain check reads it back (#4).
    /// It only proves something if whoever owns the database can't write there. Unset means none are kept.
    /// </summary>
    public string? AnchorDirectory { get; set; }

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
        Core.PublicUrl.Link(PublicUrl!, pathAndFragment);
}
