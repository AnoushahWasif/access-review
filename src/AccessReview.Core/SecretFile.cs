using Microsoft.Extensions.Logging;

namespace AccessReview.Core;

/// <summary>
/// Keys are read from files (SR16), so who else can read those files matters. A key left at mode 644
/// on a shared host is readable by every user and process on it (#69). This warns rather than refuses:
/// a container that runs only this app often needs the file readable by "other", because the file's
/// owner on the host isn't the container's user.
/// </summary>
public static partial class SecretFile
{
    private const UnixFileMode SharedRead = UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    /// <summary>
    /// The group and other read bits set on the file, or null when only its owner can read it. Also null
    /// on Windows, and when the mode can't be read: a missing file is reported by whatever loads it.
    /// Symbolic links are followed, because Kubernetes mounts secrets as links whose own mode is 777.
    /// </summary>
    public static UnixFileMode? SharedReadBits(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || OperatingSystem.IsWindows())
        {
            return null;
        }
        try
        {
            var target = new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path;
            var shared = File.GetUnixFileMode(target) & SharedRead;
            return shared == UnixFileMode.None ? null : shared;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Logs one warning naming the setting, never the path or the contents, if others can read the file.</summary>
    public static void WarnIfShared(ILogger logger, string? path, string setting)
    {
        ArgumentNullException.ThrowIfNull(logger);
        if (SharedReadBits(path) is { } shared)
        {
            LogShared(logger, setting, (shared & UnixFileMode.OtherRead) != 0 ? "every user on the host" : "its group");
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The key file named by {Setting} can be read by {Who}. Run chmod 600 on it, owned by the user this app runs as. " +
            "In a container that runs only this app, such as the local Compose stack, this is expected and can be left.")]
    private static partial void LogShared(ILogger logger, string setting, string who);
}
