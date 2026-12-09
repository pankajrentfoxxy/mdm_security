using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Rdc.Platform;
using Rdc.Platform.Db;

namespace Rdc.Modules.Devices;

/// <summary>D1: minimum supported builds. Devices below are flagged "unsupported OS", never blocked.</summary>
public sealed class OsSupportOptions
{
    public int MinWindows10Build { get; set; } = 19045; // 22H2
    public int MinWindows11Build { get; set; } = 22631; // 23H2

    /// <summary>os_build like "10.0.22631.4460". Builds ≥ 22000 are Windows 11.</summary>
    public bool IsSupported(string osBuild)
    {
        var parts = osBuild.Split('.');
        if (parts.Length < 3 || !int.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture, out var build)) return false;
        return build >= 22000 ? build >= MinWindows11Build : build >= MinWindows10Build;
    }
}

internal static class DevicesRegistration
{
    public static void Register(IServiceCollection s, IConfiguration config)
    {
        s.Configure<HeartbeatOptions>(config.GetSection("Heartbeat"));
        s.Configure<OsSupportOptions>(config.GetSection("OsSupport"));
        s.AddScoped<IDeviceRegistry, DeviceRegistry>();
        s.AddScoped<IAssetSync, AssetSync>();
        s.AddSingleton<PresenceJob>();
        s.AddHostedService(sp => sp.GetRequiredService<PresenceJob>());
    }
}

internal sealed class DeviceRegistry(RdcDbContext db, IErpOutbound erp) : IDeviceRegistry
{
    public async Task<IReadOnlyDictionary<Guid, string>> AssetIdsAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken ct = default) =>
        deviceIds.Count == 0 ? new Dictionary<Guid, string>()
            : await db.Set<Device>().AsNoTracking().Where(d => deviceIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.RentfoxxyAssetId, ct);

    public async Task<DeviceRef?> FindAsync(Guid deviceId, CancellationToken ct = default)
    {
        var d = await db.Set<Device>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == deviceId, ct);
        if (d is null) return null;
        var contract = await db.Set<Assignment>().AsNoTracking().Where(a => a.DeviceId == deviceId && a.Status == AssignmentStatus.Active)
            .Select(a => (Guid?)a.ContractId).FirstOrDefaultAsync(ct);
        return new DeviceRef(d.Id, d.RentfoxxyAssetId, d.SerialNumber, d.Manufacturer, d.Model, Snake.ToSnake(d.LifecycleState.ToString()),
            d.CurrentEnrollmentId, d.BusinessCritical, Snake.ToSnake(d.Presence.ToString()), d.LastSeenAt, contract);
    }

    public async Task<bool> TransitionAsync(Guid deviceId, IReadOnlyCollection<string> from, string to, CancellationToken ct = default)
    {
        var fromStates = from.Select(Parse).ToList();
        var target = Parse(to);
        return await db.Set<Device>().Where(d => d.Id == deviceId && fromStates.Contains(d.LifecycleState))
            .ExecuteUpdateAsync(u => u.SetProperty(d => d.LifecycleState, target), ct) == 1;
    }

    public Task SetCurrentEnrollmentAsync(Guid deviceId, Guid? enrollmentId, CancellationToken ct = default) =>
        db.Set<Device>().Where(d => d.Id == deviceId).ExecuteUpdateAsync(u => u.SetProperty(d => d.CurrentEnrollmentId, enrollmentId), ct);

    public async Task RecordSeenAsync(Guid deviceId, DateTimeOffset at, string health, CancellationToken ct = default)
    {
        var h = health switch { "healthy" => Health.Healthy, "degraded" => Health.Degraded, "unhealthy" => Health.Unhealthy, _ => Health.Unknown };
        var cameOnline = await db.Set<Device>().Where(d => d.Id == deviceId && d.Presence != Presence.Online).ExecuteUpdateAsync(u => u
            .SetProperty(d => d.LastSeenAt, at).SetProperty(d => d.Presence, Presence.Online).SetProperty(d => d.Health, h), ct) == 1;
        if (cameOnline)
            await erp.EmitAsync("device.presence_changed", deviceId, new JsonObject { ["presence"] = "online", ["last_seen_at"] = at }, ct);
        else
            await db.Set<Device>().Where(d => d.Id == deviceId).ExecuteUpdateAsync(u => u.SetProperty(d => d.LastSeenAt, at).SetProperty(d => d.Health, h), ct);
    }

    public async Task RecordHardwareAsync(Guid deviceId, HardwareInfo hw, CancellationToken ct = default)
    {
        // ON CONFLICT keeps a concurrent insert from aborting the caller's transaction.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO hardware_revisions (id, tenant_id, manufacturer, model, sku, tpm_version, bios_vendor)
            VALUES ({Guid.CreateVersion7()}, current_setting('rdc.tenant_id')::uuid, {hw.Manufacturer}, {hw.Model}, NULL, {hw.TpmVersion}, {hw.BiosVendor})
            ON CONFLICT DO NOTHING
            """, ct);
        var rev = await db.Set<HardwareRevision>().AsNoTracking()
            .FirstAsync(r => r.Manufacturer == hw.Manufacturer && r.Model == hw.Model && r.Sku == null, ct);
        await db.Set<Device>().Where(d => d.Id == deviceId && d.HardwareRevisionId != rev.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(d => d.HardwareRevisionId, rev.Id), ct);
    }

    internal static LifecycleState Parse(string s) => Enum.Parse<LifecycleState>(Snake.ToPascal(s));
}

/// <summary>
/// Presence comes purely from missed heartbeats (A3): online → stale after N missed intervals → offline after 24 h.
/// "Offline" means missed heartbeats, never "stolen".
/// </summary>
internal sealed partial class PresenceJob(IServiceScopeFactory scopes, IOptions<HeartbeatOptions> options, TimeProvider clock, ILogger<PresenceJob> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        do
        {
            try { await RunOnceAsync(clock.GetUtcNow(), stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { LogFailed(log, ex); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task<(int Stale, int Offline)> RunOnceAsync(DateTimeOffset now, CancellationToken ct)
    {
        int stale = 0, offline = 0;
        var o = options.Value;
        var offlineBefore = now - o.OfflineAfter;
        var staleBefore = now - o.StaleAfter;
        await TenantScopes.ForEachTenantAsync(scopes, async (sp, c) =>
        {
            var db = sp.GetRequiredService<RdcDbContext>();
            var erp = sp.GetRequiredService<IErpOutbound>();
            offline += await MoveAsync(db, erp, d => d.LastSeenAt != null && d.LastSeenAt < offlineBefore && d.Presence != Presence.Offline, Presence.Offline, c);
            stale += await MoveAsync(db, erp, d => d.LastSeenAt != null && d.LastSeenAt < staleBefore && d.LastSeenAt >= offlineBefore
                && d.Presence == Presence.Online, Presence.Stale, c);
            await OfflineTooLongAsync(sp, db, now, c);
        }, ct);
        return (stale, offline);
    }

    /// <summary>
    /// "Device offline longer than N days" (tenant setting, default 3): one alert per offline spell, keyed by the last-seen time, so a
    /// device that comes back and goes quiet again alerts again. Alert only: offline never means stolen and never triggers an action.
    /// </summary>
    private static async Task OfflineTooLongAsync(IServiceProvider sp, RdcDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var tenant = await sp.GetRequiredService<ITenants>().GetAsync(db.CurrentTenant, ct);
        var before = now.AddDays(-(tenant?.OfflineAlertDays ?? 3));
        var quiet = await db.Set<Device>().AsNoTracking()
            .Where(d => d.LastSeenAt != null && d.LastSeenAt < before && d.LifecycleState != LifecycleState.Decommissioned)
            .Select(d => new { d.Id, d.LastSeenAt }).Take(500).ToListAsync(ct);
        var security = sp.GetRequiredService<ISecurityEvents>();
        foreach (var d in quiet)
            await security.RaiseOnceAsync("agent_missing", d.Id, new JsonObject
            {
                ["reason"] = "offline_too_long", ["last_seen_at"] = d.LastSeenAt, ["days"] = (int)(now - d.LastSeenAt!.Value).TotalDays,
            }, $"offline:{d.LastSeenAt!.Value.ToUnixTimeSeconds()}", TimeSpan.FromDays(3650), ct);
    }

    private static async Task<int> MoveAsync(RdcDbContext db, IErpOutbound erp, System.Linq.Expressions.Expression<Func<Device, bool>> which, Presence to,
        CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var moved = await db.Set<Device>().Where(which).Select(d => new { d.Id, d.LastSeenAt }).ToListAsync(ct);
        if (moved.Count == 0) return 0;
        var ids = moved.Select(m => m.Id).ToList();
        await db.Set<Device>().Where(d => ids.Contains(d.Id)).ExecuteUpdateAsync(u => u.SetProperty(d => d.Presence, to), ct);
        foreach (var m in moved)
            await erp.EmitAsync("device.presence_changed", m.Id, new JsonObject { ["presence"] = Snake.ToSnake(to.ToString()), ["last_seen_at"] = m.LastSeenAt }, ct);
        await tx.CommitAsync(ct);
        return moved.Count;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Presence job failed")]
    private static partial void LogFailed(ILogger logger, Exception ex);
}
