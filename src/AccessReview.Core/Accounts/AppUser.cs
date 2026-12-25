using Microsoft.AspNetCore.Identity;

namespace AccessReview.Core.Accounts;

/// <summary>A login to this app. Not the same as a person under review, though one can be linked to one.</summary>
public sealed class AppUser : IdentityUser<Guid>
{
    public AppUser()
    {
        Id = Guid.CreateVersion7();
        SecurityStamp = Guid.NewGuid().ToString();
    }

    public string Role { get; set; } = Roles.Member;

    public DateTimeOffset? DisabledAt { get; set; }

    /// <summary>An Admin said this login belongs to nobody in the HR data, so it's never matched by email (#91).</summary>
    public bool NoPerson { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public static class Roles
{
    public const string Admin = "admin";
    public const string Auditor = "auditor";
    public const string Member = "member";

    public static readonly IReadOnlyList<string> All = [Admin, Auditor, Member];
}
