using System.Security.Cryptography;
using System.Text;

namespace AccessReview.Core.Database;

public sealed record Migration(int Version, string Name, string Sql)
{
    // Computed on every read, not stored: a stored value would be copied unchanged by a `with`
    // expression that edits Sql, and the copy would claim the old file's hash.
    // Line endings are normalised first, so a Windows checkout hashes the same as Linux.
    public string Sha256 =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Sql.ReplaceLineEndings("\n"))));

    public string FileName => $"{Version:D4}_{Name}.sql";
}
