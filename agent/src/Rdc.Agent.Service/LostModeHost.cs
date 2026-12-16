using Rdc.Agent.Core;
using Windows.Devices.Geolocation;

namespace Rdc.Agent.Service;

/// <summary>
/// Lost mode on this laptop (ADR-0025): keeps the banner on screen and reports the position about every 15 minutes while it lasts. Reads the
/// position only here and only in Lost mode. Uses the Windows location service as the user or administrator left it; never switches it on.
/// </summary>
internal sealed partial class LostModeHost(AgentSettings settings, SessionBridge session, TimeProvider clock, ILogger<LostModeHost> log) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan BannerCheck = TimeSpan.FromMinutes(1);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _next = DateTimeOffset.MinValue;

    private string StatePath => Path.Combine(settings.DataDir, "lost-mode.json");

    public async Task<ExecutionResult> OnAsync(CommandEnvelope c, CancellationToken ct)
    {
        if (LostModeState.From(c.Payload) is not { } state) return ExecutionResult.Fail("invalid_payload");
        await _gate.WaitAsync(ct);
        try
        {
            state.Save(StatePath);
            _next = clock.GetUtcNow(); // first report within a minute
        }
        finally { _gate.Release(); }
        await session.LostBannerAsync(state.Banner, ct);
        return ExecutionResult.Ok;
    }

    public async Task<ExecutionResult> OffAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { await EndAsync(ct); }
        finally { _gate.Release(); }
        return ExecutionResult.Ok;
    }

    public async Task<ExecutionResult> LocateAsync(RdcClient api, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (LostModeState.Load(StatePath) is not { } state) return ExecutionResult.Fail("lost_mode_not_active");
            var (status, ended) = await ReportAsync(state, api, ct);
            return ended ? ExecutionResult.Fail("lost_mode_not_active") : status == "ok" ? ExecutionResult.Ok : ExecutionResult.Fail("location_unavailable", status);
        }
        finally { _gate.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await _gate.WaitAsync(ct);
            try
            {
                if (LostModeState.Load(StatePath) is { } state)
                {
                    if (clock.GetUtcNow() < _next) await session.LostBannerAsync(state.Banner, ct); // also for someone who signed in meanwhile
                    else
                    {
                        _next = clock.GetUtcNow() + Every;
                        await ReportAsync(state, null, ct);
                    }
                }
            }
            catch (Exception e) when (AgentWorker.IsOffline(e) || e is RdcApiException or System.Text.Json.JsonException or IOException) { LogFailed(log, e.Message); }
            finally { _gate.Release(); }
            await Task.Delay(BannerCheck, clock, ct);
        }
    }

    /// <summary>Caller holds the gate. <paramref name="api"/> null = open a connection with the current device certificate.</summary>
    private async Task<(string Status, bool Ended)> ReportAsync(LostModeState state, RdcClient? api, CancellationToken ct)
    {
        HttpClient? http = null;
        try
        {
            if (api is null)
            {
                using var cert = AgentState.Load(settings.StatePath) is { } s ? DeviceKey.Find(s.CertThumbprint, settings.MachineScope) : null;
                if (cert is null) return ("no_fix", false); // not enrolled any more: nobody to report to, so nothing is read
                http = AgentWorker.Http(settings, cert, TimeSpan.FromSeconds(30));
                return await RunAsync(new RdcClient(http));
            }
            return await RunAsync(api);
        }
        finally { http?.Dispose(); }

        async Task<(string, bool)> RunAsync(RdcClient client)
        {
            var r = await LostModeReporter.RunAsync(state, t => session.LostBannerAsync(state.Banner, t), ReadAsync, client.LocationAsync, clock, ct);
            if (r.Ended) await EndAsync(ct);
            LogReported(log, r.Status); // the status only: positions never go to the log
            return r;
        }
    }

    private async Task EndAsync(CancellationToken ct)
    {
        File.Delete(StatePath);
        await session.LostBannerAsync(null, ct);
    }

    private static async Task<PositionReading> ReadAsync(CancellationToken ct)
    {
        try
        {
            var g = new Geolocator { DesiredAccuracy = PositionAccuracy.High };
            if (g.LocationStatus is PositionStatus.Disabled or PositionStatus.NotAvailable) return new PositionReading("windows_location_off");
            var p = (await g.GetGeopositionAsync(TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(45)).AsTask(ct)).Coordinate;
            return new PositionReading("ok", new Position(p.Point.Position.Latitude, p.Point.Position.Longitude, p.Accuracy));
        }
        catch (UnauthorizedAccessException) { return new PositionReading("windows_location_off"); }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { return new PositionReading("no_fix"); } // WinRT raises many HRESULTs
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Lost mode: location attempt reported ({Status})")]
    private static partial void LogReported(ILogger l, string status);
    [LoggerMessage(Level = LogLevel.Warning, Message = "Lost mode: location report failed: {Reason}")]
    private static partial void LogFailed(ILogger l, string reason);
}
