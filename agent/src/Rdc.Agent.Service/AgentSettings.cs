using Microsoft.Win32;
using Rdc.Agent.Core;

namespace Rdc.Agent.Service;

/// <summary>
/// Service mode: settings in HKLM\SOFTWARE\RentFoxxy\RDC (written by the MSI, ACL'd to SYSTEM + Administrators),
/// state in %ProgramData%\RentFoxxy\RDC. Dev user-scope mode: command-line arguments and %LOCALAPPDATA%.
/// </summary>
internal sealed class AgentSettings
{
    public const string RegistryPath = @"SOFTWARE\RentFoxxy\RDC";

    public required AgentConfig Config { get; init; }
    public required bool MachineScope { get; init; }
    public required string DataDir { get; init; }
    public bool InsecureDevTls { get; init; }
    private string? _devToken;

    public string StatePath => Path.Combine(DataDir, PendingUpdate.StateFile);
    public string QueuePath => Path.Combine(DataDir, "heartbeat-queue.json.gz");
    public string JournalPath => Path.Combine(DataDir, "command-journal.json");
    public string PendingEventsPath => Path.Combine(DataDir, "pending-events.json");
    /// <summary>Touched after every accepted heartbeat: the updater's health signal.</summary>
    public string HeartbeatOkPath => Path.Combine(DataDir, PendingUpdate.HeartbeatOkFile);
    public string UpdateDir => Path.Combine(DataDir, PendingUpdate.UpdateFolder);
    /// <summary>Exists while the updater runs (written by the service, deleted by the updater).</summary>
    public string UpdatePendingPath => Path.Combine(UpdateDir, PendingUpdate.PendingFile);
    public string UpdateResultPath => Path.Combine(UpdateDir, PendingUpdate.ResultFile);
    public string FailedReleasesPath => Path.Combine(UpdateDir, "failed-releases.json");
    public string LastGoodPath => Path.Combine(UpdateDir, PendingUpdate.LastGoodFile);

    public static AgentSettings From(string[] args)
    {
        string? Arg(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
        if (args.Contains("--dev-user-scope"))
        {
            var endpoint = AgentConfig.Parse(Arg("--endpoint") ?? throw new ArgumentException("--endpoint is required"));
            var insecure = args.Contains("--insecure-dev-tls");
            if (insecure && !endpoint.AgentEndpoint.IsLoopback)
                throw new ArgumentException("--insecure-dev-tls is only allowed for a localhost endpoint.");
            return new AgentSettings
            {
                Config = endpoint, MachineScope = false, InsecureDevTls = insecure, _devToken = Arg("--enroll-token"),
                DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RentFoxxy", "RDC-dev"),
            };
        }

        using var k = Registry.LocalMachine.OpenSubKey(RegistryPath)
            ?? throw new InvalidOperationException($@"HKLM\{RegistryPath} is missing; reinstall the agent MSI.");
        return new AgentSettings
        {
            Config = AgentConfig.Parse(k.GetValue("AgentEndpoint") as string ?? throw new InvalidOperationException("AgentEndpoint is not set")),
            MachineScope = true,
            DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RentFoxxy", "RDC"),
        };
    }

    public string? EnrollToken()
    {
        if (!MachineScope) return _devToken;
        using var k = Registry.LocalMachine.OpenSubKey(RegistryPath);
        return k?.GetValue("EnrollToken") as string is { Length: > 0 } t ? t : null;
    }

    /// <summary>The token is single-use; delete it once enrollment succeeded.</summary>
    public void DeleteEnrollToken()
    {
        if (!MachineScope)
        {
            _devToken = null;
            return;
        }
        using var k = Registry.LocalMachine.OpenSubKey(RegistryPath, writable: true);
        k?.DeleteValue("EnrollToken", throwOnMissingValue: false);
    }
}
