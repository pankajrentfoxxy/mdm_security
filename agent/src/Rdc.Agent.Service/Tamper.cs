using System.Diagnostics;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Text.Json;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;
using Rdc.Agent.Core;

namespace Rdc.Agent.Service;

/// <summary>
/// Tamper signals (ADR-0020). Supported mechanisms only: a SCM stop is recorded and reported, a SYSTEM scheduled task restarts a stopped
/// service, Safe Mode boots are reported, and the MSI reports an uninstall. Nothing here blocks an administrator; it makes their action visible.
/// </summary>
internal static class Tamper
{
    public const string WatchdogTask = @"RentFoxxy\RDC Watchdog";

    private sealed record Marker(string Type, string Reason, DateTimeOffset At);

    private static string MarkerPath(AgentSettings s, string name) => Path.Combine(s.DataDir, $"tamper-{name}.json");

    /// <summary>Written while the process is going down; sent by the next process that has network and keys.</summary>
    public static void WriteMarker(AgentSettings s, string type, string reason)
    {
        Directory.CreateDirectory(s.DataDir);
        File.WriteAllText(MarkerPath(s, type), JsonSerializer.Serialize(new Marker(type, reason, DateTimeOffset.UtcNow)));
    }

    /// <summary>At service start: markers and the Safe Mode check become signed events in the pending queue; then the queue is flushed.</summary>
    public static async Task CollectAndFlushAsync(AgentSettings s, AgentState state, RdcClient api, CancellationToken ct, bool safeModeCheck = true)
    {
        var pending = new PendingEvents(s.PendingEventsPath);
        using var key = DeviceKey.Open(state.KeyName, state.KeyProtection, s.MachineScope);
        byte[] Sign(byte[] d) => key.SignData(d, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        foreach (var f in Directory.Exists(s.DataDir) ? Directory.GetFiles(s.DataDir, "tamper-*.json") : [])
        {
            try
            {
                var m = JsonSerializer.Deserialize<Marker>(File.ReadAllText(f));
                if (m is not null) pending.Add(TamperEvents.Create(state.DeviceId, m.Type, m.Reason, m.At, Sign));
            }
            catch (JsonException) { }
            File.Delete(f);
        }
        if (safeModeCheck && Collectors.SafeModeBoot())
        {
            // Once per boot: Safe Mode with networking may restart the service several times.
            var boot = DateTimeOffset.UtcNow.AddMilliseconds(-Environment.TickCount64).ToString("O");
            var seen = Path.Combine(s.DataDir, "safe-mode-boot.txt");
            if (!File.Exists(seen) || File.ReadAllText(seen) != boot)
            {
                pending.Add(TamperEvents.Create(state.DeviceId, "safe_mode_boot", "safe_mode", DateTimeOffset.UtcNow, Sign));
                File.WriteAllText(seen, boot);
            }
        }
        await pending.FlushAsync(api, ct);
    }

    /// <summary>Idempotent: the service (re)creates its watchdog task at every start, so deleting the task alone does not stick.</summary>
    public static void RegisterWatchdog()
    {
        var exe = Environment.ProcessPath!;
        Run("schtasks.exe", $"/Create /TN \"{WatchdogTask}\" /SC MINUTE /MO 5 /RU SYSTEM /RL HIGHEST /F /TR \"\\\"{exe}\\\" --watchdog\"");
    }

    /// <summary>
    /// RdcAgent.exe --watchdog (SYSTEM task, every 5 min). Restore mode (warehouse, RDC-only customers): starts the service if it is
    /// stopped (re-enabling it if it was disabled) and leaves a marker, so the service reports watchdog_restart. Alert-only mode (the
    /// customer's IT also manages the device): never touches the service, sends the signed service_stopped event itself, once per stop.
    /// A deleted service is not recreated; the uninstall report covers removal.
    /// </summary>
    public static async Task<int> RunWatchdogAsync(AgentSettings s)
    {
        using var sc = new ServiceController(AgentConfig.ServiceName);
        ServiceControllerStatus status;
        try { status = sc.Status; }
        catch (InvalidOperationException) { return 2; } // service not installed
        var reported = Path.Combine(s.DataDir, "watchdog-reported.txt");
        if (status is not (ServiceControllerStatus.Stopped or ServiceControllerStatus.Paused))
        {
            File.Delete(reported);
            return 0;
        }
        var state = AgentState.Load(s.StatePath);
        if (state is { WatchdogRestore: false })
        {
            if (File.Exists(reported)) return 0;
            if (!Directory.GetFiles(s.DataDir, "tamper-service_stopped.json").Any()) WriteMarker(s, "service_stopped", "watchdog_found_stopped");
            using var cert = DeviceKey.Find(state.CertThumbprint, s.MachineScope);
            if (cert is null) return 3;
            try
            {
                using var http = AgentWorker.Http(s, cert, TimeSpan.FromSeconds(20));
                await CollectAndFlushAsync(s, state, new RdcClient(http), CancellationToken.None, safeModeCheck: false);
                File.WriteAllText(reported, DateTimeOffset.UtcNow.ToString("O"));
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or RdcApiException) { } // queued; retried in 5 min
            return 4;
        }
        var reason = "watchdog_started_service";
        if (sc.StartType == ServiceStartMode.Disabled)
        {
            Run("sc.exe", $"config {AgentConfig.ServiceName} start= auto");
            reason = "watchdog_reenabled_service";
        }
        WriteMarker(s, "watchdog_restart", reason);
        if (status == ServiceControllerStatus.Paused) sc.Continue(); else sc.Start();
        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(60));
        return 1;
    }

    /// <summary>RdcAgent.exe --report-uninstall (MSI custom action on removal, never on upgrade): best effort, never blocks the uninstall.</summary>
    public static async Task<int> ReportUninstallAsync(AgentSettings s)
    {
        Run("schtasks.exe", $"/Delete /TN \"{WatchdogTask}\" /F");
        var state = AgentState.Load(s.StatePath);
        using var cert = state is null ? null : DeviceKey.Find(state.CertThumbprint, s.MachineScope);
        if (state is null || cert is null) return 0;
        try
        {
            using var http = AgentWorker.Http(s, cert, TimeSpan.FromSeconds(10));
            using var key = DeviceKey.Open(state.KeyName, state.KeyProtection, s.MachineScope);
            var pending = new PendingEvents(s.PendingEventsPath);
            pending.Add(TamperEvents.Create(state.DeviceId, "agent_uninstalled", "msi_uninstall", DateTimeOffset.UtcNow,
                d => key.SignData(d, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)));
            await pending.FlushAsync(new RdcClient(http), CancellationToken.None);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or RdcApiException or CryptographicException) { }
        return 0;
    }

    private static void Run(string exe, string args)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, args) { CreateNoWindow = true, UseShellExecute = false });
        p?.WaitForExit(30_000);
    }
}

/// <summary>Distinguishes a stop (someone stopped the service) from a Windows shutdown, which is not tamper.</summary>
internal sealed class RdcServiceLifetime : WindowsServiceLifetime
{
    private readonly AgentSettings settings;
    private bool _shuttingDown;

    public RdcServiceLifetime(IHostEnvironment env, IHostApplicationLifetime life, ILoggerFactory logs, IOptions<HostOptions> host,
        IOptions<WindowsServiceLifetimeOptions> options, AgentSettings settings) : base(env, life, logs, host, options)
    {
        this.settings = settings;
        CanShutdown = true;
    }

    protected override void OnShutdown()
    {
        _shuttingDown = true;
        base.OnShutdown();
    }

    protected override void OnStop()
    {
        if (!_shuttingDown && !File.Exists(settings.UpdatePendingPath)) // an update stops the service on purpose
            Tamper.WriteMarker(settings, "service_stopped", "scm_stop");
        base.OnStop();
    }
}
