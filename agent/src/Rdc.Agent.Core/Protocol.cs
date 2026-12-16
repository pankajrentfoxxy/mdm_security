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

public enum ComponentHealth { Healthy, Warning, Unhealthy, Unknown }
public enum DiskBus { Nvme, Sata, Sas, Usb, Other, Unknown }
public enum Toggle { On, Off, Unknown }

public sealed record DiskComponent(string? Serial, string? Model, long SizeBytes, DiskBus Bus, ComponentHealth Health);
public sealed record MemoryComponent(string? Serial, string? Slot, long CapacityBytes, string? Manufacturer, string? PartNumber);
public sealed record BatteryComponent(string? Serial, int? DesignCapacityMwh, int? FullChargeCapacityMwh, int? CycleCount);
public sealed record Baseboard(string? Manufacturer, string? Product, string? Serial);

/// <summary>Component identifiers for change detection (ADR-0018). Network adapters only as <see cref="NicIds"/> (keyed hashes).</summary>
public sealed record Components(IReadOnlyList<DiskComponent> Disks, IReadOnlyList<MemoryComponent> Memory, IReadOnlyList<BatteryComponent> Batteries,
    Baseboard? Baseboard, IReadOnlyList<string> NicIds)
{
    /// <summary>HMAC-SHA256 keyed by the device id, so the same adapter is recognisable on this device only and the MAC is never sent.</summary>
    public static string NicId(Guid deviceId, string mac)
    {
        var normalised = new string(mac.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        return Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(deviceId.ToByteArray(), System.Text.Encoding.ASCII.GetBytes(normalised)));
    }

    /// <summary>Placeholder serials that firmware vendors ship ("To be filled by O.E.M.", all zeros…) mean "no serial".</summary>
    public static string? CleanSerial(string? s)
    {
        var t = s?.Trim();
        if (string.IsNullOrEmpty(t) || t.All(c => c is '0' or ' ' or '-' or '.')) return null;
        string[] junk = ["to be filled by o.e.m.", "default string", "not specified", "none", "n/a", "serial number", "sernum0", "sernum1", "0x00000000"];
        return junk.Contains(t.ToLowerInvariant()) ? null : t.Length <= 64 ? t : t[..64];
    }
}

public sealed record Posture(Toggle DefenderRealtime, Toggle Firewall, DateTimeOffset? LastUpdateInstalledAt, bool? LocalAdminSignedIn,
    DateTimeOffset? LastBootAt, bool SafeMode);

public sealed record InventoryPayload(
    string Manufacturer, string Model, string SerialNumber, string? BiosVendor, string? BiosVersion, string OsEdition, string OsBuild,
    TpmInfo Tpm, SecureBootState SecureBoot, string? Cpu, long? RamBytes, IReadOnlyList<DiskInfo> Disks,
    IReadOnlyList<BitLockerVolume> BitlockerVolumes, bool DomainJoined, bool EntraJoined, bool? MdmEnrolled, bool UserLoggedOn,
    Components Components, Posture Posture)
{
    public int SchemaVersion => 2;
}

public sealed record EnrollRequest(string EnrollmentToken, string CsrPem, string SerialNumber, string Manufacturer, string Model,
    KeyProtection KeyProtection, string AgentVersion);

public sealed record RenewRequest(string CsrPem, KeyProtection KeyProtection);

public sealed record SigningKey(string KeyId, string Algorithm, string PublicKeySpki, DateTimeOffset NotBefore, DateTimeOffset? NotAfter);

public sealed record HeartbeatConfig(int IntervalSeconds, int JitterPercent);

public sealed record EnrollResponse(Guid DeviceId, Guid EnrollmentId, string CertificatePem, string CaCertificatePem, DateTimeOffset CertNotAfter,
    IReadOnlyList<SigningKey> CommandSigningKeys, HeartbeatConfig Heartbeat, IReadOnlyList<SigningKey>? UpdateSigningKeys = null, string? UnlockKey = null);

public sealed record HeartbeatResponse(int NextIntervalSeconds, int JitterPercent, bool PendingCommands, int? PolicyVersion, bool WatchdogRestore = true,
    System.Text.Json.Nodes.JsonObject? LockControl = null, bool SoftwareInventory = false);

/// <summary>Machine-wide installed programs (ADR-0025). Sent only when the backend asks for it in the heartbeat response.</summary>
public sealed record SoftwareItem(string Name, string? Version, string? Publisher);
public sealed record SoftwarePayload(IReadOnlyList<SoftwareItem> Items)
{
    public int SchemaVersion => 1;
}

/// <summary>Never logged; sent only over mTLS (ADR-0022).</summary>
public sealed record BitLockerEscrowRequest(string Volume, string ProtectorId, string RecoveryPassword);

public sealed record AgentCommandsResponse(IReadOnlyList<System.Text.Json.Nodes.JsonObject> Commands);

/// <summary>RFC 9457 problem from the backend; <see cref="Code"/> is stable.</summary>
public sealed class RdcApiException(int status, string code, string? detail) : Exception($"{status} {code}: {detail}")
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}
