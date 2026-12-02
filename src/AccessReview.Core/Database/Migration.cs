using System.Security.Cryptography;
using System.Text;

namespace AccessReview.Core.Database;

public sealed record Migration(int Version, string Name, string Sql)
{
    // Line endings are normalised first, so a Windows checkout hashes the same as Linux.
    public string Sha256 { get; } =
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Sql.ReplaceLineEndings("\n"))));

    public string FileName => $"{Version:D4}_{Name}.sql";
}
