namespace Rdc.Agent.SessionHost;

/// <summary>
/// Runs in the interactive user session (started by the service via WTSQueryUserToken + CreateProcessAsUser).
/// Phase 2 adds: named-pipe client (ACL: service SID + logged-on user), 60-second lock warning, LockWorkStation(),
/// and branded notice window. No network access of its own.
/// </summary>
internal static class Program
{
    [STAThread]
    private static void Main() => ApplicationConfiguration.Initialize();
}
