using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Rdc.Platform;

namespace Rdc.Modules.Erp;

public sealed class ErpModule : IModule
{
    public string Name => "Erp";

    public void Register(Microsoft.Extensions.DependencyInjection.IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration config) =>
        ErpRegistration.Register(services, config);

    public void MapEndpoints(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder app)
    {
        ErpEndpoints.Map(app);
        ErpSyncEndpoints.Map(app);
    }
}

/// <summary>D2: how the customer manages the laptop alongside RDC.</summary>
internal enum ManagementModel { RdcOnly, CoManaged, CustomerMdm }
internal enum MessageStatus { Received, Processed, Failed, DeadLettered }
internal enum OutboxStatus { Pending, Delivered, Failed, DeadLettered }
internal enum MismatchStatus { Open, Reviewed, Resolved }

/// <summary>
/// Customers mirror the CRM. D4 flags default to false (deny) and are set only by an authorised
/// role with step-up and audit, unless the CRM holds them.
/// </summary>
internal sealed class Customer
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string ErpCustomerId { get; set; }
    public required string Name { get; set; }
    public ManagementModel ManagementModel { get; set; } = ManagementModel.RdcOnly;
    public bool ManagementDisclosed { get; set; }
    public bool NoticesAllowed { get; set; }
    public bool LockAllowed { get; set; }
    public string? SupportContact { get; set; }
    public string? FlagsUpdatedBy { get; set; }
    public DateTimeOffset? FlagsUpdatedAt { get; set; }
    /// <summary>occurred_at of the last applied ERP event, so late events never overwrite newer state.</summary>
    public DateTimeOffset? ErpVersionAt { get; set; }
}

internal sealed class RentalContract
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string ErpContractId { get; set; }
    public Guid CustomerId { get; set; }
    public required string Status { get; set; }
    public DateOnly? StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    /// <summary>Reference only. Never triggers a command, notice or lock.</summary>
    public string? ErpOverdueCaseRef { get; set; }
    /// <summary>open | closed, as last reported by the CRM.</summary>
    public string? OverdueCaseStatus { get; set; }
    public DateTimeOffset? OverdueCaseAt { get; set; }
    /// <summary>Per-contract overrides of the customer flags (D4). Null = inherit customer.</summary>
    public bool? NoticesAllowed { get; set; }
    public bool? LockAllowed { get; set; }
    public DateTimeOffset? ErpVersionAt { get; set; }
}

internal sealed class ErpInboxMessage
{
    public Guid MessageId { get; set; }
    public required string Source { get; set; }
    public required string Type { get; set; }
    public required string Payload { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public DateTimeOffset ReceivedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ProcessedAt { get; set; }
    public MessageStatus Status { get; set; } = MessageStatus.Received;
    /// <summary>applied | stale (older than state already applied) once processed.</summary>
    public string? Outcome { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public string? LastError { get; set; }
}

internal sealed class ErpOutboxMessage
{
    public Guid MessageId { get; set; } = Guid.CreateVersion7();
    public required string Type { get; set; }
    public Guid DeviceId { get; set; }
    /// <summary>The full signed-over wire message (envelope + data).</summary>
    public required string Payload { get; set; }
    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeliveredAt { get; set; }
    public OutboxStatus Status { get; set; } = OutboxStatus.Pending;
    public int Attempts { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public string? LastError { get; set; }
}

/// <summary>A difference between the CRM's view (reconciliation endpoint) and RDC's. Humans review; nothing is auto-corrected.</summary>
internal sealed class ReconciliationMismatch
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string AssetId { get; set; }
    /// <summary>missing_in_rdc | serial_differs | rental_state_differs | contract_differs</summary>
    public required string Kind { get; set; }
    public string? CrmValue { get; set; }
    public string? RdcValue { get; set; }
    public MismatchStatus Status { get; set; } = MismatchStatus.Open;
    public DateTimeOffset DetectedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public Guid? ReviewedBy { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    public string? ReviewNote { get; set; }
}

internal sealed class ReconciliationRun
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public int Checked { get; set; }
    public int Mismatches { get; set; }
    public string? Error { get; set; }
}

internal sealed class CustomerConfig : IEntityTypeConfiguration<Customer>
{
    public void Configure(EntityTypeBuilder<Customer> b)
    {
        b.ToTable("customers");
        b.HasIndex(x => x.ErpCustomerId).IsUnique();
    }
}

internal sealed class RentalContractConfig : IEntityTypeConfiguration<RentalContract>
{
    public void Configure(EntityTypeBuilder<RentalContract> b)
    {
        b.ToTable("rental_contracts");
        b.HasIndex(x => x.ErpContractId).IsUnique();
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
    }
}

internal sealed class ErpInboxConfig : IEntityTypeConfiguration<ErpInboxMessage>
{
    public void Configure(EntityTypeBuilder<ErpInboxMessage> b)
    {
        b.ToTable("erp_event_inbox");
        b.HasKey(x => x.MessageId);
        b.Property(x => x.Payload).HasColumnType("jsonb");
        b.HasIndex(x => x.Status);
    }
}

internal sealed class ErpOutboxConfig : IEntityTypeConfiguration<ErpOutboxMessage>
{
    public void Configure(EntityTypeBuilder<ErpOutboxMessage> b)
    {
        b.ToTable("erp_event_outbox");
        b.HasKey(x => x.MessageId);
        b.Property(x => x.Payload).HasColumnType("jsonb");
        b.HasIndex(x => x.Status);
        b.HasIndex(x => new { x.DeviceId, x.Type });
    }
}

internal sealed class ReconciliationMismatchConfig : IEntityTypeConfiguration<ReconciliationMismatch>
{
    public void Configure(EntityTypeBuilder<ReconciliationMismatch> b)
    {
        b.ToTable("erp_reconciliation_mismatches");
        b.HasIndex(x => new { x.AssetId, x.Kind }).IsUnique().HasFilter("status = 'open'");
    }
}

internal sealed class ReconciliationRunConfig : IEntityTypeConfiguration<ReconciliationRun>
{
    public void Configure(EntityTypeBuilder<ReconciliationRun> b) => b.ToTable("erp_reconciliation_runs");
}
