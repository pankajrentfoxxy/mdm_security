using System.Management;
using System.Security.Principal;
using Rdc.Agent.Core;

namespace Rdc.Agent.Service;

/// <summary>
/// The documented Windows way to erase a laptop: MDM_RemoteWipe.doWipeProtectedMethod through the WMI bridge (ADR-0026). Windows resets
/// itself and cleans the internal drive; it only answers "accepted", so the result never means "erased". IRREVERSIBLE.
/// </summary>
internal static class WindowsReset
{
    public static bool IsLocalSystem()
    {
        using var id = WindowsIdentity.GetCurrent();
        return id.IsSystem;
    }

    public static ExecutionResult EraseThisLaptop()
    {
        if (!IsLocalSystem()) return ExecutionResult.Fail("wipe_not_supported", "not_local_system");
        try
        {
            using var search = new ManagementObjectSearcher(@"root\cimv2\mdm\dmmap",
                "SELECT * FROM MDM_RemoteWipe WHERE ParentID='./Vendor/MSFT' AND InstanceID='RemoteWipe'");
            using var found = search.Get();
            using var wipe = found.Cast<ManagementObject>().FirstOrDefault();
            if (wipe is null) return ExecutionResult.Fail("wipe_not_supported", "no_remote_wipe_instance");
            using var args = wipe.GetMethodParameters("doWipeProtectedMethod");
            args["param"] = "";
            using var answer = wipe.InvokeMethod("doWipeProtectedMethod", args, null);
            var code = Convert.ToInt64(answer?["ReturnValue"] ?? 0, System.Globalization.CultureInfo.InvariantCulture);
            return code == 0 ? ExecutionResult.Ok : ExecutionResult.Fail("wipe_not_supported", $"windows_returned_0x{code:X}");
        }
        catch (ManagementException e) { return ExecutionResult.Fail("wipe_not_supported", $"wmi_{e.ErrorCode}"); } // e.g. Windows Home
    }
}
