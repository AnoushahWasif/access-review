using AccessReview.Core;
using Microsoft.Extensions.Logging;

namespace AccessReview.Tests;

public sealed class SecretFileTests : IDisposable
{
    private const UnixFileMode Owner = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly string _folder = Directory.CreateTempSubdirectory("ar-secret-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Key(UnixFileMode mode)
    {
        var path = Path.Combine(_folder, $"{Guid.NewGuid():N}.key");
        File.WriteAllText(path, "not a real key");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, mode);
        }
        return path;
    }

    private static void SkipOnWindows()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("File modes are a Unix thing; CI runs these on Linux.");
        }
    }

    [Fact]
    public void AnOwnerOnlyFileIsFine()
    {
        SkipOnWindows();
        Assert.Null(SecretFile.SharedReadBits(Key(Owner)));
        Assert.Null(SecretFile.SharedReadBits(Key(UnixFileMode.UserRead)));
    }

    [Fact]
    public void GroupOrOtherReadIsReported()
    {
        SkipOnWindows();
        Assert.Equal(UnixFileMode.GroupRead | UnixFileMode.OtherRead,
            SecretFile.SharedReadBits(Key(Owner | UnixFileMode.GroupRead | UnixFileMode.OtherRead)));
        Assert.Equal(UnixFileMode.GroupRead, SecretFile.SharedReadBits(Key(Owner | UnixFileMode.GroupRead)));
        Assert.Equal(UnixFileMode.OtherRead, SecretFile.SharedReadBits(Key(UnixFileMode.UserRead | UnixFileMode.OtherRead)));
    }

    [Fact]
    public void OnlyReadBitsCount()
    {
        SkipOnWindows();
        // Others can't read it; write without read leaks nothing.
        Assert.Null(SecretFile.SharedReadBits(Key(Owner | UnixFileMode.GroupWrite | UnixFileMode.OtherExecute)));
    }

    [Fact]
    public void LinksAreJudgedByTheFileTheyPointTo()
    {
        SkipOnWindows();
        // The Kubernetes layout: key -> ..data/key, where the link itself is 777.
        var tight = Path.Combine(_folder, "tight");
        File.CreateSymbolicLink(tight, Key(Owner));
        var loose = Path.Combine(_folder, "loose");
        File.CreateSymbolicLink(loose, Key(Owner | UnixFileMode.OtherRead));
        var chained = Path.Combine(_folder, "chained");
        File.CreateSymbolicLink(chained, loose);

        Assert.Null(SecretFile.SharedReadBits(tight));
        Assert.Equal(UnixFileMode.OtherRead, SecretFile.SharedReadBits(loose));
        Assert.Equal(UnixFileMode.OtherRead, SecretFile.SharedReadBits(chained));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NoPathIsNotAWarning(string? path)
    {
        Assert.Null(SecretFile.SharedReadBits(path));
    }

    [Fact]
    public void AMissingFileOrBrokenLinkIsLeftToTheLoader()
    {
        Assert.Null(SecretFile.SharedReadBits(Path.Combine(_folder, "missing.key")));
        if (!OperatingSystem.IsWindows())
        {
            var broken = Path.Combine(_folder, "broken");
            File.CreateSymbolicLink(broken, Path.Combine(_folder, "gone.key"));
            Assert.Null(SecretFile.SharedReadBits(broken));
        }
    }

    [Fact]
    public void TheWarningNamesTheSettingButNotThePath()
    {
        SkipOnWindows();
        var logger = new ListLogger();
        var path = Key(Owner | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        SecretFile.WarnIfShared(logger, path, "GitHub:PrivateKeyPath");

        var (level, message) = Assert.Single(logger.Lines);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains("GitHub:PrivateKeyPath", message, StringComparison.Ordinal);
        Assert.Contains("every user on the host", message, StringComparison.Ordinal);
        Assert.Contains("chmod 600", message, StringComparison.Ordinal);
        Assert.DoesNotContain(path, message, StringComparison.Ordinal);
        Assert.DoesNotContain(_folder, message, StringComparison.Ordinal);
    }

    [Fact]
    public void GroupOnlyIsWordedAsTheGroup()
    {
        SkipOnWindows();
        var logger = new ListLogger();

        SecretFile.WarnIfShared(logger, Key(Owner | UnixFileMode.GroupRead), "App:SecondFactorKeyPath");

        Assert.Contains("can be read by its group", Assert.Single(logger.Lines).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NothingIsLoggedForAPrivateFile()
    {
        SkipOnWindows();
        var logger = new ListLogger();

        SecretFile.WarnIfShared(logger, Key(Owner), "App:SecondFactorKeyPath");
        SecretFile.WarnIfShared(logger, null, "Kestrel:Certificates:Default:KeyPath");

        Assert.Empty(logger.Lines);
    }

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add((logLevel, formatter(state, exception)));
    }
}
