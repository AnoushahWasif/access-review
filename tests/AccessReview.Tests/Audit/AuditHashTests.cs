using System.Security.Cryptography;
using System.Text;
using AccessReview.Core.Audit;

namespace AccessReview.Tests.Audit;

public sealed class AuditHashTests
{
    private static readonly Guid EventId = Guid.Parse("01937a6e-6b8c-7c2f-9a41-3f1d2e8b5c10");
    private static readonly Guid Actor = Guid.Parse("01937a6e-0000-7000-8000-000000000001");
    private static readonly Guid Target = Guid.Parse("01937a6e-0000-7000-8000-000000000002");

    private static AuditEvent Event(string data = """{"role":"auditor"}""", byte[]? prev = null) => new()
    {
        Id = EventId,
        At = new DateTimeOffset(2026, 12, 4, 9, 30, 15, TimeSpan.Zero).AddTicks(1_234_567),
        ActorUserId = Actor,
        Action = "user.role_changed",
        TargetType = "user",
        TargetId = Target,
        Data = data,
        PrevHash = prev ?? AuditHash.Genesis(),
        Hash = [],
    };

    [Fact]
    public void TheHashedBytesAreExactlyTheDocumentedForm()
    {
        // Written out by hand: if this changes, every existing chain stops verifying.
        const string canonical =
            """{"action":"user.role_changed","actor":"01937a6e-0000-7000-8000-000000000001","at":"2026-12-04T09:30:15.123456Z","data":{"role":"auditor"},"id":"01937a6e-6b8c-7c2f-9a41-3f1d2e8b5c10","target_id":"01937a6e-0000-7000-8000-000000000002","target_type":"user"}""";
        var expected = SHA256.HashData(new byte[32].Concat(Encoding.UTF8.GetBytes(canonical)).ToArray());

        Assert.Equal(expected, AuditHash.Compute(Event()));
    }

    [Fact]
    public void KeyOrderAndSpacingDoNotChangeTheHash()
    {
        var a = AuditHash.Compute(Event("""{"b":1,"a":{"y":true,"x":null},"c":["z","y"]}"""));
        // The form Postgres hands back from jsonb: its own key order and spacing.
        var b = AuditHash.Compute(Event("""{"a": {"x": null, "y": true}, "b": 1, "c": ["z", "y"]}"""));

        Assert.Equal(a, b);
    }

    [Fact]
    public void ArrayOrderDoesChangeTheHash()
    {
        Assert.NotEqual(
            AuditHash.Compute(Event("""{"c":["z","y"]}""")),
            AuditHash.Compute(Event("""{"c":["y","z"]}""")));
    }

    [Fact]
    public void EveryFieldAndThePreviousHashAreCovered()
    {
        var original = Event();
        var baseline = AuditHash.Compute(original);
        var prev = AuditHash.Genesis();
        prev[31] = 1;
        AuditEvent[] changed =
        [
            new() { Id = Guid.CreateVersion7(), At = original.At, ActorUserId = original.ActorUserId, Action = original.Action, TargetType = original.TargetType, TargetId = original.TargetId, Data = original.Data, PrevHash = original.PrevHash, Hash = [] },
            new() { Id = original.Id, At = original.At.AddSeconds(1), ActorUserId = original.ActorUserId, Action = original.Action, TargetType = original.TargetType, TargetId = original.TargetId, Data = original.Data, PrevHash = original.PrevHash, Hash = [] },
            new() { Id = original.Id, At = original.At, ActorUserId = null, Action = original.Action, TargetType = original.TargetType, TargetId = original.TargetId, Data = original.Data, PrevHash = original.PrevHash, Hash = [] },
            new() { Id = original.Id, At = original.At, ActorUserId = original.ActorUserId, Action = "user.disabled", TargetType = original.TargetType, TargetId = original.TargetId, Data = original.Data, PrevHash = original.PrevHash, Hash = [] },
            new() { Id = original.Id, At = original.At, ActorUserId = original.ActorUserId, Action = original.Action, TargetType = "invitation", TargetId = original.TargetId, Data = original.Data, PrevHash = original.PrevHash, Hash = [] },
            new() { Id = original.Id, At = original.At, ActorUserId = original.ActorUserId, Action = original.Action, TargetType = original.TargetType, TargetId = null, Data = original.Data, PrevHash = original.PrevHash, Hash = [] },
            new() { Id = original.Id, At = original.At, ActorUserId = original.ActorUserId, Action = original.Action, TargetType = original.TargetType, TargetId = original.TargetId, Data = """{"role":"admin"}""", PrevHash = original.PrevHash, Hash = [] },
            new() { Id = original.Id, At = original.At, ActorUserId = original.ActorUserId, Action = original.Action, TargetType = original.TargetType, TargetId = original.TargetId, Data = original.Data, PrevHash = prev, Hash = [] },
        ];

        foreach (var e in changed)
        {
            Assert.NotEqual(baseline, AuditHash.Compute(e));
        }
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("{\"a\":1,\"a\":2}")]
    [InlineData("{\"a\":1.5}")]
    [InlineData("{\"a\":1.0}")]
    [InlineData("{\"a\":1e2}")]
    [InlineData("{\"a\":\"x\\u0000y\"}")]
    [InlineData("{\"a\\u0000\":1}")]
    [InlineData("{\"a\":")]
    [InlineData("")]
    public void DataThatWouldNotSurviveJsonbIsRefused(string data)
    {
        Assert.Throws<ArgumentException>(() => AuditHash.CanonicalData(data));
    }

    [Fact]
    public void LargeWholeNumbersAndUnicodeAreFine()
    {
        Assert.Equal("""{"n":-9223372036854775808,"s":"café 🔒"}""",
            AuditHash.CanonicalData("""{"s":"café 🔒","n":-9223372036854775808}"""));
    }

    [Fact]
    public void TimestampsKeepMicrosecondsOnly()
    {
        var at = new DateTimeOffset(2026, 12, 4, 9, 30, 15, TimeSpan.FromHours(5)).AddTicks(1_234_567);

        var truncated = AuditHash.Truncate(at);

        Assert.Equal(at.UtcTicks - 7, truncated.UtcTicks);
        Assert.Equal(TimeSpan.Zero, truncated.Offset);
    }

    [Fact]
    public void APrevHashOfTheWrongSizeIsRefused()
    {
        Assert.Throws<ArgumentException>(() => AuditHash.Compute(Event(prev: new byte[31])));
    }
}
