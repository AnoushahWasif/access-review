namespace AccessReview.Web.Auth;

/// <summary>
/// The named policies an endpoint can require (decision 10). Anything else is either marked
/// AllowAnonymous on purpose or falls back to "signed in"; the inventory test enforces this.
/// </summary>
internal static class Policies
{
    public const string SignedIn = "signed-in";
    public const string Admin = "admin";
    public const string AdminOrAuditor = "admin-or-auditor";

    /// <summary>Anyone who may decide items: Admins and Members. Auditors change nothing.</summary>
    public const string Reviewer = "reviewer";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        SignedIn, Admin, AdminOrAuditor, Reviewer,
    };
}
