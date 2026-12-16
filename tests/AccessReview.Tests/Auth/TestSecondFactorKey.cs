using System.Security.Cryptography;

namespace AccessReview.Tests.Auth;

/// <summary>A second-factor key file for the test run: random each run, like a real one, never committed.</summary>
internal static class TestSecondFactorKey
{
    private static readonly Lazy<string> Written = new(() => Write(RandomNumberGenerator.GetBytes(32)));

    public static string KeyPath => Written.Value;

    /// <summary>A key file with these contents, for tests of bad or different keys.</summary>
    public static string Write(byte[] key) => WriteText(Convert.ToBase64String(key));

    public static string WriteText(string text)
    {
        var path = Path.Combine(Path.GetTempPath(), $"access-review-second-factor-{Guid.NewGuid():N}.key");
        File.WriteAllText(path, text);
        return path;
    }
}
