namespace AccessReview.Web.Auth;

/// <summary>The company's identity provider (#5), any that speaks OpenID Connect. All unset means it's off.</summary>
internal sealed class SsoSettings
{
    /// <summary>The provider's address, for example https://login.microsoftonline.com/{tenant id}/v2.0.</summary>
    public Uri? Authority { get; set; }

    public string? ClientId { get; set; }

    public string? ClientSecretPath { get; set; }

    /// <summary>What the sign-in button calls it, for example "Microsoft".</summary>
    public string? Name { get; set; }

    public bool IsSet =>
        Authority is not null || !string.IsNullOrWhiteSpace(ClientId) || !string.IsNullOrWhiteSpace(ClientSecretPath)
        || !string.IsNullOrWhiteSpace(Name);

    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (Authority is not { IsAbsoluteUri: true } || Authority.Scheme != Uri.UriSchemeHttps
            || Authority.Query.Length > 0 || Authority.Fragment.Length > 0 || Authority.UserInfo.Length > 0)
        {
            problems.Add("Sso:Authority must be the identity provider's https address, with no query or fragment.");
        }
        else if (Authority.Segments is [_, var tenant, ..]
            && tenant.TrimEnd('/').ToUpperInvariant() is "COMMON" or "ORGANIZATIONS")
        {
            problems.Add("Sso:Authority must name one tenant. Microsoft's \"common\" and \"organizations\" accept any company's accounts.");
        }
        if (string.IsNullOrWhiteSpace(ClientId))
        {
            problems.Add("Sso:ClientId must be set.");
        }
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 40)
        {
            problems.Add("Sso:Name must be set, in 40 characters or fewer: it's on the sign-in button.");
        }
        if (string.IsNullOrWhiteSpace(ReadSecret()))
        {
            problems.Add("Sso:ClientSecretPath must name a readable file holding the client secret.");
        }
        return problems;
    }

    public string? ReadSecret()
    {
        try
        {
            return string.IsNullOrWhiteSpace(ClientSecretPath) ? null : File.ReadAllText(ClientSecretPath).Trim();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <param name="Name">What people call the provider, or null when company sign-in is off.</param>
internal sealed record CompanySignIn(string? Name)
{
    public bool Enabled => Name is not null;
}
