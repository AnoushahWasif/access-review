namespace AccessReview.Web;

/// <summary>Only here so startup can refuse to run without a database (checked at start, not on first use).</summary>
internal sealed class DatabaseSettings
{
    public string? App { get; set; }
}
