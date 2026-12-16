using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Rdc.Platform;
using Rdc.Platform.Db;

namespace Rdc.Modules.Commands;

public sealed class CommandsModule : IModule
{
    public string Name => "Commands";

    public void Register(Microsoft.Extensions.DependencyInjection.IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration config) =>
        CommandsRegistration.Register(services);

    public void MapEndpoints(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder app)
    {
        CommandEndpoints.Map(app);
        AgentCommandEndpoints.Map(app);
        VendorLockEndpoints.Map(app);
        LostModeEndpoints.Map(app);
        WipeEndpoints.Map(app);
    }
}

/// <summary>PRD lifecycle plus REJECTED and CANCELLED (ADR-0006). Terminal: Executed, Failed, Expired, Rejected, Cancelled.</summary>
internal enum CommandState
{
    Requested, PolicyChecked, AwaitingApproval, Approved, Queued, Delivered,
    Executed, Failed, Expired, Rejected, Cancelled,
}

internal enum Sensitivity { Standard, Sensitive, Destructive }

internal sealed class Command
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid CorrelationId { get; set; }
    public Guid DeviceId { get; set; }
    public required string Type { get; set; }
    public required string Payload { get; set; }
    /// <summary>Required, min 10 chars (DB check).</summary>
    public required string Reason { get; set; }
    public Guid RequestedBy { get; set; }
    public Sensitivity Sensitivity { get; set; }
    public CommandState State { get; set; } = CommandState.Requested;
    public int? PolicyVersion { get; set; }
    public required string Nonce { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public string? KeyId { get; set; }
    public string? Signature { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeliveredAt { get; set; }
    public DateTimeOffset? AckedAt { get; set; }
    public DateTimeOffset? ExecutedAt { get; set; }
    public string? ResultCode { get; set; }
    public string? ResultDetail { get; set; }
    /// <summary>Requester ticked "this device is business-critical, I understand the impact" (lock only).</summary>
    public bool BusinessCriticalAcknowledged { get; set; }
    public DateTimeOffset? QueuedAt { get; set; }
    /// <summary>The signed envelope exactly as delivered (ADR-0003, ADR-0010).</summary>
    public string? Envelope { get; set; }
    /// <summary>The agent's signed receipt / result messages, kept as evidence.</summary>
    public string? Receipt { get; set; }
    public string? Result { get; set; }
}

internal sealed class CommandTransition : IAppendOnly
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid CommandId { get; set; }
    public CommandState? FromState { get; set; }
    public CommandState ToState { get; set; }
    public ActorType ActorType { get; set; }
    public required string ActorId { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
}

internal sealed class CommandConfig : IEntityTypeConfiguration<Command>
{
    public void Configure(EntityTypeBuilder<Command> b)
    {
        b.ToTable("commands", t => t.HasCheckConstraint("ck_commands_reason_min_len", "char_length(btrim(reason)) >= 10"));
        b.Property(x => x.Payload).HasColumnType("jsonb");
        b.Property(x => x.Envelope).HasColumnType("jsonb");
        b.Property(x => x.Receipt).HasColumnType("jsonb");
        b.Property(x => x.Result).HasColumnType("jsonb");
        b.HasIndex(x => x.Nonce).IsUnique();
        b.HasIndex(x => new { x.DeviceId, x.State });
        b.HasIndex(x => x.CorrelationId);
        b.HasIndex(x => x.ExpiresAt).HasFilter("state NOT IN ('executed','failed','expired','rejected','cancelled')");
    }
}

internal sealed class CommandTransitionConfig : IEntityTypeConfiguration<CommandTransition>
{
    public void Configure(EntityTypeBuilder<CommandTransition> b)
    {
        b.ToTable("command_transitions");
        b.HasOne<Command>().WithMany().HasForeignKey(x => x.CommandId);
        b.HasIndex(x => new { x.CommandId, x.At });
    }
}
