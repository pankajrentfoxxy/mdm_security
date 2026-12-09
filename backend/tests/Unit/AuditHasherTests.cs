using Rdc.Modules.Audit;
using Rdc.Platform;

namespace Rdc.UnitTests;

public class AuditHasherTests
{
    private static AuditEvent Event(string prev, string action, string? after = null)
    {
        var e = new AuditEvent
        {
            Id = Guid.Parse("01938a4e-0000-7000-8000-0000000000aa"),
            OccurredAt = AuditHasher.ToMicros(new DateTimeOffset(2026, 12, 9, 3, 0, 0, TimeSpan.Zero).AddTicks(1234567)),
            ActorType = ActorType.User,
            ActorId = "u1",
            Action = action,
            TargetType = "device",
            TargetId = "d1",
            CorrelationId = Guid.Parse("01938a4e-0000-7000-8000-000000000001"),
            After = after,
            PrevHash = prev,
            Hash = "",
        };
        e.Hash = AuditHasher.Compute(prev, e);
        return e;
    }

    [Fact]
    public void Chain_links_and_detects_tampering()
    {
        var a = Event(AuditHasher.Genesis, "device.registered", """{"serial":"ABC","n":1}""");
        var b = Event(a.Hash, "device.updated");
        Assert.Equal(64, a.Hash.Length);
        Assert.Equal(b.Hash, AuditHasher.Compute(a.Hash, b));

        a.After = """{"serial":"XYZ","n":1}""";
        Assert.NotEqual(a.Hash, AuditHasher.Compute(a.PrevHash, a));
    }

    [Fact]
    public void Json_formatting_differences_from_jsonb_do_not_change_hash()
    {
        var a = Event(AuditHasher.Genesis, "x", """{"n": 1.0, "a": "b"}""");
        var stored = Event(AuditHasher.Genesis, "x", """{"a": "b", "n": 1.0}""");
        Assert.Equal(a.Hash, stored.Hash);
    }

    [Fact]
    public void Timestamps_are_truncated_to_postgres_microseconds()
    {
        var t = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(15);
        Assert.Equal(10, AuditHasher.ToMicros(t).UtcTicks % 100);
    }
}
