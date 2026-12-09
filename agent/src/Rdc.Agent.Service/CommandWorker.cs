using System.Security.Cryptography;
using Rdc.Agent.Core;

namespace Rdc.Agent.Service;

/// <summary>
/// Long-polls the backend for signed commands (ADR-0002) and runs them through <see cref="CommandProcessor"/>:
/// validate → journal → signed receipt → execute once → signed result. Only the MVP catalogue is executable.
/// </summary>
internal sealed partial class CommandWorker(AgentSettings settings, SessionBridge session, TimeProvider clock, ILogger<CommandWorker> log)
    : BackgroundService
{
    private const int PollWaitSeconds = 25; // below the 40 s HttpClient timeout

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var journal = new CommandJournal(settings.JournalPath, clock);
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            var state = AgentState.Load(settings.StatePath);
            using var cert = state is null ? null : DeviceKey.Find(state.CertThumbprint, settings.MachineScope);
            if (state is null || cert is null)
            {
                await Task.Delay(TimeSpan.FromMinutes(1), clock, ct);
                continue;
            }
            using var http = AgentWorker.Http(settings, cert, TimeSpan.FromSeconds(40));
            using var key = DeviceKey.Open(state.KeyName, state.KeyProtection, settings.MachineScope);
            var api = new RdcClient(http);
            var processor = new CommandProcessor(api, new CommandValidator(state.CommandSigningKeys, state.DeviceId, state.CertThumbprint, journal, clock),
                journal, state.DeviceId, data => key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence),
                (c, token) => ExecuteAsync(api, state, c, token), clock);
            try
            {
                // Keep polling with this certificate until it changes (renewal) or something fails.
                while (!ct.IsCancellationRequested && AgentState.Load(settings.StatePath)?.CertThumbprint == state.CertThumbprint)
                {
                    var envelopes = await api.PollCommandsAsync(PollWaitSeconds, ct);
                    foreach (var v in await processor.ProcessAsync(envelopes, AgentState.Load(settings.StatePath)?.PolicyVersion, ct))
                        if (v.Accepted) LogExecuted(log, v.Command!.Type, v.Command.CommandId);
                        else LogRefused(log, v.Rejection, v.Reason, v.CommandId);
                    failures = 0;
                }
            }
            catch (Exception e) when (AgentWorker.IsOffline(e) || e is RdcApiException)
            {
                failures++;
                var delay = Schedule.Backoff(failures, AgentWorker.Sample());
                LogPollFailed(log, failures, delay, e.Message);
                await Task.Delay(delay, clock, ct);
            }
        }
    }

    private async Task<ExecutionResult> ExecuteAsync(RdcClient api, AgentState state, CommandEnvelope c, CancellationToken ct)
    {
        switch (c.Type)
        {
            case "session_lock":
                return await session.LockAsync(c.CommandId, ct);
            case "refresh_inventory":
                await api.InventoryAsync(Collectors.Inventory(), ct);
                return ExecutionResult.Ok;
            case "refresh_policy" or "collect_health":
                var resp = await api.HeartbeatAsync(Collectors.Heartbeat(ServiceHealth.Healthy, state.PolicyVersion, clock), ct);
                AgentWorker.ApplyHeartbeatResponse(settings, resp);
                return ExecutionResult.Ok;
            case "rotate_certificate":
                // ponytail: may race the heartbeat worker's own renewal; the backend supersedes the older certificate either way.
                LogRotated(log, await AgentWorker.RenewAsync(settings, api, state, ct));
                return ExecutionResult.Ok;
            default:
                return ExecutionResult.Fail("policy_denied_on_device", c.Type); // unreachable: the validator refuses unknown types
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Command {Type} {CommandId} processed")]
    private static partial void LogExecuted(ILogger l, string type, Guid commandId);
    [LoggerMessage(Level = LogLevel.Warning, Message = "Command refused: {Rejection} ({Reason}) {CommandId}")]
    private static partial void LogRefused(ILogger l, Rejection rejection, string? reason, Guid? commandId);
    [LoggerMessage(Level = LogLevel.Warning, Message = "Command poll failed (attempt {Failures}); retrying in {Delay}: {Reason}")]
    private static partial void LogPollFailed(ILogger l, int failures, TimeSpan delay, string reason);
    [LoggerMessage(Level = LogLevel.Information, Message = "Certificate rotated on request; valid until {NotAfter}")]
    private static partial void LogRotated(ILogger l, DateTimeOffset notAfter);
}
