using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Crypto;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Modules.Telemetry;

internal static class TelemetryRegistration
{
    public static void Register(IServiceCollection s)
    {
        s.AddScoped<ITelemetryQuery, TelemetryQuery>();
        s.AddHostedService<HeartbeatPartitionJob>();
    }
}

internal static class TelemetryEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/agents/heartbeat", PostHeartbeat).Accepts<JsonObject>("application/json")
            .Produces<HeartbeatResponse>().ProducesProblem(400).ProducesProblem(401)
            .AgentEndpoint().WithTags("Agent").WithSummary("Allow-listed heartbeat. Device identity comes from the client certificate only.");
        app.MapPost("/v1/agents/heartbeat/backlog", PostBacklog).Accepts<JsonArray>("application/json")
            .Produces(202).ProducesProblem(400)
            .AgentEndpoint().WithTags("Agent").WithSummary("Flush of heartbeats queued while offline (max 24 h). Never changes presence.");
        app.MapPost("/v1/agents/inventory", PostInventory).Accepts<JsonObject>("application/json")
            .Produces(202).ProducesProblem(400).ProducesProblem(409)
            .AgentEndpoint().WithTags("Agent").WithSummary("Allow-listed inventory snapshot; stored only when it changed.");
    }

    private static async Task<IResult> PostHeartbeat(HttpRequest request, DeviceContext device, RdcDbContext db, IDeviceRegistry devices,
        ICustomerDirectory customers, IPolicyQuery policies, ICommandQueue commands, IOptions<HeartbeatOptions> hb, TimeProvider clock, CancellationToken ct)
    {
        var (body, error) = await SchemaGate.ReadAsync(request, ct);
        if (error is not null) return error;
        if (SchemaGate.Check(SchemaGate.Heartbeat, body) is { } invalid) return invalid;

        var id = device.Required;
        var now = clock.GetUtcNow();
        db.Set<Heartbeat>().Add(ToEntity(body, id.DeviceId, now));
        await db.SaveChangesAsync(ct);
        await devices.RecordSeenAsync(id.DeviceId, now, body.GetProperty("service_health").GetString()!, ct);

        // Effective policy: device > customer > global. The interval it sets is clamped to 5–15 min like the server default.
        var dev = await devices.FindAsync(id.DeviceId, ct);
        var terms = dev?.ActiveContractId is { } contractId ? await customers.GetContractAsync(contractId, ct) : null;
        var policy = await policies.EffectiveAsync(id.DeviceId, terms?.CustomerId, ct);
        var interval = policy.HeartbeatIntervalSeconds is { } s ? Math.Clamp(s, 300, 900) : hb.Value.EffectiveIntervalSeconds;
        return TypedResults.Ok(new HeartbeatResponse(interval, hb.Value.JitterPercent, await commands.HasPendingAsync(id.DeviceId, ct), policy.Epoch));
    }

    private static Heartbeat ToEntity(JsonElement body, Guid deviceId, DateTimeOffset receivedAt)
    {
        string Str(string name) => body.GetProperty(name).GetString()!;
        int? NullableInt(string name) => body.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
        return new Heartbeat
        {
            DeviceId = deviceId,
            ReceivedAt = receivedAt,
            AgentVersion = Str("agent_version"),
            OsEdition = Str("os_edition"),
            OsBuild = Str("os_build"),
            UptimeS = body.GetProperty("uptime_s").GetInt64(),
            Power = Enum.Parse<PowerSource>(Snake.ToPascal(Str("power_source"))),
            BatteryPercent = (short?)NullableInt("battery_percent"),
            Network = Enum.Parse<NetworkType>(Snake.ToPascal(Str("network_type"))),
            ServiceHealth = Str("service_health"),
            PolicyVersionApplied = NullableInt("policy_version_applied"),
            AgentClock = DateTimeOffset.Parse(Str("agent_clock"), CultureInfo.InvariantCulture),
        };
    }

    /// <summary>
    /// Heartbeats the agent queued while it could not reach RDC (≤ 24 h). Stored at the agent's clock time, clamped to the last 24 h,
    /// so the timeline shows the device was running. They never change presence: only a live heartbeat does.
    /// </summary>
    private static async Task<IResult> PostBacklog(HttpRequest request, DeviceContext device, RdcDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var (body, error) = await SchemaGate.ReadAsync(request, ct, allowArray: true, sizeFactor: 16);
        if (error is not null) return error;
        if (body.ValueKind != JsonValueKind.Array || body.GetArrayLength() > 300)
            return Problems.Of(400, "invalid_telemetry", "Body must be an array of at most 300 heartbeats.");
        foreach (var hb in body.EnumerateArray())
            if (SchemaGate.Check(SchemaGate.Heartbeat, hb) is { } invalid) return invalid;

        var id = device.Required;
        var now = clock.GetUtcNow();
        var rows = body.EnumerateArray()
            .Select(hb =>
            {
                var at = DateTimeOffset.Parse(hb.GetProperty("agent_clock").GetString()!, CultureInfo.InvariantCulture);
                at = at < now.AddHours(-24) ? now.AddHours(-24) : at > now ? now : at;
                return ToEntity(hb, id.DeviceId, new DateTimeOffset(at.UtcTicks - at.UtcTicks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero));
            })
            .DistinctBy(h => h.ReceivedAt).ToList();
        var times = rows.Select(r => r.ReceivedAt).ToList();
        var existing = (await db.Set<Heartbeat>().Where(h => h.DeviceId == id.DeviceId && times.Contains(h.ReceivedAt))
            .Select(h => h.ReceivedAt).ToListAsync(ct)).ToHashSet();
        db.Set<Heartbeat>().AddRange(rows.Where(r => !existing.Contains(r.ReceivedAt)));
        await db.SaveChangesAsync(ct);
        return TypedResults.Accepted((string?)null, new { accepted = rows.Count - existing.Count });
    }

    private static async Task<IResult> PostInventory(HttpRequest request, DeviceContext device, RdcDbContext db, IDeviceRegistry devices,
        ISecurityEvents security, TimeProvider clock, CancellationToken ct)
    {
        var (body, error) = await SchemaGate.ReadAsync(request, ct);
        if (error is not null) return error;
        if (SchemaGate.Check(SchemaGate.Inventory, body) is { } invalid) return invalid;

        var id = device.Required;
        var registered = (await devices.FindAsync(id.DeviceId, ct))!;
        var reportedSerial = body.GetProperty("serial_number").GetString()!.Trim().ToUpperInvariant();
        if (reportedSerial != registered.SerialNumber)
        {
            // A valid certificate presented from different hardware: possible key/cert copy. Alert only; never an automatic action.
            await security.RaiseAsync("cert_invalid", "high", id.DeviceId, new JsonObject
            {
                ["reason"] = "inventory_serial_mismatch", ["cert_thumbprint"] = id.CertThumbprint,
            }, ct: ct);
            return Problems.Of(409, "serial_mismatch", "Inventory serial does not match the enrolled device.");
        }

        var canonical = Jcs.Canonicalize(body);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        var latestHash = await db.Set<InventorySnapshot>().AsNoTracking().Where(s => s.DeviceId == id.DeviceId)
            .OrderByDescending(s => s.CapturedAt).Select(s => s.Hash).FirstOrDefaultAsync(ct);
        var changed = latestHash != hash;
        if (changed)
        {
            db.Set<InventorySnapshot>().Add(new InventorySnapshot { DeviceId = id.DeviceId, CapturedAt = clock.GetUtcNow(), Payload = canonical, Hash = hash });
            await db.SaveChangesAsync(ct);
            var tpm = body.GetProperty("tpm");
            await devices.RecordHardwareAsync(id.DeviceId, new HardwareInfo(
                body.GetProperty("manufacturer").GetString()!.Trim(), body.GetProperty("model").GetString()!.Trim(),
                tpm.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : tpm.GetProperty("present").GetBoolean() ? "unknown" : "none",
                body.TryGetProperty("bios_vendor", out var bv) && bv.ValueKind == JsonValueKind.String ? bv.GetString() : null), ct);
        }
        return TypedResults.Accepted((string?)null, new { changed });
    }
}

internal sealed class TelemetryQuery(RdcDbContext db, TimeProvider clock) : ITelemetryQuery
{
    public async Task<IReadOnlyDictionary<Guid, HeartbeatSummary>> LatestHeartbeatsAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken ct = default)
    {
        var since = clock.GetUtcNow().AddDays(-35); // partition pruning
        var rows = await db.Set<Heartbeat>().AsNoTracking()
            .Where(h => deviceIds.Contains(h.DeviceId) && h.ReceivedAt >= since)
            .GroupBy(h => h.DeviceId).Select(g => g.OrderByDescending(h => h.ReceivedAt).First()).ToListAsync(ct);
        return rows.ToDictionary(h => h.DeviceId, h => new HeartbeatSummary(h.ReceivedAt, h.AgentVersion, h.OsEdition, h.OsBuild, h.UptimeS,
            Snake.ToSnake(h.Power.ToString()), h.BatteryPercent, Snake.ToSnake(h.Network.ToString()), h.ServiceHealth, h.PolicyVersionApplied));
    }

    public async Task<int> CountOnPolicyAsync(int epoch, CancellationToken ct = default)
    {
        var since = clock.GetUtcNow().AddDays(-35);
        return await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM (
              SELECT DISTINCT ON (device_id) policy_version_applied FROM heartbeats
              WHERE received_at >= {since} ORDER BY device_id, received_at DESC) latest
            WHERE policy_version_applied >= {epoch}
            """).SingleAsync(ct);
    }

    public async Task<(DateTimeOffset CapturedAt, JsonNode Payload)?> LatestInventoryAsync(Guid deviceId, CancellationToken ct = default)
    {
        var s = await db.Set<InventorySnapshot>().AsNoTracking().Where(x => x.DeviceId == deviceId)
            .OrderByDescending(x => x.CapturedAt).FirstOrDefaultAsync(ct);
        return s is null ? null : (s.CapturedAt, JsonNode.Parse(s.Payload)!);
    }

    public async Task<IReadOnlyList<HeartbeatBucket>> HourlyBucketsAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        // ponytail: bucketed in memory; at most 31 days x 12/h ≈ 9k rows per device. Move to date_trunc SQL if the window grows.
        var times = await db.Set<Heartbeat>().AsNoTracking().Where(h => h.DeviceId == deviceId && h.ReceivedAt >= from && h.ReceivedAt < to)
            .Select(h => h.ReceivedAt).ToListAsync(ct);
        return times.GroupBy(t => new DateTimeOffset(t.UtcDateTime.Year, t.UtcDateTime.Month, t.UtcDateTime.Day, t.UtcDateTime.Hour, 0, 0, TimeSpan.Zero))
            .Select(g => new HeartbeatBucket(g.Key, g.Count())).OrderBy(b => b.Hour).ToList();
    }
}

/// <summary>Daily: make sure heartbeat partitions exist for this month and the next two.</summary>
internal sealed partial class HeartbeatPartitionJob(IServiceScopeFactory scopes, TimeProvider clock, ILogger<HeartbeatPartitionJob> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(24), clock);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<RdcDbContext>();
                var month = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
                month = new DateOnly(month.Year, month.Month, 1);
                for (var i = 0; i < 3; i++)
                    await db.Database.ExecuteSqlAsync($"SELECT rdc_ensure_heartbeat_partition({month.AddMonths(i)})", stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { LogFailed(log, ex); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Heartbeat partition job failed")]
    private static partial void LogFailed(ILogger logger, Exception ex);
}
