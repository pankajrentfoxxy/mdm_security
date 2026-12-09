using System.Diagnostics;
using System.Text.Json;
using Rdc.Agent.Core;

namespace Rdc.Agent.Service;

/// <summary>
/// Service half of the signed updater (ADR-0019): report the last outcome, fetch an offer, verify signature and hash, then hand off to
/// RdcUpdater.exe, which survives the service stop that msiexec causes, health-checks the new agent and rolls back on its own.
/// </summary>
internal static partial class UpdateCheck
{
    public static async Task RunAsync(AgentSettings s, AgentState state, RdcClient api, ILogger log, CancellationToken ct)
    {
        Directory.CreateDirectory(s.UpdateDir);
        await ReportLastAsync(s, api, ct);
        if (File.Exists(s.UpdatePendingPath)) return; // an update is in progress

        var offer = await api.UpdateOfferAsync(Collectors.AgentVersion, ct);
        if (offer is null) return;
        var (m, reason) = UpdateVerifier.Check(offer.Manifest, state.UpdateSigningKeys, Collectors.AgentVersion);
        if (m is null)
        {
            LogRefused(log, reason!);
            return;
        }
        var failed = Failed(s);
        if (m.Kind == "upgrade" && failed.Contains(m.ReleaseId)) return; // never retry a build that already failed here
        var bytes = await api.DownloadAsync(offer.PackagePath, ct);
        if (!UpdateVerifier.PackageMatches(m, bytes))
        {
            LogRefused(log, "package_hash_mismatch");
            return;
        }
        var package = Path.Combine(s.UpdateDir, $"{m.Version}.msi");
        await File.WriteAllBytesAsync(package, bytes, ct);
        await File.WriteAllTextAsync(s.UpdatePendingPath, JsonSerializer.Serialize(new PendingUpdate(offer.Manifest, package, Collectors.AgentVersion)), ct);
        var updater = Path.Combine(AppContext.BaseDirectory, "RdcUpdater.exe");
        LogStarting(log, m.Kind, Collectors.AgentVersion, m.Version);
        Process.Start(new ProcessStartInfo(updater, $"--apply \"{s.UpdatePendingPath}\"") { UseShellExecute = false, CreateNoWindow = true });
    }

    private static async Task ReportLastAsync(AgentSettings s, RdcClient api, CancellationToken ct)
    {
        if (!File.Exists(s.UpdateResultPath)) return;
        var r = JsonSerializer.Deserialize<UpdateReport>(await File.ReadAllTextAsync(s.UpdateResultPath, ct), Wire.Json);
        if (r is not null)
        {
            await api.UpdateReportAsync(r, ct);
            if (r.Outcome != "installed")
            {
                var failed = Failed(s);
                failed.Add(r.ReleaseId);
                await File.WriteAllTextAsync(s.FailedReleasesPath, JsonSerializer.Serialize(failed), ct);
            }
        }
        File.Delete(s.UpdateResultPath);
    }

    private static HashSet<Guid> Failed(AgentSettings s) =>
        File.Exists(s.FailedReleasesPath) ? JsonSerializer.Deserialize<HashSet<Guid>>(File.ReadAllText(s.FailedReleasesPath)) ?? [] : [];

    [LoggerMessage(Level = LogLevel.Warning, Message = "Update refused: {Reason}")]
    private static partial void LogRefused(ILogger l, string reason);
    [LoggerMessage(Level = LogLevel.Information, Message = "Starting {Kind} {From} -> {To}")]
    private static partial void LogStarting(ILogger l, string kind, string from, string to);
}
