using System.Globalization;
using System.Text.Json;

namespace AccessReview.Core.Audit;

/// <summary>The audit log's last event at some moment, kept outside the database (#4).</summary>
public sealed record AuditAnchor(long Seq, string Hash, DateTimeOffset At);

/// <param name="Anchor">Null if the file couldn't be read as an anchor.</param>
public sealed record AnchorFile(string Name, AuditAnchor? Anchor);

/// <summary>
/// A folder with one small file a day, each holding the log's latest hash. The chain alone can't show that the
/// database's owner rewrote all of it; a hash saved earlier, somewhere they can't write, can.
/// </summary>
public sealed class AuditAnchors(string directory)
{
    private const string Prefix = "audit-head-";
    private const string Extension = ".json";

    /// <summary>Far more than an anchor needs, so a wrong file in the folder isn't read into memory.</summary>
    private const int MaxBytes = 4096;

    private string PathFor(DateOnly day) =>
        Path.Combine(directory, Prefix + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + Extension);

    public bool Has(DateOnly day) => File.Exists(PathFor(day));

    /// <summary>Oldest first. A file that isn't an anchor is listed without one, never skipped.</summary>
    public IReadOnlyList<AnchorFile> Read()
    {
        try
        {
            return [.. Directory.EnumerateFiles(directory, $"{Prefix}*{Extension}")
                .Order(StringComparer.Ordinal)
                .Select(path => new AnchorFile(Path.GetFileName(path), ReadOne(path)))];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The folder itself is gone or closed to us, which has to show up as a problem and not as "no copies".
            return [new AnchorFile(Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)), null)];
        }
    }

    /// <summary>
    /// False if the day already has one: an anchor is never replaced. Two calls at the same moment could still both
    /// succeed, so <see cref="AuditAnchorWriter"/> makes them take turns.
    /// </summary>
    public bool Write(DateOnly day, AuditAnchor anchor)
    {
        var path = PathFor(day);
        // Written aside and moved, so a crash can't leave half an anchor under the real name.
        var draft = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(draft, JsonSerializer.SerializeToUtf8Bytes(anchor, JsonSerializerOptions.Web));
            File.Move(draft, path, overwrite: false);
            return true;
        }
        catch (IOException) when (File.Exists(path))
        {
            return false;
        }
        finally
        {
            File.Delete(draft);
        }
    }

    /// <summary>Why the worker can't keep anchors in this folder, or null if it can.</summary>
    public static string? WriteProblem(string directory)
    {
        try
        {
            var probe = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
            // The folder comes from the server's own settings, never from a request.
            // nosemgrep: csharp.lang.security.filesystem.unsafe-path-combine.unsafe-path-combine
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "App:AnchorDirectory must be an existing folder the worker can write to.";
        }
    }

    private static AuditAnchor? ReadOne(string path)
    {
        try
        {
            if (new FileInfo(path).Length > MaxBytes)
            {
                return null;
            }
            var anchor = JsonSerializer.Deserialize<AuditAnchor>(File.ReadAllBytes(path), JsonSerializerOptions.Web);
            return anchor is { Seq: > 0, Hash.Length: 64 } && anchor.Hash.All(char.IsAsciiHexDigitLower) ? anchor : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
