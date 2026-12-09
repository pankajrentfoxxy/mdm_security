using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Rdc.Agent.Core;

namespace Rdc.Agent.Service;

/// <summary>
/// Reads ONLY the allow-listed fields (shared/telemetry/*.schema.json). Read-only: nothing here changes BitLocker, Secure Boot,
/// TPM, Defender or any other security setting. Anything unreadable (e.g. TPM/BitLocker WMI when not elevated) becomes "unknown".
/// </summary>
internal static partial class Collectors
{
    public static string AgentVersion => typeof(Collectors).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    public static (string Serial, string Manufacturer, string Model) Identity()
    {
        var bios = First("SELECT SerialNumber FROM Win32_BIOS");
        var cs = First("SELECT Manufacturer, Model FROM Win32_ComputerSystem");
        return (Str(bios, "SerialNumber") ?? "", Str(cs, "Manufacturer") ?? "", Str(cs, "Model") ?? "");
    }

    public static HeartbeatPayload Heartbeat(ServiceHealth health, int? policyVersion, TimeProvider clock)
    {
        var (power, battery) = Power();
        return new HeartbeatPayload(AgentVersion, OsEdition(), OsBuild(), Environment.TickCount64 / 1000, power, battery, Network(),
            health, policyVersion, clock.GetUtcNow());
    }

    public static InventoryPayload Inventory()
    {
        var bios = First("SELECT SerialNumber, Manufacturer, SMBIOSBIOSVersion FROM Win32_BIOS");
        var cs = First("SELECT Manufacturer, Model, PartOfDomain, TotalPhysicalMemory, UserName FROM Win32_ComputerSystem");
        var cpu = First("SELECT Name FROM Win32_Processor");
        var disks = All("SELECT Model, Size, MediaType FROM Win32_DiskDrive")
            .Where(d => Str(d, "MediaType")?.Contains("Fixed", StringComparison.OrdinalIgnoreCase) == true)
            .Select(d => new DiskInfo(Trunc(Str(d, "Model"), 100), (long)(Num(d, "Size") ?? 0))).Take(16).ToList();
        return new InventoryPayload(
            Trunc(Str(cs, "Manufacturer"), 100) ?? "", Trunc(Str(cs, "Model"), 100) ?? "", Trunc(Str(bios, "SerialNumber"), 64) ?? "",
            Trunc(Str(bios, "Manufacturer"), 100), Trunc(Str(bios, "SMBIOSBIOSVersion"), 100), OsEdition(), OsBuild(),
            Tpm(), SecureBoot(), Trunc(Str(cpu, "Name"), 200), (long?)Num(cs, "TotalPhysicalMemory"), disks, BitLocker(),
            cs?["PartOfDomain"] is true, EntraJoined(), MdmEnrolled(),
            UserLoggedOn: !string.IsNullOrEmpty(Str(cs, "UserName"))); // presence only; the name is never sent
    }

    // ---------- OS ----------

    public static string OsEdition()
    {
        var caption = Str(First("SELECT Caption FROM Win32_OperatingSystem"), "Caption") ?? "Windows";
        return Trunc(caption.Replace("Microsoft ", "", StringComparison.Ordinal).Trim(), 64)!;
    }

    public static string OsBuild()
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        var build = k?.GetValue("CurrentBuildNumber") as string ?? Environment.OSVersion.Version.Build.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var ubr = k?.GetValue("UBR") is int u ? u : 0;
        return FormattableString.Invariant($"10.0.{build}.{ubr}");
    }

    // ---------- Security posture (read-only) ----------

    private static TpmInfo Tpm()
    {
        try
        {
            var tpm = First("SELECT IsEnabled_InitialValue, SpecVersion FROM Win32_Tpm", @"root\cimv2\Security\MicrosoftTpm");
            if (tpm is null) return new TpmInfo(false, null);
            var spec = Str(tpm, "SpecVersion") ?? "";
            return new TpmInfo(true, spec.StartsWith("2.0", StringComparison.Ordinal) ? "2.0" : spec.StartsWith("1.2", StringComparison.Ordinal) ? "1.2" : null);
        }
        catch (ManagementException)
        {
            // Not elevated: fall back to "does the TPM key storage provider work?" (only TPM 2.0 supports it for our keys).
            return DeviceKey.TpmAvailable() ? new TpmInfo(true, "2.0") : new TpmInfo(false, null);
        }
    }

    private static SecureBootState SecureBoot()
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State");
        return k?.GetValue("UEFISecureBootEnabled") switch
        {
            1 => SecureBootState.Enabled,
            0 => SecureBootState.Disabled,
            null when k is null => SecureBootState.Unsupported, // legacy BIOS boot has no such key
            _ => SecureBootState.Unknown,
        };
    }

    private static List<BitLockerVolume> BitLocker()
    {
        try
        {
            return All("SELECT DriveLetter, ProtectionStatus, VolumeType FROM Win32_EncryptableVolume", @"root\cimv2\Security\MicrosoftVolumeEncryption")
                .Where(v => Str(v, "DriveLetter") is { Length: 2 })
                .Select(v => new BitLockerVolume(Str(v, "DriveLetter")!.ToUpperInvariant(),
                    Num(v, "ProtectionStatus") switch { 1 => "on", 0 => "off", _ => "unknown" }))
                .Take(26).ToList();
        }
        catch (ManagementException)
        {
            // Not elevated: report the fixed drives with unknown status rather than guessing.
            return DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed)
                .Select(d => new BitLockerVolume(d.Name[..2].ToUpperInvariant(), "unknown")).Take(26).ToList();
        }
    }

    private static bool EntraJoined()
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\CloudDomainJoin\JoinInfo");
        return k?.SubKeyCount > 0;
    }

    /// <summary>Yes/no only. Which MDM (or its server) is never collected.</summary>
    private static bool? MdmEnrolled()
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Enrollments");
        if (k is null) return null;
        foreach (var name in k.GetSubKeyNames())
        {
            using var e = k.OpenSubKey(name);
            if (e?.GetValue("EnrollmentState") is 1 && e.GetValue("ProviderID") is string { Length: > 0 }) return true;
        }
        return false;
    }

    // ---------- Power and network (types only: no SSID, no MAC, no IP) ----------

    private static (PowerSource, int?) Power()
    {
        if (!GetSystemPowerStatus(out var s)) return (PowerSource.Unknown, null);
        var source = s.ACLineStatus switch { 1 => PowerSource.Ac, 0 => PowerSource.Battery, _ => PowerSource.Unknown };
        int? pct = s.BatteryFlag == 128 || s.BatteryLifePercent > 100 ? null : s.BatteryLifePercent; // 128 = no battery
        return (source, pct);
    }

    private static NetworkType Network()
    {
        var up = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                        && n.GetIPProperties().GatewayAddresses.Count > 0)
            .Select(n => n.NetworkInterfaceType).ToList();
        if (up.Count == 0) return NetworkType.None;
        if (up.Contains(NetworkInterfaceType.Ethernet) || up.Contains(NetworkInterfaceType.GigabitEthernet)) return NetworkType.Wired;
        if (up.Contains(NetworkInterfaceType.Wireless80211)) return NetworkType.Wifi;
        if (up.Contains(NetworkInterfaceType.Wwanpp) || up.Contains(NetworkInterfaceType.Wwanpp2)) return NetworkType.Cellular;
        return NetworkType.Unknown;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public int BatteryLifeTime, BatteryFullLifeTime;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus(out SystemPowerStatus status);

    // ---------- WMI helpers ----------

    private static ManagementBaseObject? First(string query, string scope = @"root\cimv2") => All(query, scope).FirstOrDefault();

    private static List<ManagementBaseObject> All(string query, string scope = @"root\cimv2")
    {
        using var s = new ManagementObjectSearcher(scope, query);
        return s.Get().Cast<ManagementBaseObject>().ToList();
    }

    private static string? Str(ManagementBaseObject? o, string p) => (o?[p] as string)?.Trim() is { Length: > 0 } v ? v : null;

    private static double? Num(ManagementBaseObject? o, string p) => o?[p] is { } v ? Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture) : null;

    private static string? Trunc(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
}
