using System.Text.Json;
using Json.Schema;
using Microsoft.Extensions.Time.Testing;

namespace Rdc.Agent.Core.Tests;

public class TelemetryTests
{
    private static readonly Dictionary<string, JsonSchema> Schemas = new[] { "heartbeat.v1.schema.json", "inventory.v1.schema.json", "inventory.v2.schema.json" }
        .ToDictionary(n => n, n => JsonSchema.FromText(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schemas", n))));

    private static JsonSchema Schema(string name) => Schemas[name];

    private static void AssertValid(string schema, object payload)
    {
        var json = JsonSerializer.SerializeToElement(payload, Wire.Json);
        var r = Schema(schema).Evaluate(json, new EvaluationOptions { OutputFormat = OutputFormat.List, RequireFormatValidation = true });
        Assert.True(r.IsValid, json + "\n" + string.Join("\n", (r.Details ?? []).Where(d => d.Errors is not null)
            .Select(d => $"{d.InstanceLocation}: {string.Join(",", d.Errors!.Values)}")));
    }

    internal static HeartbeatPayload Hb(DateTimeOffset at) =>
        new("1.0.0", "Windows 11 Pro", "10.0.22631.4460", 3600, PowerSource.Battery, null, NetworkType.None, ServiceHealth.Healthy, null, at);

    [Fact]
    public void Heartbeat_payload_matches_the_shared_allow_list() => AssertValid("heartbeat.v1.schema.json", Hb(DateTimeOffset.UtcNow));

    private static readonly Guid Device = Guid.Parse("0194f3a2-7c1e-7b4d-9a61-5e2f8c0d1b99");

    internal static InventoryPayload Inv(Components? c = null, Posture? p = null) =>
        new("HP", "Victus 16", "5CD1234XYZ", "HP", "F.20", "Windows 11 Home", "10.0.26100.1",
            new TpmInfo(true, "2.0"), SecureBootState.Enabled, "AMD Ryzen 7", 16L << 30, [new DiskInfo("NVMe 512", 512_110_190_592)],
            [new BitLockerVolume("C:", "off")], false, false, null, true,
            c ?? new Components(
                [new DiskComponent("S5GXNF0R123456", "Samsung PM991 512GB", 512_110_190_592, DiskBus.Nvme, ComponentHealth.Healthy)],
                [new MemoryComponent("12AB34CD", "DIMM 0", 8L << 30, "Samsung", "M471A1K43DB1"), new MemoryComponent(null, "DIMM 1", 8L << 30, null, null)],
                [new BatteryComponent("1234", 70_000, 61_000, 212)], new Baseboard("HP", "8A3E", "PKBVA0ABC123"),
                [Components.NicId(Device, "00-1A-2B-3C-4D-5E")]),
            p ?? new Posture(Toggle.On, Toggle.On, DateTimeOffset.Parse("2026-12-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture), false,
                DateTimeOffset.Parse("2026-12-09T03:00:00Z", System.Globalization.CultureInfo.InvariantCulture), false));

    [Fact]
    public void Inventory_payload_matches_the_shared_allow_list() => AssertValid("inventory.v2.schema.json", Inv());

    [Fact]
    public void Inventory_of_a_desktop_without_battery_tpm_or_readable_posture_is_valid() => AssertValid("inventory.v2.schema.json",
        Inv(new Components([], [], [], null, []), new Posture(Toggle.Unknown, Toggle.Unknown, null, null, null, true)));

    [Fact]
    public void Nic_ids_are_keyed_hashes_never_the_mac()
    {
        var a = Components.NicId(Device, "00-1A-2B-3C-4D-5E");
        Assert.Equal(a, Components.NicId(Device, "00:1a:2b:3c:4d:5e")); // same adapter, any notation
        Assert.NotEqual(a, Components.NicId(Guid.NewGuid(), "00-1A-2B-3C-4D-5E")); // not linkable across devices
        Assert.DoesNotContain("1a2b3c", a, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("1A2B3C4D5E", JsonSerializer.Serialize(Inv(), Wire.Json), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("To be filled by O.E.M.", null)]
    [InlineData("00000000", null)]
    [InlineData("  ", null)]
    [InlineData("Default string", null)]
    [InlineData(" S5GXNF0R123456 ", "S5GXNF0R123456")]
    public void Placeholder_serials_count_as_missing(string raw, string? expected) => Assert.Equal(expected, Components.CleanSerial(raw));

    [Theory]
    [InlineData(600, 30)]
    [InlineData(60, 30)]     // clamped up to 5 min
    [InlineData(3600, 30)]   // clamped down to 15 min
    [InlineData(600, 90)]    // jitter capped at 50 %
    public void Heartbeat_delay_stays_within_bounds(int interval, int jitter)
    {
        foreach (var s in new[] { 0.0, 0.5, 0.999 })
        {
            var d = Schedule.NextHeartbeat(interval, jitter, s);
            Assert.InRange(d.TotalSeconds, 150, 1350);
        }
        Assert.Equal(TimeSpan.FromSeconds(600 * 0.7), Schedule.NextHeartbeat(600, 30, 0));
        Assert.Equal(TimeSpan.FromSeconds(600), Schedule.NextHeartbeat(600, 30, 0.5));
    }

    [Fact]
    public void Backoff_grows_and_is_capped()
    {
        Assert.Equal(30, Schedule.Backoff(1, 0.9999).TotalSeconds, 0.1);
        Assert.Equal(120, Schedule.Backoff(3, 0.9999).TotalSeconds, 0.1);
        Assert.Equal(900, Schedule.Backoff(50, 0.9999).TotalSeconds, 0.1);
        Assert.Equal(5, Schedule.Backoff(50, 0).TotalSeconds); // never a hot loop
    }

    [Fact]
    public void Queue_keeps_24_hours_and_survives_restart()
    {
        var path = Path.Combine(Path.GetTempPath(), $"rdc-q-{Guid.NewGuid()}.gz");
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-09T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var q = new HeartbeatQueue(path, clock);
        var a = Hb(clock.GetUtcNow());
        clock.Advance(TimeSpan.FromHours(1));
        var b = Hb(clock.GetUtcNow());
        q.Enqueue(a);
        q.Enqueue(b);

        var reopened = new HeartbeatQueue(path, clock);
        Assert.Equal([a.AgentClock, b.AgentClock], reopened.Peek().Select(h => h.AgentClock));

        reopened.Remove([a]);
        Assert.Equal([b.AgentClock], reopened.Peek().Select(h => h.AgentClock));

        clock.Advance(TimeSpan.FromHours(24) + TimeSpan.FromSeconds(1));
        Assert.Empty(reopened.Peek());
        File.Delete(path);
    }

    [Fact]
    public void Corrupt_queue_is_dropped_not_fatal()
    {
        var path = Path.Combine(Path.GetTempPath(), $"rdc-q-{Guid.NewGuid()}.gz");
        File.WriteAllText(path, "not gzip");
        var q = new HeartbeatQueue(path, TimeProvider.System);
        Assert.Empty(q.Peek());
        q.Enqueue(Hb(DateTimeOffset.UtcNow));
        Assert.Single(q.Peek());
        File.Delete(path);
    }
}
