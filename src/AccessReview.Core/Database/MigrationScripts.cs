using System.Globalization;
using System.Text.RegularExpressions;

namespace AccessReview.Core.Database;

public static partial class MigrationScripts
{
    private const string ResourcePrefix = "migrations/";

    [GeneratedRegex(@"^(\d{4})_([a-z0-9_]+)\.sql$")]
    private static partial Regex FileNamePattern();

    public static IReadOnlyList<Migration> Embedded()
    {
        var assembly = typeof(MigrationScripts).Assembly;
        var files = new List<(string, string)>();
        foreach (var resource in assembly.GetManifestResourceNames())
        {
            if (!resource.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            {
                continue;
            }
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream);
            files.Add((resource[ResourcePrefix.Length..], reader.ReadToEnd()));
        }
        return Load(files);
    }

    public static IReadOnlyList<Migration> Load(IEnumerable<(string FileName, string Sql)> files)
    {
        ArgumentNullException.ThrowIfNull(files);

        var migrations = new List<Migration>();
        foreach (var (fileName, sql) in files)
        {
            var match = FileNamePattern().Match(fileName);
            if (!match.Success)
            {
                throw new MigrationException(
                    $"Migration file '{fileName}' must be named like 0001_short_name.sql.");
            }
            var version = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            migrations.Add(new Migration(version, match.Groups[2].Value, sql));
        }

        migrations.Sort((a, b) => a.Version.CompareTo(b.Version));
        for (var i = 0; i < migrations.Count; i++)
        {
            if (migrations[i].Version != i + 1)
            {
                throw new MigrationException(
                    $"Migration versions must run 1, 2, 3... with no gaps or repeats, but position {i + 1} is {migrations[i].FileName}.");
            }
        }
        return migrations;
    }
}
