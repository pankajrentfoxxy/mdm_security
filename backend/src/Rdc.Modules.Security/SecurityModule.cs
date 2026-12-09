using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Rdc.Platform;

namespace Rdc.Modules.Security;

public sealed class SecurityModule : IModule
{
    public string Name => "Security";

    public void Register(Microsoft.Extensions.DependencyInjection.IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration config) =>
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<ISecurityEvents, SecurityEventService>(services);

    public void MapEndpoints(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder app) => SecurityEndpoints.Map(app);
}

internal enum SecurityEventType
{
    AgentMissing, ServiceStopped, ServiceUnhealthy, SignatureMismatch, CertInvalid, ReplayRejected,
    WrongDeviceRejected, ExpiredRejected, ClockSkew, UnenrolledTelemetry, UpdateFailed,
    /// <summary>Phase 2 additions (ADR-0010): the agent refused an unknown command type / a command signed for an older policy.</summary>
    UnknownTypeRejected, StalePolicyRejected,
    /// <summary>Phase 3: a sealed break-glass account was enabled by two Platform Admins (alert for Security Approvers).</summary>
    BreakGlassEnabled,
}

internal enum Severity { Low, Medium, High, Critical }
internal enum EventSource { Agent, Backend }
internal enum AlertStatus { Open, Acknowledged, Resolved }

internal sealed class SecurityEvent
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid? DeviceId { get; set; }
    public SecurityEventType Type { get; set; }
    public Severity Severity { get; set; }
    public EventSource Source { get; set; }
    public required string Details { get; set; }
    public bool? SignatureValid { get; set; }
    /// <summary>Agent-generated id, for idempotent re-sends.</summary>
    public Guid? AgentEventId { get; set; }
    public AlertStatus Status { get; set; } = AlertStatus.Open;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

internal sealed class SecurityEventConfig : IEntityTypeConfiguration<SecurityEvent>
{
    public void Configure(EntityTypeBuilder<SecurityEvent> b)
    {
        b.ToTable("security_events");
        b.Property(x => x.Details).HasColumnType("jsonb");
        b.HasIndex(x => new { x.Status, x.Type });
        b.HasIndex(x => new { x.DeviceId, x.CreatedAt });
        b.HasIndex(x => x.AgentEventId).IsUnique();
    }
}
