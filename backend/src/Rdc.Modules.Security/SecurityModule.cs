using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Rdc.Platform;

namespace Rdc.Modules.Security;

public sealed class SecurityModule : IModule
{
    public string Name => "Security";

    public void Register(Microsoft.Extensions.DependencyInjection.IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration config)
    {
        services.AddScoped<ISecurityEvents, SecurityEventService>();
        services.Configure<SmtpOptions>(config.GetSection("Smtp"));
        services.AddHttpClient(PublicHttp.Client, c => c.Timeout = TimeSpan.FromSeconds(15)).ConfigurePrimaryHttpMessageHandler(PublicHttp.Handler);
        services.AddSingleton<AlertDeliveryWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<AlertDeliveryWorker>());
    }

    public void MapEndpoints(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder app)
    {
        SecurityEndpoints.Map(app);
        AlertChannelEndpoints.Map(app);
    }
}

internal enum SecurityEventType
{
    AgentMissing, ServiceStopped, ServiceUnhealthy, SignatureMismatch, CertInvalid, ReplayRejected,
    WrongDeviceRejected, ExpiredRejected, ClockSkew, UnenrolledTelemetry, UpdateFailed,
    /// <summary>Phase 2 additions (ADR-0010): the agent refused an unknown command type / a command signed for an older policy.</summary>
    UnknownTypeRejected, StalePolicyRejected,
    /// <summary>Phase 3: a sealed break-glass account was enabled by two Platform Admins (alert for Security Approvers).</summary>
    BreakGlassEnabled,
    /// <summary>M2 (ADR-0020): agent tamper signals.</summary>
    AgentUninstalled, WatchdogRestart, SafeModeBoot, UpdateRolledBack,
    /// <summary>M2 (ADR-0018): from inventory v2 against the component baseline and the previous snapshot.</summary>
    ComponentChanged, BitlockerOff, SecureBootOff, DefenderOff, FirewallOff, JoinStateChanged, DiskHealthFailing, BatteryHealthFailing,
    /// <summary>M3 (ADR-0022): Vendor Lock signals from the agent.</summary>
    VendorLockApplied, UnlockCodeUsed, UnlockCodeFailed, UnlockBackoff, LockBypassSuspected, CheckinRestricted, CheckinCleared,
    /// <summary>M2: one user requested 10+ sensitive commands within an hour (S21).</summary>
    MassAction,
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
    /// <summary>Owner: whoever acknowledged it.</summary>
    public Guid? AcknowledgedBy { get; set; }
    public DateTimeOffset? AcknowledgedAt { get; set; }
    public Guid? ResolvedBy { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public string? ResolutionNote { get; set; }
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
