using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;

namespace Rdc.Platform;

// Cross-module contracts. Modules never reference each other (ADR-0001); one module implements a port,
// others consume it. Values are plain strings/records so no entity type leaks across modules.

public sealed record DeviceRef(Guid Id, string AssetId, string SerialNumber, string Manufacturer, string Model, string LifecycleState, Guid? CurrentEnrollmentId);

public sealed record HardwareInfo(string Manufacturer, string Model, string? TpmVersion, string? BiosVendor);

/// <summary>Implemented by Devices.</summary>
public interface IDeviceRegistry
{
    Task<DeviceRef?> FindAsync(Guid deviceId, CancellationToken ct = default);
    /// <summary>Moves lifecycle only if the device is currently in one of <paramref name="from"/>. Returns false otherwise.</summary>
    Task<bool> TransitionAsync(Guid deviceId, IReadOnlyCollection<string> from, string to, CancellationToken ct = default);
    Task SetCurrentEnrollmentAsync(Guid deviceId, Guid? enrollmentId, CancellationToken ct = default);
    /// <param name="health">healthy, degraded or unhealthy, as reported by the agent.</param>
    Task RecordSeenAsync(Guid deviceId, DateTimeOffset at, string health, CancellationToken ct = default);
    Task RecordHardwareAsync(Guid deviceId, HardwareInfo hw, CancellationToken ct = default);
}

public sealed record DeviceIdentity(Guid DeviceId, Guid EnrollmentId, string CertThumbprint);

public sealed record EnrollmentSummary(Guid EnrollmentId, string Status, string KeyProtection, string CertThumbprint, DateTimeOffset CertNotAfter,
    string AgentVersion, DateTimeOffset EnrolledAt);

/// <summary>Implemented by Enrollment.</summary>
public interface IDeviceIdentityService
{
    /// <summary>Active enrollment for a client certificate that chains to the RDC device CA and is in validity; else null with a reason.</summary>
    Task<(DeviceIdentity? Identity, string? Reason)> ResolveAsync(X509Certificate2 cert, CancellationToken ct = default);
    Task<IReadOnlyDictionary<Guid, EnrollmentSummary>> GetCurrentAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken ct = default);
}

public sealed record HeartbeatSummary(DateTimeOffset ReceivedAt, string AgentVersion, string OsEdition, string OsBuild, long UptimeS,
    string Power, int? BatteryPercent, string Network, string ServiceHealth, int? PolicyVersionApplied);

public sealed record HeartbeatBucket(DateTimeOffset Hour, int Received);

/// <summary>Implemented by Telemetry.</summary>
public interface ITelemetryQuery
{
    Task<IReadOnlyDictionary<Guid, HeartbeatSummary>> LatestHeartbeatsAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken ct = default);
    Task<(DateTimeOffset CapturedAt, JsonNode Payload)?> LatestInventoryAsync(Guid deviceId, CancellationToken ct = default);
    Task<IReadOnlyList<HeartbeatBucket>> HourlyBucketsAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);
}

/// <summary>Implemented by Security. Raising an event never triggers a command (no punitive automation).</summary>
public interface ISecurityEvents
{
    /// <param name="type">snake_case SecurityEvent type, e.g. "unenrolled_telemetry".</param>
    Task RaiseAsync(string type, string severity, Guid? deviceId, JsonObject details, bool? signatureValid = null, CancellationToken ct = default);
    Task<int> CountOpenAsync(Guid deviceId, CancellationToken ct = default);
}

/// <summary>The authenticated device for the current agent request (set by the agent auth middleware).</summary>
public sealed class DeviceContext
{
    public DeviceIdentity? Identity { get; set; }
    public X509Certificate2? Certificate { get; set; }
    public DeviceIdentity Required => Identity ?? throw new InvalidOperationException("No authenticated device");
}

/// <summary>Heartbeat and presence settings (A3). Server-configurable; interval clamped to 5–15 minutes.</summary>
public sealed class HeartbeatOptions
{
    public int IntervalSeconds { get; set; } = 600;
    public int JitterPercent { get; set; } = 30;
    public int StaleAfterMissedIntervals { get; set; } = 3;
    public int OfflineAfterHours { get; set; } = 24;

    public int EffectiveIntervalSeconds => Math.Clamp(IntervalSeconds, 300, 900);
    public TimeSpan StaleAfter => TimeSpan.FromSeconds(EffectiveIntervalSeconds * StaleAfterMissedIntervals);
    public TimeSpan OfflineAfter => TimeSpan.FromHours(OfflineAfterHours);
}
