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

    public static InventoryPayload Inventory(Guid deviceId)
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
            UserLoggedOn: !string.IsNullOrEmpty(Str(cs, "UserName")), // presence only; the name is never sent
            ComponentList(deviceId), PostureNow(Str(cs, "UserName")));
    }

    // ---------- Components (ADR-0018): identifiers for change detection, read-only ----------

    /// <summary>
    /// Programs installed for the whole machine, from the Windows uninstall list (ADR-0025). Never per-user installs: the user's own hive is
    /// not read. Windows updates and hidden components are left out.
    /// </summary>
    public static SoftwarePayload Software() => new(new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" }
        .SelectMany(path => Safe(() => InstalledIn(path), []))
        .DistinctBy(s => (s.Name, s.Version)).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).Take(1000).ToList());

    private static List<SoftwareItem> InstalledIn(string path)
    {
        using var root = Registry.LocalMachine.OpenSubKey(path);
        var found = new List<SoftwareItem>();
        foreach (var name in root?.GetSubKeyNames() ?? [])
        {
            using var k = root!.OpenSubKey(name);
            if (k?.GetValue("DisplayName") is not string display || string.IsNullOrWhiteSpace(display) || k.GetValue("SystemComponent") is 1 || k.GetValue("ParentKeyName") is not null) continue;
            static string? Text(object? v, int max) => v is string s && !string.IsNullOrWhiteSpace(s) ? Trunc(s.Trim(), max) : null;
            found.Add(new SoftwareItem(Text(display, 200)!, Text(k.GetValue("DisplayVersion"), 64), Text(k.GetValue("Publisher"), 120)));
        }
        return found;
    }

    private static Components ComponentList(Guid deviceId) => new(Safe(DiskComponents, []), Safe(MemoryComponents, []), Safe(BatteryComponents, []),
        Safe(BaseboardInfo, null), Safe(() => NicIds(deviceId), []));

    private static T Safe<T>(Func<T> read, T fallback)
    {
        try { return read(); }
        // A collector that fails reports "unknown"/empty; it must never stop the heartbeat or the rest of the inventory.
        catch (Exception e) when (e is not OutOfMemoryException) { return fallback; }
    }

    private static List<DiskComponent> DiskComponents() =>
        All("SELECT SerialNumber, FriendlyName, Size, BusType, HealthStatus FROM MSFT_PhysicalDisk", @"root\Microsoft\Windows\Storage")
            .Where(d => Num(d, "BusType") is not 7) // USB sticks and external drives are not components
            .Select(d => new DiskComponent(Components.CleanSerial(Str(d, "SerialNumber")), Trunc(Str(d, "FriendlyName"), 100), (long)(Num(d, "Size") ?? 0),
                Num(d, "BusType") switch { 17 => DiskBus.Nvme, 11 => DiskBus.Sata, 10 => DiskBus.Sas, _ => DiskBus.Other },
                Num(d, "HealthStatus") switch { 0 => ComponentHealth.Healthy, 1 => ComponentHealth.Warning, 2 => ComponentHealth.Unhealthy, _ => ComponentHealth.Unknown }))
            .Take(16).ToList();

    private static List<MemoryComponent> MemoryComponents() =>
        All("SELECT SerialNumber, DeviceLocator, Capacity, Manufacturer, PartNumber FROM Win32_PhysicalMemory")
            .Select(m => new MemoryComponent(Components.CleanSerial(Str(m, "SerialNumber")), Trunc(Str(m, "DeviceLocator"), 64), (long)(Num(m, "Capacity") ?? 0),
                Trunc(Str(m, "Manufacturer"), 64), Trunc(Str(m, "PartNumber"), 64)))
            .Take(32).ToList();

    /// <summary>root\wmi battery classes (ACPI). Desktops have none; an empty list is normal.</summary>
    private static List<BatteryComponent> BatteryComponents()
    {
        var stat = All("SELECT InstanceName, SerialNumber, DesignedCapacity FROM BatteryStaticData", @"root\wmi");
        var full = All("SELECT InstanceName, FullChargedCapacity FROM BatteryFullChargedCapacity", @"root\wmi").ToDictionary(b => Str(b, "InstanceName") ?? "", b => Num(b, "FullChargedCapacity"));
        var cycles = Safe(() => All("SELECT InstanceName, CycleCount FROM BatteryCycleCount", @"root\wmi").ToDictionary(b => Str(b, "InstanceName") ?? "", b => Num(b, "CycleCount")), []);
        return stat.Select(b =>
        {
            var name = Str(b, "InstanceName") ?? "";
            return new BatteryComponent(Components.CleanSerial(Str(b, "SerialNumber")), (int?)Num(b, "DesignedCapacity"),
                (int?)full.GetValueOrDefault(name), cycles.GetValueOrDefault(name) is { } c and > 0 ? (int)c : null);
        }).Take(4).ToList();
    }

    private static Baseboard? BaseboardInfo()
    {
        var b = First("SELECT Manufacturer, Product, SerialNumber FROM Win32_BaseBoard");
        return b is null ? null : new Baseboard(Trunc(Str(b, "Manufacturer"), 100), Trunc(Str(b, "Product"), 100), Components.CleanSerial(Str(b, "SerialNumber")));
    }

    /// <summary>Built-in (PCI) physical adapters only, as keyed hashes. USB dongles and virtual adapters are ignored.</summary>
    private static List<string> NicIds(Guid deviceId) =>
        All("SELECT MACAddress, PNPDeviceID FROM Win32_NetworkAdapter WHERE PhysicalAdapter = TRUE")
            .Where(n => Str(n, "PNPDeviceID")?.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase) == true && Str(n, "MACAddress") is not null)
            .Select(n => Components.NicId(deviceId, Str(n, "MACAddress")!)).Distinct().Order(StringComparer.Ordinal).Take(8).ToList();

    // ---------- Posture (read-only) ----------

    private static Posture PostureNow(string? signedInUser) => new(
        Safe(Defender, Toggle.Unknown), Safe(Firewall, Toggle.Unknown), Safe(LastUpdate, null),
        signedInUser is null ? null : Safe(() => LocalAdmin.IsMember(signedInUser), null), Safe(LastBoot, null), SafeModeBoot());

    private static Toggle Defender()
    {
        var s = First("SELECT RealTimeProtectionEnabled FROM MSFT_MpComputerStatus", @"root\Microsoft\Windows\Defender");
        return s?["RealTimeProtectionEnabled"] switch { true => Toggle.On, false => Toggle.Off, _ => Toggle.Unknown };
    }

    /// <summary>On only when every profile (domain, private, public) is enabled. Group Policy values win over local ones.</summary>
    private static Toggle Firewall()
    {
        bool? Enabled(string profile)
        {
            using var gpo = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Policies\Microsoft\WindowsFirewall\{profile}");
            if (gpo?.GetValue("EnableFirewall") is int g) return g == 1;
            var local = profile switch { "DomainProfile" => "DomainProfile", "PrivateProfile" => "StandardProfile", _ => "PublicProfile" };
            using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\{local}");
            return k?.GetValue("EnableFirewall") is int v ? v == 1 : null;
        }
        var all = new[] { "DomainProfile", "PrivateProfile", "PublicProfile" }.Select(Enabled).ToList();
        return all.Any(x => x is null) ? Toggle.Unknown : all.All(x => x == true) ? Toggle.On : Toggle.Off;
    }

    private static DateTimeOffset? LastUpdate()
    {
        var dates = All("SELECT InstalledOn FROM Win32_QuickFixEngineering")
            // InstalledOn is "M/d/yyyy" regardless of the display language (invariant globalization: no culture lookups).
            .Select(q => DateTime.TryParseExact(Str(q, "InstalledOn"), ["M/d/yyyy", "MM/dd/yyyy", "yyyyMMdd"], System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeLocal, out var d) ? d : (DateTime?)null)
            .Where(d => d is not null).ToList();
        return dates.Count == 0 ? null : new DateTimeOffset(dates.Max()!.Value).ToUniversalTime();
    }

    private static DateTimeOffset? LastBoot()
    {
        var s = Str(First("SELECT LastBootUpTime FROM Win32_OperatingSystem"), "LastBootUpTime");
        return s is null ? null : new DateTimeOffset(ManagementDateTimeConverter.ToDateTime(s)).ToUniversalTime();
    }

    /// <summary>SM_CLEANBOOT: 0 normal, 1 Safe Mode, 2 Safe Mode with networking.</summary>
    public static bool SafeModeBoot() => GetSystemMetrics(67) != 0;

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetSystemMetrics(int index);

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
