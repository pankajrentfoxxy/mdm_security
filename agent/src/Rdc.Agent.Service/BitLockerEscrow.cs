using System.Management;
using Rdc.Agent.Core;

namespace Rdc.Agent.Service;

/// <summary>
/// Escrows each protected volume's numerical recovery password to the tenant vault (ADR-0022; vendor-owned devices only). Read-only:
/// uses Win32_EncryptableVolume.GetKeyProtectors / GetKeyProtectorNumericalPassword and never adds, removes or suspends a protector,
/// and never turns BitLocker off. Needs SYSTEM; the backend ignores a protector it already holds.
/// </summary>
internal static class BitLockerEscrow
{
    public static async Task SendAsync(RdcClient api, CancellationToken ct)
    {
        foreach (var (volume, protector, password) in Read())
        {
            try { await api.EscrowBitLockerAsync(new BitLockerEscrowRequest(volume, protector, password), ct); }
            catch (RdcApiException e) when (e.Status is >= 400 and < 500) { } // malformed or refused: the next daily run tries again
        }
    }

    private static List<(string Volume, string Protector, string Password)> Read()
    {
        var found = new List<(string, string, string)>();
        try
        {
            using var s = new ManagementObjectSearcher(@"root\cimv2\Security\MicrosoftVolumeEncryption",
                "SELECT * FROM Win32_EncryptableVolume WHERE ProtectionStatus = 1");
            foreach (ManagementObject v in s.Get())
            {
                using (v)
                {
                    if ((v["DriveLetter"] as string)?.ToUpperInvariant() is not { Length: 2 } letter) continue;
                    foreach (var id in Protectors(v))
                    {
                        var p = v.GetMethodParameters("GetKeyProtectorNumericalPassword");
                        p["VolumeKeyProtectorID"] = id;
                        using var r = v.InvokeMethod("GetKeyProtectorNumericalPassword", p, null);
                        if (r?["ReturnValue"] is uint rv && rv == 0 && r["NumericalPassword"] is string pw) found.Add((letter, id, pw));
                    }
                }
            }
        }
        catch (ManagementException) { } // not elevated or BitLocker WMI absent (Home edition): nothing to escrow
        catch (UnauthorizedAccessException) { }
        return found;
    }

    private static string[] Protectors(ManagementObject v)
    {
        var p = v.GetMethodParameters("GetKeyProtectors");
        p["KeyProtectorType"] = 3u;
        using var r = v.InvokeMethod("GetKeyProtectors", p, null);
        return r?["ReturnValue"] is uint rv && rv == 0 && r["VolumeKeyProtectorID"] is string[] ids ? ids : [];
    }
}
