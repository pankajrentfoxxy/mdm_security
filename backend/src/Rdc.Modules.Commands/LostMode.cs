using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Modules.Commands;

/// <summary>
/// Lost mode (ADR-0025): the only state in which a device may report where it is. Its id is the id of the lost_mode_on command. The
/// device shows who is receiving its location for as long as it lasts. Ending it stops acceptance here at once, also for an offline device.
/// </summary>
internal sealed class LostMode
{
    public Guid Id { get; set; }
    public Guid DeviceId { get; set; }
    /// <summary>lost | stolen</summary>
    public required string Category { get; set; }
    /// <summary>The contract the device was on (null in the warehouse). A Lost mode never carries over to the next customer.</summary>
    public Guid? ContractId { get; set; }
    public Guid RequestedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? AppliedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    /// <summary>console | no_longer_permitted</summary>
    public string? EndedBy { get; set; }
    /// <summary>What the last attempt reported (location.v1 "status").</summary>
    public string? LocationStatus { get; set; }
    public DateTimeOffset? LocationStatusAt { get; set; }
}

/// <summary>Deleted after <see cref="LostModes.Retention"/>. Never copied into audit rows, logs or CRM events.</summary>
internal sealed class LocationSample
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid DeviceId { get; set; }
    public Guid LostModeId { get; set; }
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public int AccuracyM { get; set; }
    public DateTimeOffset CapturedAt { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
}

internal sealed class LostModeConfig : IEntityTypeConfiguration<LostMode>
{
    public void Configure(EntityTypeBuilder<LostMode> b)
    {
        b.ToTable("lost_modes", t => t.HasCheckConstraint("ck_lost_modes_category", "category IN ('lost','stolen')"));
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<Command>().WithOne().HasForeignKey<LostMode>(x => x.Id);
        b.HasIndex(x => new { x.DeviceId, x.CreatedAt });
    }
}

internal sealed class LocationSampleConfig : IEntityTypeConfiguration<LocationSample>
{
    public void Configure(EntityTypeBuilder<LocationSample> b)
    {
        b.ToTable("location_samples", t => t.HasCheckConstraint("ck_location_samples_range",
            "latitude BETWEEN -90 AND 90 AND longitude BETWEEN -180 AND 180"));
        b.HasOne<LostMode>().WithMany().HasForeignKey(x => x.LostModeId);
        b.HasIndex(x => new { x.DeviceId, x.CapturedAt });
        b.HasIndex(x => x.ReceivedAt);
    }
}

internal static class LostModes
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(90);

    public static bool IsType(string type) => type is "lost_mode_on" or "lost_mode_off" or "locate_now";

    private static readonly CommandState[] InFlight = [CommandState.Requested, CommandState.PolicyChecked, CommandState.AwaitingApproval,
        CommandState.Approved, CommandState.Queued, CommandState.Delivered];

    public static string State(LostMode m, CommandState command) =>
        m.EndedAt is not null ? "ended"
        : command == CommandState.Executed ? "active"
        : InFlight.Contains(command) ? "pending" : "not_applied";

    /// <summary>The Lost mode that is pending or active on this device, if any.</summary>
    public static async Task<(LostMode Mode, CommandState Command)?> OpenAsync(RdcDbContext db, Guid deviceId, Guid? except, CancellationToken ct)
    {
        CommandState[] live = [.. InFlight, CommandState.Executed];
        var r = await db.Set<LostMode>().Where(m => m.DeviceId == deviceId && m.EndedAt == null && m.Id != except)
            .Join(db.Set<Command>().Where(c => live.Contains(c.State)), m => m.Id, c => c.Id, (m, c) => new { m, c.State })
            .OrderByDescending(x => x.m.CreatedAt).FirstOrDefaultAsync(ct);
        return r is null ? null : (r.m, r.State);
    }

    /// <summary>May this organisation receive this device's location right now? Checked at request, at approval and for every report.</summary>
    public static (string Code, string Detail)? NotPermitted(TenantInfo? tenant, DeviceRef d, ContractTerms? terms)
    {
        if (tenant is null || !Plans.Includes(tenant.Plan, Plans.Recover)) return ("plan_does_not_include_recover", "Lost mode needs the Recover plan.");
        if (!tenant.LocationEnabled) return ("location_not_enabled", "Location is switched off for this organisation (Organisation settings).");
        if (d.LifecycleState is "decommissioned" or "returned" or "reimaging") return ("device_not_active", $"Device is {d.LifecycleState}.");
        if (d.LifecycleState == "dispatched" && terms is not { ManagementDisclosed: true })
            return ("not_disclosed", "The contract must disclose management, including location in Lost mode, before it can be used.");
        return null;
    }

    public static async Task<(string Code, string Detail)?> CheckAsync(RdcDbContext db, Command c, DeviceRef d, ContractTerms? terms, TenantInfo? tenant,
        CancellationToken ct)
    {
        var open = await OpenAsync(db, c.DeviceId, c.Id, ct);
        if (c.Type == "lost_mode_off") // always allowed, whatever the settings say now
            return open is null ? ("lost_mode_not_active", "Lost mode is not on for this device.") : null;
        if (NotPermitted(tenant, d, terms) is { } no) return no;
        if (open is { } o && o.Mode.ContractId != d.ActiveContractId) open = null; // left over from an earlier contract
        if (c.Type == "lost_mode_on") return open is null ? null : ("lost_mode_already_open", "This device already has a Lost mode that is pending or active.");
        return open is { Command: CommandState.Executed } ? null : ("lost_mode_not_active", "Locate works only while Lost mode is active on the device.");
    }

    /// <summary>Signed payload of lost_mode_on. The disclosure is written here, never by the requester.</summary>
    public static JsonObject Payload(Guid id, string category, string vendor, string? support) => new()
    {
        ["lost_mode_id"] = id.ToString(), ["category"] = category, ["vendor_name"] = vendor, ["support_contact"] = support ?? "",
        ["banner"] = $"Location is being shared with {vendor} because this laptop was reported {category}."
                     + (string.IsNullOrWhiteSpace(support) ? "" : $" If you found it, please contact {support}."),
    };

    public static async Task EndAsync(RdcDbContext db, IAuditLog audit, LostMode m, string by, DateTimeOffset at, CancellationToken ct)
    {
        if (m.EndedAt is not null) return;
        m.EndedAt = at;
        m.EndedBy = by;
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("lost_mode.ended", "device", m.DeviceId.ToString(),
            After: new JsonObject { ["lost_mode_id"] = m.Id.ToString(), ["ended_by"] = by }), ct);
    }
}

internal static class LostModeEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/v1/devices/{id:guid}").WithTags("Lost mode");
        g.MapGet("/lost-modes", List).Produces<List<LostModeDto>>().ProducesProblem(404).RequirePermission(Permission.DeviceRead)
            .WithSummary("Lost mode history of a device, newest first. Holds no positions.");
        g.MapGet("/locations", Locations).Produces<List<LocationSampleDto>>().ProducesProblem(404).RequirePermission(Permission.LocationRead)
            .WithSummary("Positions reported in Lost mode, newest first (at most 500; kept 90 days). Every call is recorded in the audit log.");
        app.MapPost("/v1/agents/location", FromAgent).Accepts<JsonObject>("application/json").Produces(202).ProducesProblem(400).ProducesProblem(409)
            .AgentEndpoint().WithTags("Agent")
            .WithSummary("One location attempt in Lost mode. 409 lost_mode_not_active: the agent must end Lost mode and stop collecting.");
    }

    private static async Task<IResult> List(Guid id, RdcDbContext db, IDeviceRegistry devices, CancellationToken ct)
    {
        if (await devices.FindAsync(id, ct) is null) return Problems.Of(404, "device_not_found");
        var rows = await db.Set<LostMode>().AsNoTracking().Where(m => m.DeviceId == id)
            .Join(db.Set<Command>(), m => m.Id, c => c.Id, (m, c) => new { m, c.State, c.Reason }).OrderByDescending(x => x.m.CreatedAt).ToListAsync(ct);
        return TypedResults.Ok(rows.Select(x => new LostModeDto(x.m.Id, x.m.Category, x.Reason, LostModes.State(x.m, x.State), Snake.ToSnake(x.State.ToString()),
            x.m.RequestedBy, x.m.CreatedAt, x.m.AppliedAt, x.m.EndedAt, x.m.EndedBy, x.m.LocationStatus, x.m.LocationStatusAt)).ToList());
    }

    private static async Task<IResult> Locations(Guid id, RdcDbContext db, IDeviceRegistry devices, IAuditLog audit, TimeProvider clock, CancellationToken ct)
    {
        if (await devices.FindAsync(id, ct) is null) return Problems.Of(404, "device_not_found");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var since = clock.GetUtcNow() - LostModes.Retention;
        var rows = await db.Set<LocationSample>().AsNoTracking().Where(s => s.DeviceId == id && s.ReceivedAt >= since)
            .OrderByDescending(s => s.CapturedAt).Take(500).ToListAsync(ct);
        await audit.AppendAsync(new AuditEntry("device.location_viewed", "device", id.ToString(), After: new JsonObject { ["samples"] = rows.Count }), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(rows.Select(s => new LocationSampleDto(s.Id, s.LostModeId, s.Latitude, s.Longitude, s.AccuracyM, s.CapturedAt, s.ReceivedAt)).ToList());
    }

    private static async Task<IResult> FromAgent(HttpRequest request, DeviceContext device, RdcDbContext db, IDeviceRegistry devices,
        ICustomerDirectory customers, LockPolicy policy, IAuditLog audit, TimeProvider clock, CancellationToken ct)
    {
        var (body, error) = await SchemaGate.ReadAsync(request, ct);
        if (error is not null) return error;
        if (SchemaGate.Check(SchemaGate.Location, body) is { } invalid) return invalid;
        var deviceId = device.Required.DeviceId;
        var modeId = body.GetProperty("lost_mode_id").GetGuid();
        var now = clock.GetUtcNow();
        static IResult Stop() => Problems.Of(409, "lost_mode_not_active", "Lost mode is not active. End it on the device and stop collecting.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Delivered counts: the first report can overtake the signed command result.
        if (await LostModes.OpenAsync(db, deviceId, null, ct) is not { Command: CommandState.Executed or CommandState.Delivered } open || open.Mode.Id != modeId)
            return Stop();
        var d = (await devices.FindAsync(deviceId, ct))!;
        var terms = d.ActiveContractId is { } k ? await customers.GetContractAsync(k, ct) : null;
        if (open.Mode.ContractId != d.ActiveContractId || LostModes.NotPermitted(await policy.TenantAsync(ct), d, terms) is not null)
        {
            await LostModes.EndAsync(db, audit, open.Mode, "no_longer_permitted", now, ct);
            await tx.CommitAsync(ct);
            return Stop();
        }
        var status = body.GetProperty("status").GetString()!;
        open.Mode.LocationStatus = status;
        open.Mode.LocationStatusAt = now;
        if (status == "ok")
        {
            var captured = body.GetProperty("captured_at").GetDateTimeOffset().ToUniversalTime();
            db.Set<LocationSample>().Add(new LocationSample
            {
                DeviceId = deviceId, LostModeId = modeId, Latitude = body.GetProperty("latitude").GetDouble(), Longitude = body.GetProperty("longitude").GetDouble(),
                AccuracyM = body.GetProperty("accuracy_m").GetInt32(), CapturedAt = captured > now ? now : captured, ReceivedAt = now,
            });
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return TypedResults.Accepted((string?)null, new { accepted = true });
    }
}

/// <summary>Daily: positions older than 90 days are deleted in every tenant.</summary>
internal sealed partial class LocationRetentionJob(IServiceScopeFactory scopes, TimeProvider clock, ILogger<LocationRetentionJob> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(24), clock);
        do
        {
            try { await RunOnceAsync(clock.GetUtcNow(), stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { LogFailed(log, ex); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task<int> RunOnceAsync(DateTimeOffset now, CancellationToken ct)
    {
        var cutoff = now - LostModes.Retention;
        var n = 0;
        await TenantScopes.ForEachTenantAsync(scopes, async (sp, c) =>
            n += await sp.GetRequiredService<RdcDbContext>().Set<LocationSample>().Where(s => s.ReceivedAt < cutoff).ExecuteDeleteAsync(c), ct);
        return n;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Location retention job failed")]
    private static partial void LogFailed(ILogger logger, Exception ex);
}
