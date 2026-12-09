using System.Text.Json;
using Json.Schema;
using Microsoft.Extensions.Time.Testing;

namespace Rdc.Agent.Core.Tests;

public class TelemetryTests
{
    private static readonly Dictionary<string, JsonSchema> Schemas = new[] { "heartbeat.v1.schema.json", "inventory.v1.schema.json" }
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

    [Fact]
    public void Inventory_payload_matches_the_shared_allow_list() => AssertValid("inventory.v1.schema.json",
        new InventoryPayload("HP", "Victus 16", "5CD1234XYZ", "HP", "F.20", "Windows 11 Home", "10.0.26100.1",
            new TpmInfo(true, "2.0"), SecureBootState.Enabled, "AMD Ryzen 7", 16L << 30, [new DiskInfo("NVMe 512", 512_110_190_592)],
            [new BitLockerVolume("C:", "off")], false, false, null, true));

    [Fact]
    public void Inventory_without_tpm_or_disks_is_valid() => AssertValid("inventory.v1.schema.json",
        new InventoryPayload("Dell Inc.", "Latitude E7470", "ABC1234", null, null, "Windows 10 Pro", "10.0.19045.5131",
            new TpmInfo(false, null), SecureBootState.Unsupported, null, null, [], [], true, false, false, false));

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
