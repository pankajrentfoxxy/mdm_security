using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Rdc.Platform;

namespace Rdc.Modules.Erp;

public sealed class ErpModule : IModule
{
    public string Name => "Erp";

    public void Register(Microsoft.Extensions.DependencyInjection.IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration config) =>
        ErpRegistration.Register(services);

    public void MapEndpoints(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder app) => ErpEndpoints.Map(app);
}

/// <summary>D2: how the customer manages the laptop alongside RDC.</summary>
internal enum ManagementModel { RdcOnly, CoManaged, CustomerMdm }
internal enum MessageStatus { Received, Processed, Failed, DeadLettered }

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
    public int Attempts { get; set; }
    public string? LastError { get; set; }
}

internal sealed class ErpOutboxMessage
{
    public Guid MessageId { get; set; } = Guid.CreateVersion7();
    public required string Type { get; set; }
    public required string Payload { get; set; }
    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeliveredAt { get; set; }
    public MessageStatus Status { get; set; } = MessageStatus.Received;
    public int Attempts { get; set; }
    public string? LastError { get; set; }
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
    }
}
