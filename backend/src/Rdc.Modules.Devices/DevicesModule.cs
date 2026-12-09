using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Rdc.Platform;

namespace Rdc.Modules.Devices;

public sealed class DevicesModule : IModule
{
    public string Name => "Devices";

    public void Register(Microsoft.Extensions.DependencyInjection.IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration config) =>
        DevicesRegistration.Register(services, config);

    public void MapEndpoints(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder app) => DeviceEndpoints.Map(app);
}

internal enum LifecycleState { InStock, Provisioning, QcPassed, Dispatched, Returned, Reimaging, Decommissioned }
internal enum Presence { Online, Stale, Offline, NeverSeen }
internal enum Health { Healthy, Degraded, Unhealthy, Unknown }
internal enum AssignmentStatus { Active, Closed, Revoked }

internal sealed class Device
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string RentfoxxyAssetId { get; set; }
    /// <summary>Normalised upper-case, trimmed (DB check constraint).</summary>
    public required string SerialNumber { get; set; }
    public required string Manufacturer { get; set; }
    public required string Model { get; set; }
    public Guid? HardwareRevisionId { get; set; }
    public LifecycleState LifecycleState { get; set; } = LifecycleState.InStock;
    public Guid? CurrentEnrollmentId { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public Presence Presence { get; set; } = Presence.NeverSeen;
    public Health Health { get; set; } = Health.Unknown;
    /// <summary>Lock requests on business-critical devices need an explicit requester acknowledgement.</summary>
    public bool BusinessCritical { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? QcPassedAt { get; set; }
    public Guid? QcSignedOffBy { get; set; }
    public string? QcNotes { get; set; }
    /// <summary>M2 (ADR-0019): canary | pilot | broad.</summary>
    public string UpdateRing { get; set; } = "broad";
    public string? PinnedAgentVersion { get; set; }

    public static string NormaliseSerial(string s) => s.Trim().ToUpperInvariant();
}

internal sealed class HardwareRevision
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Manufacturer { get; set; }
    public required string Model { get; set; }
    public string? Sku { get; set; }
    public string? TpmVersion { get; set; }
    public string? BiosVendor { get; set; }
    public string? Notes { get; set; }
}

internal sealed class Assignment
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid DeviceId { get; set; }
    public Guid ContractId { get; set; }
    public Guid CustomerId { get; set; }
    public AssignmentStatus Status { get; set; } = AssignmentStatus.Active;
    public DateTimeOffset DispatchedAt { get; set; }
    public DateTimeOffset? ReturnedAt { get; set; }
    public string? ClosedBy { get; set; }
}

internal sealed class DecommissionRecord
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid DeviceId { get; set; }
    public required string Reason { get; set; }
    public required string SanitisationMethod { get; set; }
    public string? SanitisationEvidenceRef { get; set; }
    public DateTimeOffset? CertificateRevokedAt { get; set; }
    public Guid PerformedBy { get; set; }
    public Guid? VerifiedBy { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    /// <summary>M2: pending → completed (verified) or rejected (verifier sent it back).</summary>
    public string Status { get; set; } = "pending";
    public DateTimeOffset RequestedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? VerifierNote { get; set; }
}

internal sealed class DeviceConfig : IEntityTypeConfiguration<Device>
{
    public void Configure(EntityTypeBuilder<Device> b)
    {
        b.ToTable("devices", t => t.HasCheckConstraint("ck_devices_serial_normalised", "serial_number = upper(btrim(serial_number))"));
        b.HasIndex(x => x.RentfoxxyAssetId).IsUnique();
        b.HasIndex(x => x.SerialNumber).IsUnique();
        b.HasIndex(x => new { x.Presence, x.LifecycleState });
        b.Property(x => x.UpdateRing).HasDefaultValue("broad");
        b.HasOne<HardwareRevision>().WithMany().HasForeignKey(x => x.HardwareRevisionId);
    }
}

internal sealed class HardwareRevisionConfig : IEntityTypeConfiguration<HardwareRevision>
{
    public void Configure(EntityTypeBuilder<HardwareRevision> b)
    {
        b.ToTable("hardware_revisions");
        b.HasIndex(x => new { x.Manufacturer, x.Model, x.Sku }).IsUnique().AreNullsDistinct(false);
    }
}

internal sealed class AssignmentConfig : IEntityTypeConfiguration<Assignment>
{
    public void Configure(EntityTypeBuilder<Assignment> b)
    {
        b.ToTable("assignments");
        b.HasOne<Device>().WithMany().HasForeignKey(x => x.DeviceId);
        b.HasIndex(x => x.DeviceId).IsUnique().HasFilter("status = 'active'").HasDatabaseName("ux_assignments_one_active_per_device");
        b.HasIndex(x => x.ContractId);
    }
}

internal sealed class DecommissionRecordConfig : IEntityTypeConfiguration<DecommissionRecord>
{
    public void Configure(EntityTypeBuilder<DecommissionRecord> b)
    {
        b.ToTable("decommission_records", t => t.HasCheckConstraint("ck_decommission_verifier_distinct", "verified_by IS NULL OR verified_by <> performed_by"));
        b.HasOne<Device>().WithMany().HasForeignKey(x => x.DeviceId);
    }
}
