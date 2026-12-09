namespace AccessReview.Tests;

/// <summary>
/// A stand-in for the built React app, so tests see the same files on a laptop that has run
/// <c>npm run build</c> and in CI, which hasn't.
/// </summary>
internal static class TestWebRoot
{
    public const string IndexMarker = "<!-- test index -->";
    public const string Script = "/assets/app-abc123.js";

    private static readonly Lazy<string> Folder = new(() =>
    {
        var folder = Directory.CreateTempSubdirectory("access-review-wwwroot-").FullName;
        File.WriteAllText(System.IO.Path.Combine(folder, "index.html"), $"<!doctype html>{IndexMarker}<div id=\"root\"></div>");
        Directory.CreateDirectory(System.IO.Path.Combine(folder, "assets"));
        File.WriteAllText(System.IO.Path.Combine(folder, "assets", "app-abc123.js"), "console.log('app');");
        return folder;
    });

    public static string Path => Folder.Value;
}
