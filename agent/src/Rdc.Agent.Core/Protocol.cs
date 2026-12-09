using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rdc.Agent.Core;

// Wire contract with the RDC backend. Payloads must validate against shared/telemetry/*.schema.json
// (checked by Rdc.Agent.Core.Tests). Adding a field here without an ADR + privacy sign-off is forbidden.

public static class Wire
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };
}

public enum PowerSource { Ac, Battery, Unknown }
public enum NetworkType { Wired, Wifi, Cellular, None, Unknown }
public enum ServiceHealth { Healthy, Degraded, Unhealthy }
public enum SecureBootState { Enabled, Disabled, Unsupported, Unknown }
public enum KeyProtection { Tpm, SoftwareDpapi }

public sealed record HeartbeatPayload(
    string AgentVersion, string OsEdition, string OsBuild, long UptimeS, PowerSource PowerSource, int? BatteryPercent,
    NetworkType NetworkType, ServiceHealth ServiceHealth, int? PolicyVersionApplied, DateTimeOffset AgentClock)
{
    public int SchemaVersion => 1;
}

public sealed record TpmInfo(bool Present, string? Version);
public sealed record DiskInfo(string? Model, long SizeBytes);
public sealed record BitLockerVolume(string MountPoint, string Protection);

public sealed record InventoryPayload(
    string Manufacturer, string Model, string SerialNumber, string? BiosVendor, string? BiosVersion, string OsEdition, string OsBuild,
    TpmInfo Tpm, SecureBootState SecureBoot, string? Cpu, long? RamBytes, IReadOnlyList<DiskInfo> Disks,
    IReadOnlyList<BitLockerVolume> BitlockerVolumes, bool DomainJoined, bool EntraJoined, bool? MdmEnrolled, bool UserLoggedOn)
{
    public int SchemaVersion => 1;
}

public sealed record EnrollRequest(string EnrollmentToken, string CsrPem, string SerialNumber, string Manufacturer, string Model,
    KeyProtection KeyProtection, string AgentVersion);

public sealed record RenewRequest(string CsrPem, KeyProtection KeyProtection);

public sealed record SigningKey(string KeyId, string Algorithm, string PublicKeySpki, DateTimeOffset NotBefore, DateTimeOffset? NotAfter);

public sealed record HeartbeatConfig(int IntervalSeconds, int JitterPercent);

public sealed record EnrollResponse(Guid DeviceId, Guid EnrollmentId, string CertificatePem, string CaCertificatePem, DateTimeOffset CertNotAfter,
    IReadOnlyList<SigningKey> CommandSigningKeys, HeartbeatConfig Heartbeat);

public sealed record HeartbeatResponse(int NextIntervalSeconds, int JitterPercent, bool PendingCommands, int? PolicyVersion);

public sealed record AgentCommandsResponse(IReadOnlyList<System.Text.Json.Nodes.JsonObject> Commands);

/// <summary>RFC 9457 problem from the backend; <see cref="Code"/> is stable.</summary>
public sealed class RdcApiException(int status, string code, string? detail) : Exception($"{status} {code}: {detail}")
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}
