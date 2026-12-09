using System.Text.Json;

namespace Rdc.Agent.Core;

/// <summary>
/// What the agent remembers after enrollment. The private key lives in the TPM / CNG key store,
/// referenced by <see cref="KeyName"/>. <see cref="PolicyVersion"/> = highest policy epoch the backend has reported; commands signed
/// under an older one are refused. File is ACL'd to SYSTEM + Administrators by the installer.
/// </summary>
public sealed record AgentState(
    Guid DeviceId, Guid EnrollmentId, string KeyName, KeyProtection KeyProtection, string CertThumbprint, DateTimeOffset CertNotAfter,
    string CaCertificatePem, IReadOnlyList<SigningKey> CommandSigningKeys, int IntervalSeconds, int JitterPercent, int? PolicyVersion = null,
    IReadOnlyList<SigningKey>? UpdateSigningKeys = null, bool WatchdogRestore = true,
    /// <summary>K_dev for offline unlock codes (ADR-0022), DPAPI machine-scope protected, base64. The only secret in this file.</summary>
    string? UnlockKeyProtected = null)
{
    public static AgentState? Load(string path) =>
        File.Exists(path) ? JsonSerializer.Deserialize<AgentState>(File.ReadAllText(path), Wire.Json) : null;

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Wire.Json));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Renew when less than a third of a 90-day certificate remains.</summary>
    public bool NeedsRenewal(DateTimeOffset now) => CertNotAfter - now < TimeSpan.FromDays(30);
}
