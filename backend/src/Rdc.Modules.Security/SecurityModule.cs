using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Rdc.Platform;

namespace Rdc.Modules.Security;

public sealed class SecurityModule : IModule
{
    public string Name => "Security";
}

internal enum SecurityEventType
{
    AgentMissing, ServiceStopped, ServiceUnhealthy, SignatureMismatch, CertInvalid, ReplayRejected,
    WrongDeviceRejected, ExpiredRejected, ClockSkew, UnenrolledTelemetry, UpdateFailed,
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
    }
}
