using System.Security.Cryptography;
using System.Text;
using AccessReview.Core.Audit;

namespace AccessReview.Tests.Audit;

/// <summary>
/// docs/AUDIT_HASH.md is what an auditor recomputes hashes from, without this code. Its worked
/// example and escaping rules are checked here so the page can't drift from <see cref="AuditHash"/>.
/// </summary>
public sealed class AuditHashDocTests
{
    private const string Canonical =
        """{"action":"campaign_item.reassigned","actor":"01937a6e-0000-7000-8000-000000000001","at":"2026-12-04T09:30:15.123456Z","data":{"from":"01937a6e-0000-7000-8000-000000000002","reason":"Zo\u00EB\u0027s team \u003Cpayments\u003E \u002B on-call \u0026 leads","to":"01937a6e-0000-7000-8000-000000000003"},"id":"0193a1f2-5c3e-7d41-8b2a-6f0e9c1d2a3b","target_id":"0193a1f2-0000-7000-8000-00000000a001","target_type":"campaign_item"}""";

    private const string Hash = "f161c36adc7386e2e8e9157f6dd2623ad61457830219bfb9b01f286ddfab0009";
    private const string PrevHash = "9f2c4e1a7b3d5f6081a2c3e4f5061728394a5b6c7d8e9f0a1b2c3d4e5f607182";

    // As Postgres hands it back from jsonb: its key order, with spaces.
    private const string StoredData =
        """{"to": "01937a6e-0000-7000-8000-000000000003", "from": "01937a6e-0000-7000-8000-000000000002", "reason": "Zoë's team <payments> + on-call & leads"}""";

    private static AuditEvent Example() => new()
    {
        Id = Guid.Parse("0193a1f2-5c3e-7d41-8b2a-6f0e9c1d2a3b"),
        At = new DateTimeOffset(2026, 12, 4, 9, 30, 15, TimeSpan.Zero).AddTicks(1_234_560),
        ActorUserId = Guid.Parse("01937a6e-0000-7000-8000-000000000001"),
        Action = "campaign_item.reassigned",
        TargetType = "campaign_item",
        TargetId = Guid.Parse("0193a1f2-0000-7000-8000-00000000a001"),
        Data = StoredData,
        PrevHash = Convert.FromHexString(PrevHash),
    };

    [Fact]
    public void TheWorkedExampleHashesAsTheDocSays()
    {
        Assert.Equal(Hash, Convert.ToHexStringLower(AuditHash.Compute(Example())));
        // And those are the bytes that were hashed, not just a matching result.
        var input = Convert.FromHexString(PrevHash).Concat(Encoding.UTF8.GetBytes(Canonical)).ToArray();
        Assert.Equal(Hash, Convert.ToHexStringLower(SHA256.HashData(input)));
    }

    [Fact]
    public void TheDocShowsThisExample()
    {
        var doc = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "AUDIT_HASH.md"));

        Assert.Contains(Canonical, doc, StringComparison.Ordinal);
        Assert.Contains($"\"hash\":\"{Hash}\"", doc, StringComparison.Ordinal);
        Assert.Contains($"\"prevHash\":\"{PrevHash}\"", doc, StringComparison.Ordinal);
        Assert.Contains($"\"data\":{StoredData}", doc, StringComparison.Ordinal);
    }

    [Fact]
    public void StringsAreEscapedAsTheDocTableSays()
    {
        Assert.Equal(
            """{"s":"a\u0022\\\b\t\n\f\r\u0026\u0027\u002B\u003C\u003E\u0060\u0001\u007F~z\u00E9\uD83D\uDD12"}""",
            AuditHash.CanonicalData("""{"s":"a\"\\\b\t\n\f\r&'+<>`\u0001\u007f~z\u00e9\ud83d\udd12"}"""));
    }

    [Fact]
    public void KeysSortByUtf16CodeUnit()
    {
        // U+1F512 is D83D DD12, before U+FFFF; by code point it would come after.
        Assert.Equal("""{"\uD83D\uDD12":1,"\uFFFF":2}""", AuditHash.CanonicalData("""{"\uffff":2,"\ud83d\udd12":1}"""));
    }

    [Fact]
    public void MinusZeroIsWrittenAsZero()
    {
        Assert.Equal("""{"n":0}""", AuditHash.CanonicalData("""{"n":-0}"""));
    }

    private static string RepoRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AccessReview.slnx")))
        {
            root = root.Parent;
        }
        Assert.NotNull(root);
        return root.FullName;
    }
}
