using System.Diagnostics;
using System.ServiceProcess;
using System.Text.Json;
using Microsoft.Win32;
using Rdc.Agent.Core;

// RdcUpdater.exe --apply <data>\updates\pending.json   (started by the RdcAgent service as SYSTEM; ADR-0019)
// Re-verifies the signed manifest and the package hash, runs msiexec, waits up to 10 minutes for the service to run and heartbeat, and
// reinstalls the last good package if it does not. The outcome is left in updates\result.json for the service to report.
if (args.Length != 2 || args[0] != "--apply" || !File.Exists(args[1]))
{
    Console.Error.WriteLine("usage: RdcUpdater.exe --apply <pending.json>");
    return 64;
}
var pendingPath = Path.GetFullPath(args[1]);
var updateDir = Path.GetDirectoryName(pendingPath)!;
var dataDir = Path.GetDirectoryName(updateDir)!;
var resultPath = Path.Combine(updateDir, PendingUpdate.ResultFile);
var lastGood = Path.Combine(updateDir, PendingUpdate.LastGoodFile);
try
{
    var pending = JsonSerializer.Deserialize<PendingUpdate>(File.ReadAllText(pendingPath), Wire.Json)!;
    var state = AgentState.Load(Path.Combine(dataDir, PendingUpdate.StateFile));
    var (m, reason) = UpdateVerifier.Check(pending.Manifest, state?.UpdateSigningKeys, pending.FromVersion);
    UpdateReport report;
    if (m is null)
    {
        report = new UpdateReport(Guid.TryParse(pending.Manifest["release_id"]?.ToString(), out var id) ? id : Guid.Empty, "failed", pending.FromVersion,
            $"manifest refused: {reason}");
    }
    else
    {
        report = UpdateRunner.Apply(new MsiInstaller(Path.Combine(dataDir, PendingUpdate.HeartbeatOkFile), updateDir), m, pending.Package,
            File.Exists(lastGood) ? lastGood : null, pending.FromVersion, TimeProvider.System);
        if (report.Outcome == "installed") File.Copy(pending.Package, lastGood, overwrite: true);
    }
    File.WriteAllText(resultPath, JsonSerializer.Serialize(report, Wire.Json));
    return report.Outcome == "installed" ? 0 : 1;
}
finally
{
    File.Delete(pendingPath);
}

/// <summary>msiexec with the endpoint carried over (the MSI needs AGENT_ENDPOINT on a fresh product install, which a major upgrade is).</summary>
internal sealed class MsiInstaller(string heartbeatOkPath, string logDir) : IInstaller
{
    private static readonly TimeSpan HealthWindow = TimeSpan.FromMinutes(10);

    public int Install(string packagePath)
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\RentFoxxy\RDC");
        var endpoint = k?.GetValue("AgentEndpoint") as string ?? "";
        var log = Path.Combine(logDir, Path.GetFileNameWithoutExtension(packagePath) + ".log");
        var psi = new ProcessStartInfo("msiexec.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "/i", packagePath, "/qn", "/norestart", "/l*v", log, $"AGENT_ENDPOINT={endpoint}" }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        return p.ExitCode;
    }

    public bool Healthy(DateTimeOffset since)
    {
        var deadline = DateTimeOffset.UtcNow + HealthWindow;
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                using var sc = new ServiceController(AgentConfig.ServiceName);
                if (sc.Status == ServiceControllerStatus.Running && File.Exists(heartbeatOkPath)
                    && File.GetLastWriteTimeUtc(heartbeatOkPath) > since.UtcDateTime)
                    return true;
            }
            catch (InvalidOperationException) { } // service not (yet) registered
            Thread.Sleep(TimeSpan.FromSeconds(10));
        }
        return false;
    }
}
