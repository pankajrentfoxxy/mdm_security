using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Rdc.Agent.Service;

/// <summary>
/// "Is the signed-in user a local administrator?" (prompt: persistence layer "standard user accounts"). The user name is read locally
/// to ask Windows and is never sent or stored; only the yes/no leaves the device.
/// </summary>
internal static partial class LocalAdmin
{
    private const uint LgIncludeIndirect = 1;

    public static bool? IsMember(string domainUser)
    {
        // The localised name of BUILTIN\Administrators (S-1-5-32-544), e.g. "Administratoren" on German Windows.
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Translate(typeof(NTAccount)).Value;
        var adminsName = admins[(admins.IndexOf('\\') + 1)..];
        var status = NetUserGetLocalGroups(null, domainUser, 0, LgIncludeIndirect, out var buffer, -1, out var read, out _);
        try
        {
            if (status != 0) return null;
            var size = Marshal.SizeOf<LocalGroupUsersInfo0>();
            for (var i = 0; i < read; i++)
            {
                var g = Marshal.PtrToStructure<LocalGroupUsersInfo0>(buffer + i * size);
                if (string.Equals(Marshal.PtrToStringUni(g.Name), adminsName, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
        finally
        {
            if (buffer != IntPtr.Zero) _ = NetApiBufferFree(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LocalGroupUsersInfo0
    {
        public IntPtr Name;
    }

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int NetUserGetLocalGroups(string? server, string user, int level, uint flags, out IntPtr buffer, int prefMaxLen,
        out int entriesRead, out int totalEntries);

    [LibraryImport("netapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int NetApiBufferFree(IntPtr buffer);
}
