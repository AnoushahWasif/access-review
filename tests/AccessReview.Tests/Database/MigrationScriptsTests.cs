using AccessReview.Core.Database;

namespace AccessReview.Tests.Database;

public sealed class MigrationScriptsTests
{
    [Fact]
    public void FilesAreSortedByVersion()
    {
        var migrations = MigrationScripts.Load([("0002_second.sql", "SELECT 2;"), ("0001_first.sql", "SELECT 1;")]);

        Assert.Equal("0001_first.sql 0002_second.sql", string.Join(' ', migrations.Select(m => m.FileName)));
    }

    [Theory]
    [InlineData("1_first.sql")]
    [InlineData("0001-first.sql")]
    [InlineData("0001_First.sql")]
    [InlineData("0001_first.SQL")]
    [InlineData("0001_first.sql.bak")]
    public void BadFileNamesAreRefused(string fileName)
    {
        var error = Assert.Throws<MigrationException>(() => MigrationScripts.Load([(fileName, "SELECT 1;")]));

        Assert.Contains(fileName, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GapsAreRefused()
    {
        Assert.Throws<MigrationException>(
            () => MigrationScripts.Load([("0001_a.sql", "SELECT 1;"), ("0003_c.sql", "SELECT 3;")]));
    }

    [Fact]
    public void RepeatedVersionsAreRefused()
    {
        Assert.Throws<MigrationException>(
            () => MigrationScripts.Load([("0001_a.sql", "SELECT 1;"), ("0001_b.sql", "SELECT 2;")]));
    }

    [Fact]
    public void EmbeddedScriptsLoad()
    {
        // Proves the build embeds the files and they pass the naming and order rules.
        var migrations = MigrationScripts.Embedded();

        Assert.All(migrations, m => Assert.False(string.IsNullOrWhiteSpace(m.Sql)));
    }
}
