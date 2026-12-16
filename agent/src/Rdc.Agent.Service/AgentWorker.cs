using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Rdc.Agent.Core;

namespace Rdc.Agent.Service;

/// <summary>Enroll once, then heartbeat with jitter, send inventory daily, renew the certificate, queue heartbeats while offline.</summary>
internal sealed partial class AgentWorker(AgentSettings settings, LockHost lockHost, TimeProvider clock, ILogger<AgentWorker> log) : BackgroundService
{
    private static readonly TimeSpan NotEnrolledWait = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan InventoryEvery = TimeSpan.FromHours(24);
    private static readonly TimeSpan UpdateCheckEvery = TimeSpan.FromHours(6);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        LogStarted(log, AgentConfig.DisplayName, Collectors.AgentVersion, settings.Config.AgentEndpoint);
        var queue = new HeartbeatQueue(settings.QueuePath, clock);
        var failures = 0;
        DateTimeOffset nextInventory = DateTimeOffset.MinValue;
        DateTimeOffset nextUpdateCheck = DateTimeOffset.MinValue;
        DateTimeOffset nextSoftware = DateTimeOffset.MinValue;
        var tamperCollected = false;
        if (settings.MachineScope) Tamper.RegisterWatchdog();
        HttpClient? mtls = null;
        string? mtlsThumb = null;

        while (!ct.IsCancellationRequested)
        {
            var state = AgentState.Load(settings.StatePath);
            if (state is null)
            {
                state = await TryEnrollAsync(ct);
                if (state is null)
                {
                    await Task.Delay(NotEnrolledWait, clock, ct);
                    continue;
                }
                nextInventory = DateTimeOffset.MinValue;
            }

            var cert = DeviceKey.Find(state.CertThumbprint, settings.MachineScope);
            if (cert is null)
            {
                LogCertMissing(log);
                await Task.Delay(NotEnrolledWait, clock, ct);
                continue;
            }
            if (mtlsThumb != state.CertThumbprint)
            {
                mtls?.Dispose();
                mtls = Http(cert);
                mtlsThumb = state.CertThumbprint;
            }
            var api = new RdcClient(mtls!);
            var delay = TimeSpan.Zero;
            try
            {
                if (state.NeedsRenewal(clock.GetUtcNow())) LogRenewed(log, await RenewAsync(settings, api, state, ct));

                var hb = Collectors.Heartbeat(ServiceHealth.Healthy, state.PolicyVersion, clock);
                HeartbeatResponse resp;
                try
                {
                    resp = await api.HeartbeatAsync(hb, ct);
                }
                catch (Exception e) when (IsOffline(e))
                {
                    var last = queue.Peek().LastOrDefault();
                    if (last is null || hb.AgentClock - last.AgentClock >= Schedule.MinInterval) queue.Enqueue(hb);
                    throw;
                }
                failures = 0;
                state = ApplyHeartbeatResponse(settings, resp);
                lockHost.OnContact(resp.LockControl, state.UpdateSigningKeys);
                File.WriteAllText(settings.HeartbeatOkPath, clock.GetUtcNow().ToString("O"));
                if (!tamperCollected)
                {
                    await Tamper.CollectAndFlushAsync(settings, state, api, ct);
                    tamperCollected = true;
                }
                else await new PendingEvents(settings.PendingEventsPath).FlushAsync(api, ct);

                var backlog = queue.Peek();
                if (backlog.Count > 0)
                {
                    await api.BacklogAsync(backlog.Take(300).ToList(), ct);
                    queue.Remove(backlog.Take(300).ToList());
                    LogFlushed(log, Math.Min(backlog.Count, 300));
                }
                if (clock.GetUtcNow() >= nextInventory)
                {
                    await api.InventoryAsync(Collectors.Inventory(state.DeviceId), ct);
                    if (settings.MachineScope) await BitLockerEscrow.SendAsync(api, ct);
                    if (state.UnlockKeyProtected is null) LogRenewed(log, await RenewAsync(settings, api, state, ct)); // pre-M3 enrollment: fetch K_dev
                    nextInventory = clock.GetUtcNow() + InventoryEvery;
                }
                if (resp.SoftwareInventory && clock.GetUtcNow() >= nextSoftware)
                {
                    nextSoftware = clock.GetUtcNow() + InventoryEvery;
                    await api.SoftwareAsync(Collectors.Software(), ct);
                }
                if (settings.MachineScope && clock.GetUtcNow() >= nextUpdateCheck)
                {
                    nextUpdateCheck = clock.GetUtcNow() + UpdateCheckEvery;
                    await UpdateCheck.RunAsync(settings, state, api, log, ct);
                }
                delay = Schedule.NextHeartbeat(state.IntervalSeconds, state.JitterPercent, Sample());
            }
            catch (RdcApiException e) when (e.Status == 401)
            {
                // Certificate revoked or unknown: a human re-enrolls. The agent keeps its state and never takes any action itself.
                LogRejected(log, e.Code);
                delay = NotEnrolledWait;
            }
            catch (Exception e) when (IsOffline(e) || e is RdcApiException)
            {
                failures++;
                delay = Schedule.Backoff(failures, Sample());
                LogOffline(log, failures, delay, e.Message);
            }
            await Task.Delay(delay, clock, ct);
        }
        mtls?.Dispose();
    }

    /// <summary>Interval, jitter and policy epoch from the backend. Re-reads state: the command worker may have saved it meanwhile.</summary>
    internal static AgentState ApplyHeartbeatResponse(AgentSettings settings, HeartbeatResponse resp)
    {
        var state = AgentState.Load(settings.StatePath)!;
        var policy = resp.PolicyVersion is { } p && p > (state.PolicyVersion ?? 0) ? p : state.PolicyVersion;
        if (resp.NextIntervalSeconds == state.IntervalSeconds && resp.JitterPercent == state.JitterPercent && policy == state.PolicyVersion
            && resp.WatchdogRestore == state.WatchdogRestore) return state;
        var updated = state with
        {
            IntervalSeconds = resp.NextIntervalSeconds, JitterPercent = resp.JitterPercent, PolicyVersion = policy, WatchdogRestore = resp.WatchdogRestore,
        };
        updated.Save(settings.StatePath);
        return updated;
    }

    internal static double Sample() => System.Security.Cryptography.RandomNumberGenerator.GetInt32(1_000_000) / 1_000_000.0;

    internal static bool IsOffline(Exception e) =>
        e is HttpRequestException or TaskCanceledException { InnerException: TimeoutException } or RdcApiException { Status: >= 500 };

    private async Task<AgentState?> TryEnrollAsync(CancellationToken ct)
    {
        var token = settings.EnrollToken();
        if (token is null)
        {
            LogNotEnrolled(log);
            return null;
        }
        var (serial, manufacturer, model) = Collectors.Identity();
        var keyName = $"RDC-Device-{Guid.NewGuid():N}";
        var (key, protection) = DeviceKey.Create(keyName, settings.MachineScope);
        using (key)
        {
            try
            {
                using var http = Http(null);
                var resp = await new RdcClient(http).EnrollAsync(
                    new EnrollRequest(token, DeviceKey.Csr(key), serial, manufacturer, model, protection, Collectors.AgentVersion), ct);
                using var cert = DeviceKey.Install(resp.CertificatePem, key, settings.MachineScope);
                var state = new AgentState(resp.DeviceId, resp.EnrollmentId, keyName, protection,
                    cert.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256), resp.CertNotAfter,
                    resp.CaCertificatePem, resp.CommandSigningKeys, resp.Heartbeat.IntervalSeconds, resp.Heartbeat.JitterPercent,
                    UpdateSigningKeys: resp.UpdateSigningKeys,
                    UnlockKeyProtected: resp.UnlockKey is { } uk ? LockHost.ProtectKey(Convert.FromBase64String(uk), settings.MachineScope) : null);
                state.Save(settings.StatePath);
                settings.DeleteEnrollToken();
                LogEnrolled(log, resp.DeviceId, protection);
                return state;
            }
            catch (RdcApiException e) when (e.Status is >= 400 and < 500)
            {
                key.Key.Delete();
                LogEnrollRejected(log, e.Code, e.Message);
                if (e.Code is "enrollment_token_used" or "enrollment_token_expired" or "enrollment_token_invalid") settings.DeleteEnrollToken();
                return null;
            }
            catch (Exception e) when (IsOffline(e))
            {
                key.Key.Delete();
                LogOffline(log, 1, NotEnrolledWait, e.Message);
                return null;
            }
        }
    }

    internal static async Task<DateTimeOffset> RenewAsync(AgentSettings settings, RdcClient api, AgentState state, CancellationToken ct)
    {
        var keyName = $"RDC-Device-{Guid.NewGuid():N}";
        var (key, protection) = DeviceKey.Create(keyName, settings.MachineScope);
        using (key)
        {
            var resp = await api.RenewAsync(new RenewRequest(DeviceKey.Csr(key), protection), ct);
            using var cert = DeviceKey.Install(resp.CertificatePem, key, settings.MachineScope);
            var old = state;
            (state with
            {
                EnrollmentId = resp.EnrollmentId, KeyName = keyName, KeyProtection = protection, CertNotAfter = resp.CertNotAfter,
                CertThumbprint = cert.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256),
                UpdateSigningKeys = resp.UpdateSigningKeys ?? old.UpdateSigningKeys,
                UnlockKeyProtected = resp.UnlockKey is { } uk ? LockHost.ProtectKey(Convert.FromBase64String(uk), settings.MachineScope) : old.UnlockKeyProtected,
            }).Save(settings.StatePath);
            DeviceKey.Remove(old.CertThumbprint, settings.MachineScope);
            try { DeviceKey.Open(old.KeyName, old.KeyProtection, settings.MachineScope).Key.Delete(); }
            catch (System.Security.Cryptography.CryptographicException) { }
            return resp.CertNotAfter;
        }
    }

    private HttpClient Http(X509Certificate2? clientCert) => Http(settings, clientCert, TimeSpan.FromSeconds(30));

    internal static HttpClient Http(AgentSettings settings, X509Certificate2? clientCert, TimeSpan timeout)
    {
        var ssl = new SslClientAuthenticationOptions(); // protocol: OS default (TLS 1.3 where Windows supports it, else 1.2)
        if (clientCert is not null) ssl.ClientCertificates = [clientCert];
        if (settings.InsecureDevTls) // localhost dev only (checked at startup): tolerate the untrusted ASP.NET dev certificate, nothing else
            ssl.RemoteCertificateValidationCallback = static (_, cert, _, errors) =>
                errors == SslPolicyErrors.None || (errors == SslPolicyErrors.RemoteCertificateChainErrors && cert?.Subject == "CN=localhost");
        return new HttpClient(new SocketsHttpHandler { SslOptions = ssl, PooledConnectionLifetime = TimeSpan.FromMinutes(15) })
        {
            BaseAddress = settings.Config.AgentEndpoint,
            Timeout = timeout,
        };
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Name} {Version} started; endpoint {Endpoint}")]
    private static partial void LogStarted(ILogger l, string name, string version, Uri endpoint);
    [LoggerMessage(Level = LogLevel.Warning, Message = "Not enrolled and no enrollment token is configured; waiting")]
    private static partial void LogNotEnrolled(ILogger l);
    [LoggerMessage(Level = LogLevel.Information, Message = "Enrolled as device {DeviceId} with {Protection} key")]
    private static partial void LogEnrolled(ILogger l, Guid deviceId, KeyProtection protection);
    [LoggerMessage(Level = LogLevel.Error, Message = "Enrollment rejected: {Code} ({Detail})")]
    private static partial void LogEnrollRejected(ILogger l, string code, string detail);
    [LoggerMessage(Level = LogLevel.Error, Message = "Device certificate not found in the certificate store; re-enrollment required")]
    private static partial void LogCertMissing(ILogger l);
    [LoggerMessage(Level = LogLevel.Error, Message = "RDC rejected this device's certificate ({Code}); re-enrollment required")]
    private static partial void LogRejected(ILogger l, string code);
    [LoggerMessage(Level = LogLevel.Warning, Message = "RDC unreachable (attempt {Failures}); retrying in {Delay}: {Reason}")]
    private static partial void LogOffline(ILogger l, int failures, TimeSpan delay, string reason);
    [LoggerMessage(Level = LogLevel.Information, Message = "Flushed {Count} queued heartbeats")]
    private static partial void LogFlushed(ILogger l, int count);
    [LoggerMessage(Level = LogLevel.Information, Message = "Certificate renewed; valid until {NotAfter}")]
    private static partial void LogRenewed(ILogger l, DateTimeOffset notAfter);
}
