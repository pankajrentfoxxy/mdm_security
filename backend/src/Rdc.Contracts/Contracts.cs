using System.Text.Json.Nodes;

namespace Rdc.Contracts;

public enum Role
{
    Auditor,
    ItSupport,
    Operations,
    Finance,
    SecurityAdmin,
    SecurityApprover,
    PlatformAdmin,
}

/// <summary>Cursor page. next_cursor is null on the last page.</summary>
public sealed record Page<T>(IReadOnlyList<T> Items, string? NextCursor);

public sealed record MeDto(Guid Id, string Email, string DisplayName, IReadOnlyList<Role> Roles, IReadOnlyList<string> Permissions, DateTimeOffset AsOf);

public sealed record RoleAssignmentDto(Guid Id, Role Role, Guid GrantedBy, DateTimeOffset GrantedAt, DateTimeOffset? ExpiresAt, DateTimeOffset? RevokedAt);

public sealed record UserDto(Guid Id, string Email, string DisplayName, string Status, bool IsBreakGlass, DateTimeOffset? LastAuthAt, IReadOnlyList<RoleAssignmentDto> Roles);

public sealed record GrantRoleRequest(Role Role, string Reason, DateTimeOffset? ExpiresAt);

public sealed record RevokeRoleRequest(string Reason);

public sealed record AuditEventDto(
    Guid Id, long Seq, DateTimeOffset OccurredAt, string ActorType, string ActorId, string? ActorIp, string Action,
    string TargetType, string? TargetId, Guid CorrelationId, JsonNode? Before, JsonNode? After, string? Reason,
    bool BreakGlass, string PrevHash, string Hash);

public sealed record ChainStatusDto(bool Verified, long EventCount, long? LastSeq, string? LastHash, long? FirstBrokenSeq, string? Problem, DateTimeOffset VerifiedAt);

// ---------- Devices (RDC-001) ----------

public sealed record RegisterDeviceRequest(string RentfoxxyAssetId, string SerialNumber, string Manufacturer, string Model, bool BusinessCritical, string? Reason);

public sealed record UpdateDeviceRequest(string? Manufacturer, string? Model, bool? BusinessCritical, string Reason);

public sealed record DeviceListItemDto(
    Guid Id, string RentfoxxyAssetId, string SerialNumber, string Manufacturer, string Model, string LifecycleState,
    string Presence, string Health, DateTimeOffset? LastSeenAt, bool BusinessCritical, bool Enrolled, DateTimeOffset CreatedAt);

public sealed record EnrollmentDto(Guid Id, string Status, string KeyProtection, string CertThumbprint, DateTimeOffset CertNotAfter, string AgentVersion, DateTimeOffset EnrolledAt);

public sealed record HardwareRevisionDto(Guid Id, string Manufacturer, string Model, string? TpmVersion, string? BiosVendor);

public sealed record LatestHeartbeatDto(DateTimeOffset ReceivedAt, string AgentVersion, string OsEdition, string OsBuild, long UptimeS,
    string Power, int? BatteryPercent, string Network, string ServiceHealth, int? PolicyVersionApplied, bool OsSupported);

public sealed record QcStatusDto(bool CertificateOk, bool HeartbeatOk, string TestNotice, DateTimeOffset? SignedOffAt, Guid? SignedOffBy);

public sealed record DeviceDetailDto(
    Guid Id, string RentfoxxyAssetId, string SerialNumber, string Manufacturer, string Model, HardwareRevisionDto? HardwareRevision,
    string LifecycleState, string Presence, string Health, DateTimeOffset? LastSeenAt, bool BusinessCritical, DateTimeOffset CreatedAt,
    EnrollmentDto? Enrollment, LatestHeartbeatDto? LatestHeartbeat, JsonNode? LatestInventory, DateTimeOffset? InventoryCapturedAt,
    int OpenAlerts, QcStatusDto Qc, DateTimeOffset AsOf);

public sealed record HeartbeatBucketDto(DateTimeOffset Hour, int Received, int Expected);

public sealed record QcSignOffRequest(string Notes);

// ---------- Enrollment (RDC-001/002) ----------

public sealed record EnrollmentTokenDto(Guid Id, Guid DeviceId, string Token, DateTimeOffset ExpiresAt);

[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record EnrollRequest(string EnrollmentToken, string CsrPem, string SerialNumber, string Manufacturer, string Model,
    string KeyProtection, string AgentVersion);

public sealed record SigningKeyDto(string KeyId, string Algorithm, string PublicKeySpki, DateTimeOffset NotBefore, DateTimeOffset? NotAfter);

public sealed record HeartbeatConfigDto(int IntervalSeconds, int JitterPercent);

public sealed record EnrollResponse(Guid DeviceId, Guid EnrollmentId, string CertificatePem, string CaCertificatePem, DateTimeOffset CertNotAfter,
    IReadOnlyList<SigningKeyDto> CommandSigningKeys, HeartbeatConfigDto Heartbeat);

[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record RenewCertificateRequest(string CsrPem, string KeyProtection);

// ---------- Telemetry (RDC-003/004) ----------

public sealed record HeartbeatResponse(int NextIntervalSeconds, int JitterPercent, bool PendingCommands, int? PolicyVersion);

// ---------- Security events ----------

public sealed record SecurityEventDto(Guid Id, Guid? DeviceId, string Type, string Severity, string Source, JsonNode? Details,
    bool? SignatureValid, string Status, DateTimeOffset CreatedAt);

public sealed record QcQueueItemDto(Guid DeviceId, string RentfoxxyAssetId, string SerialNumber, string Model, string LifecycleState,
    bool CertificateOk, bool HeartbeatOk, string TestNotice, string? KeyProtection, DateTimeOffset? EnrolledAt, DateTimeOffset? LastSeenAt,
    DateTimeOffset? QcPassedAt);
