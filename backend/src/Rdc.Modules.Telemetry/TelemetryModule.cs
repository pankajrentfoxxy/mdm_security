using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Rdc.Platform;

namespace Rdc.Modules.Telemetry;

public sealed class TelemetryModule : IModule
{
    public string Name => "Telemetry";

    public void Register(Microsoft.Extensions.DependencyInjection.IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration config) =>
        TelemetryRegistration.Register(services);

    public void MapEndpoints(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder app) 
    {
        TelemetryEndpoints.Map(app);
        SoftwareEndpoints.Map(app);
    }
}

internal enum PowerSource { Ac, Battery, Unknown }
internal enum NetworkType { Wired, Wifi, Cellular, None, Unknown }

/// <summary>
/// Allow-listed heartbeat fields only (see telemetry allow-list). Table is range-partitioned by month
/// on received_at (created by raw SQL in the initial migration). 90-day hot retention, then archive.
/// </summary>
internal sealed class Heartbeat
{
    public Guid DeviceId { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public required string AgentVersion { get; set; }
    public required string OsEdition { get; set; }
    public required string OsBuild { get; set; }
    public long UptimeS { get; set; }
    public PowerSource Power { get; set; }
    public short? BatteryPercent { get; set; }
    public NetworkType Network { get; set; }
    public required string ServiceHealth { get; set; }
    public int? PolicyVersionApplied { get; set; }
    public DateTimeOffset? AgentClock { get; set; }
}

/// <summary>Latest snapshot plus changes only (hash comparison at ingest).</summary>
internal sealed class InventorySnapshot
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid DeviceId { get; set; }
    public DateTimeOffset CapturedAt { get; set; }
    public required string Payload { get; set; }
    public required string Hash { get; set; }
}

/// <summary>
/// What the device's components should be (ADR-0018). Set from the first inventory v2, or accepted by a person after a legitimate repair.
/// M6 may seed it from the DeviceSure passport.
/// </summary>
internal sealed class ComponentBaseline
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid DeviceId { get; set; }
    public required string Components { get; set; }
    /// <summary>first_inventory | accepted</summary>
    public required string Source { get; set; }
    public Guid? SetBy { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset SetAt { get; set; }
    /// <summary>Hash of the change set already alerted, so a lasting change raises one alert.</summary>
    public string? LastAlertHash { get; set; }
}

internal sealed class ComponentBaselineConfig : IEntityTypeConfiguration<ComponentBaseline>
{
    public void Configure(EntityTypeBuilder<ComponentBaseline> b)
    {
        b.ToTable("component_baselines");
        b.Property(x => x.Components).HasColumnType("jsonb");
        b.HasIndex(x => x.DeviceId).IsUnique();
    }
}

internal sealed class HeartbeatConfig : IEntityTypeConfiguration<Heartbeat>
{
    public void Configure(EntityTypeBuilder<Heartbeat> b)
    {
        b.ToTable("heartbeats");
        b.HasKey(x => new { x.DeviceId, x.ReceivedAt });
    }
}

internal sealed class InventorySnapshotConfig : IEntityTypeConfiguration<InventorySnapshot>
{
    public void Configure(EntityTypeBuilder<InventorySnapshot> b)
    {
        b.ToTable("inventory_snapshots");
        b.Property(x => x.Payload).HasColumnType("jsonb");
        b.HasIndex(x => new { x.DeviceId, x.CapturedAt }).IsDescending(false, true);
    }
}
