using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Rdc.Platform;
using Rdc.Platform.Crypto;
using Rdc.Platform.Db;
using Rdc.Platform.Messaging;
using Rdc.Platform.Security;

namespace Rdc.Modules.Commands;

internal static class CommandsRegistration
{
    public static void Register(IServiceCollection s)
    {
        s.AddScoped<CommandMachine>();
        s.AddScoped<ICommandQueue, CommandQueue>();
        s.AddScoped<ILockControl, LockControl>();
        s.AddScoped<LockPolicy>();
        s.AddSingleton<CommandSignals>();
        s.AddSingleton<IBusSubscriber>(sp => sp.GetRequiredService<CommandSignals>());
        s.AddSingleton<ExpiryJob>();
        s.AddHostedService(sp => sp.GetRequiredService<ExpiryJob>());
        s.AddSingleton<LocationRetentionJob>();
        s.AddHostedService(sp => sp.GetRequiredService<LocationRetentionJob>());
    }
}

/// <summary>The MVP command catalogue (spec "Command catalogue"). Anything else is refused.</summary>
internal sealed record CommandSpec(string Type, Sensitivity Sensitivity, Permission RequestPermission, TimeSpan DefaultExpiry,
    TimeSpan MaxExpiry);

internal static class Catalogue
{
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    public static readonly IReadOnlyDictionary<string, CommandSpec> Types = new[]
    {
        // A4: a lock not delivered within 24 h expires.
        new CommandSpec("session_lock", Sensitivity.Sensitive, Permission.CommandRequestSensitive, Day, Day),
        // A4: notices expire after 7 days. Sensitivity follows the template: payment notices need 1 approver, administrative none.
        new CommandSpec("show_notice", Sensitivity.Standard, Permission.CommandRequestSensitive, 7 * Day, 7 * Day),
        new CommandSpec("refresh_inventory", Sensitivity.Standard, Permission.CommandRequestRoutine, Day, 7 * Day),
        new CommandSpec("refresh_policy", Sensitivity.Standard, Permission.CommandRequestRoutine, Day, 7 * Day),
        new CommandSpec("collect_health", Sensitivity.Standard, Permission.CommandRequestRoutine, Day, 7 * Day),
        new CommandSpec("rotate_certificate", Sensitivity.Standard, Permission.CommandRequestRoutine, Day, 7 * Day),
        // M3 (ADR-0022). A Vendor Lock waits up to 30 days for an offline device; one Security Approver with step-up approves it.
        new CommandSpec("vendor_lock", Sensitivity.Sensitive, Permission.VendorLockRequest, 30 * Day, 30 * Day),
        // Unlocking and disclosed check-in deadlines restrict nothing on their own: no approval, but only lock requesters may send them.
        new CommandSpec("vendor_unlock", Sensitivity.Standard, Permission.VendorLockRequest, 7 * Day, 30 * Day),
        new CommandSpec("set_checkin_deadline", Sensitivity.Standard, Permission.VendorLockRequest, 30 * Day, 30 * Day),
        // ADR-0025. Turning Lost mode on starts location reporting: a second person approves it. Turning it off never waits for anyone.
        new CommandSpec("lost_mode_on", Sensitivity.Sensitive, Permission.CommandRequestSensitive, 30 * Day, 30 * Day),
        new CommandSpec("lost_mode_off", Sensitivity.Standard, Permission.CommandRequestSensitive, 30 * Day, 30 * Day),
        new CommandSpec("locate_now", Sensitivity.Standard, Permission.CommandRequestSensitive, Day, Day),
        // ADR-0026. Irreversible: two Security Approvers other than the requester. One type per legal purpose.
        new CommandSpec(Wipes.Return, Sensitivity.Destructive, Permission.CommandRequestSensitive, 7 * Day, 7 * Day),
        new CommandSpec(Wipes.Stolen, Sensitivity.Destructive, Permission.CommandRequestSensitive, 30 * Day, 30 * Day),
        new CommandSpec(Wipes.CustomerRequested, Sensitivity.Destructive, Permission.CommandRequestSensitive, 7 * Day, 7 * Day),
    }.ToDictionary(x => x.Type);

    public static int ApprovalsRequired(Sensitivity s) => s switch { Sensitivity.Standard => 0, Sensitivity.Sensitive => 1, _ => 2 };
}

/// <summary>
/// The command state machine (ADR-0006). Every move writes an append-only transition and an audit event carrying the command's
/// correlation ID. Callers own the transaction.
/// </summary>
internal sealed class CommandMachine(RdcDbContext db, IAuditLog audit, ActorContext actor, TimeProvider clock, IKms kms,
    IDeviceIdentityService identities, IPolicyQuery policies, IOutbox outbox, TenantContext tenant)
{
    private static readonly Dictionary<CommandState, CommandState[]> Allowed = new()
    {
        [CommandState.Requested] = [CommandState.PolicyChecked, CommandState.Rejected],
        [CommandState.PolicyChecked] = [CommandState.AwaitingApproval, CommandState.Approved, CommandState.Rejected],
        [CommandState.AwaitingApproval] = [CommandState.Approved, CommandState.Rejected, CommandState.Cancelled, CommandState.Expired],
        [CommandState.Approved] = [CommandState.Queued, CommandState.Rejected, CommandState.Cancelled, CommandState.Expired],
        [CommandState.Queued] = [CommandState.Delivered, CommandState.Failed, CommandState.Cancelled, CommandState.Expired],
        // Once the agent has receipted, only its signed result (or expiry without one) ends the command.
        [CommandState.Delivered] = [CommandState.Executed, CommandState.Failed, CommandState.Expired],
    };

    public static bool IsTerminal(CommandState s) => !Allowed.ContainsKey(s);

    public async Task StartAsync(Command c, CancellationToken ct)
    {
        db.Set<Command>().Add(c);
        await RecordAsync(c, null, CommandState.Requested, null, ct);
    }

    public async Task MoveAsync(Command c, CommandState to, string? reason, CancellationToken ct)
    {
        if (!Allowed.TryGetValue(c.State, out var next) || !next.Contains(to))
            throw new InvalidOperationException($"Illegal command transition {c.State} -> {to}");
        var from = c.State;
        c.State = to;
        await RecordAsync(c, from, to, reason, ct);
    }

    private async Task RecordAsync(Command c, CommandState? from, CommandState to, string? reason, CancellationToken ct)
    {
        db.Set<CommandTransition>().Add(new CommandTransition
        {
            CommandId = c.Id, FromState = from, ToState = to, ActorType = actor.Type, ActorId = actor.Id, Reason = reason, At = clock.GetUtcNow(),
        });
        await db.SaveChangesAsync(ct);
        var requestCorrelation = actor.CorrelationId;
        actor.CorrelationId = c.CorrelationId; // one correlation ID from request to signed result
        try
        {
            await audit.AppendAsync(new AuditEntry("command." + Snake.ToSnake(to.ToString()), "command", c.Id.ToString(),
                from is null ? null : new JsonObject { ["state"] = Snake.ToSnake(from.Value.ToString()) },
                new JsonObject { ["state"] = Snake.ToSnake(to.ToString()), ["device_id"] = c.DeviceId.ToString(), ["type"] = c.Type }, reason), ct);
        }
        finally { actor.CorrelationId = requestCorrelation; }
    }

    public async Task RejectAsync(Command c, string code, string detail, CancellationToken ct)
    {
        c.ResultCode = code;
        c.ResultDetail = detail;
        await MoveAsync(c, CommandState.Rejected, $"{code}: {detail}", ct);
    }

    /// <summary>APPROVED → sign (KMS, ES256 over JCS) → QUEUED + outbox dispatch, in the caller's transaction.</summary>
    public async Task SignAndQueueAsync(Command c, CancellationToken ct)
    {
        var enrollment = (await identities.GetCurrentAsync([c.DeviceId], ct)).GetValueOrDefault(c.DeviceId);
        if (enrollment is not { Status: "active" })
        {
            await RejectAsync(c, "device_not_enrolled", "The device has no active enrollment to sign for.", ct);
            return;
        }
        var epoch = await policies.CurrentEpochAsync(ct);
        var now = clock.GetUtcNow();
        // ADR-0016: the tenant's own key. An agent pins only its tenant's keys, so another tenant's key can never sign for it.
        var key = KeyRef.Tenant(KeyPurpose.CommandSigning, tenant.Required);
        var keyId = kms.KeyId(key);
        var envelope = new JsonObject
        {
            ["tenant_id"] = tenant.Required.ToString(),
            ["command_id"] = c.Id.ToString(),
            ["correlation_id"] = c.CorrelationId.ToString(),
            ["device_id"] = c.DeviceId.ToString(),
            ["cert_thumbprint"] = enrollment.CertThumbprint,
            ["type"] = c.Type,
            ["payload"] = JsonNode.Parse(c.Payload),
            ["policy_version"] = epoch,
            ["issued_at"] = Wire(now),
            ["expires_at"] = Wire(c.ExpiresAt),
            ["nonce"] = c.Nonce,
            ["key_id"] = keyId,
        };
        var signature = await kms.SignAsync(key, Encoding.UTF8.GetBytes(Jcs.Canonicalize(envelope.ToJsonString())), ct);
        envelope["signature"] = Convert.ToBase64String(signature);
        c.KeyId = keyId;
        c.Signature = envelope["signature"]!.GetValue<string>();
        c.PolicyVersion = epoch;
        c.Envelope = envelope.ToJsonString();
        c.QueuedAt = now;
        await MoveAsync(c, CommandState.Queued, null, ct);
        outbox.Enqueue("command.dispatch", new JsonObject { ["command_id"] = c.Id.ToString(), ["device_id"] = c.DeviceId.ToString() }.ToJsonString(),
            c.CorrelationId);
        await db.SaveChangesAsync(ct);
    }

    public static string Wire(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static string NewNonce() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>Wakes long-polls for a device on any instance when a command is dispatched to it.</summary>
internal sealed class CommandSignals : IBusSubscriber
{
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _waiters = new();

    public string Type => "command.dispatch";

    public void Handle(string payload)
    {
        var deviceId = JsonNode.Parse(payload)!["device_id"]!.GetValue<Guid>();
        if (_waiters.TryRemove(deviceId, out var tcs)) tcs.TrySetResult();
    }

    /// <summary>Register before checking the database so a dispatch between check and wait is not lost.</summary>
    public Task WaitHandle(Guid deviceId) =>
        _waiters.GetOrAdd(deviceId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
}

internal sealed class CommandQueue(RdcDbContext db, CommandMachine machine, IAuditLog audit, TimeProvider clock) : ICommandQueue
{
    public async Task OnLockEventAsync(Guid deviceId, string type, Guid? lockId, string? reason, DateTimeOffset at, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await VendorLocks.OnAgentEventAsync(db, audit, deviceId, type, lockId, reason, at, ct);
        await tx.CommitAsync(ct);
    }

    private sealed record QcRow(Guid DeviceId, string State, DateTimeOffset CreatedAt);

    public async Task<IReadOnlyDictionary<Guid, (string State, DateTimeOffset RequestedAt)>> QcNoticesAsync(IReadOnlyCollection<Guid> deviceIds,
        CancellationToken ct = default)
    {
        var ids = deviceIds.ToArray();
        var rows = await db.Database.SqlQuery<QcRow>($"""
            SELECT DISTINCT ON (device_id) device_id, state, created_at FROM commands
            WHERE device_id = ANY({ids}) AND type = 'show_notice' AND payload->>'category' = 'qc_test'
            ORDER BY device_id, created_at DESC
            """).ToListAsync(ct);
        return rows.ToDictionary(r => r.DeviceId, r => (r.State, r.CreatedAt));
    }

    public async Task<int> CancelOpenAsync(Guid deviceId, string reason, CancellationToken ct = default)
    {
        CommandState[] open = [CommandState.AwaitingApproval, CommandState.Approved, CommandState.Queued];
        var cmds = await db.Set<Command>().Where(c => c.DeviceId == deviceId && open.Contains(c.State)).ToListAsync(ct);
        foreach (var c in cmds) await machine.MoveAsync(c, CommandState.Cancelled, reason, ct);
        if (await LostModes.OpenAsync(db, deviceId, null, ct) is { } lost) await LostModes.EndAsync(db, audit, lost.Mode, "no_longer_permitted", clock.GetUtcNow(), ct);
        return cmds.Count;
    }

    public Task<bool> HasPendingAsync(Guid deviceId, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        return db.Set<Command>().AnyAsync(c => c.DeviceId == deviceId && c.State == CommandState.Queued && c.ExpiresAt > now, ct);
    }

    private sealed record StatsRow(int Total, int Failed, double? P50, double? P95);

    public async Task<CommandStats> StatsAsync(DateTimeOffset since, CancellationToken ct = default)
    {
        // Through EF so the tenant setting (RLS) is applied like every other query; the tenant filter is explicit SQL here.
        var r = (await db.Database.SqlQuery<StatsRow>($"""
            SELECT count(*)::int AS total, (count(*) FILTER (WHERE state = 'failed'))::int AS failed,
                   percentile_cont(0.5) WITHIN GROUP (ORDER BY extract(epoch FROM delivered_at - queued_at)) AS p50,
                   percentile_cont(0.95) WITHIN GROUP (ORDER BY extract(epoch FROM delivered_at - queued_at)) AS p95
            FROM commands WHERE created_at >= {since} AND tenant_id = {db.CurrentTenant}
            """).ToListAsync(ct)).Single();
        static double? D(double? v) => v is { } x ? Math.Round(x, 2) : null;
        return new CommandStats(r.Total, r.Failed, D(r.P50), D(r.P95));
    }

    public async Task FailFromAgentRejectionAsync(Guid deviceId, Guid commandId, string rejectionType, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var c = await db.Set<Command>().FromSql($"SELECT * FROM commands WHERE id = {commandId} AND device_id = {deviceId} FOR UPDATE")
            .FirstOrDefaultAsync(ct);
        if (c is null || c.State is not (CommandState.Queued or CommandState.Delivered)) return;
        c.ResultCode = "agent_rejected";
        c.ResultDetail = rejectionType;
        c.AckedAt = clock.GetUtcNow();
        await machine.MoveAsync(c, CommandState.Failed, $"agent_rejected: {rejectionType}", ct);
        await tx.CommitAsync(ct);
    }
}

/// <summary>Expires non-terminal commands past expires_at (spec A4). A queued lock for an offline device simply never arrives.</summary>
internal sealed partial class ExpiryJob(IServiceScopeFactory scopes, TimeProvider clock, ILogger<ExpiryJob> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), clock);
        do
        {
            try { await RunOnceAsync(clock.GetUtcNow(), stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { LogFailed(log, ex); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task<int> RunOnceAsync(DateTimeOffset now, CancellationToken ct)
    {
        var n = 0;
        await TenantScopes.ForEachTenantAsync(scopes, async (sp, c) => n += await RunForTenantAsync(sp, now, c), ct);
        return n;
    }

    private static async Task<int> RunForTenantAsync(IServiceProvider sp, DateTimeOffset now, CancellationToken ct)
    {
        var db = sp.GetRequiredService<RdcDbContext>();
        var machine = sp.GetRequiredService<CommandMachine>();
        var n = 0;
        while (true)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var batch = await db.Set<Command>().FromSql($"""
                SELECT * FROM commands WHERE expires_at <= {now}
                  AND state IN ('awaiting_approval','approved','queued','delivered')
                ORDER BY expires_at LIMIT 100 FOR UPDATE SKIP LOCKED
                """).ToListAsync(ct);
            foreach (var c in batch)
            {
                c.ResultCode ??= c.State == CommandState.Delivered ? "no_result_before_expiry" : "not_delivered_before_expiry";
                await machine.MoveAsync(c, CommandState.Expired, c.ResultCode, ct);
            }
            await tx.CommitAsync(ct);
            n += batch.Count;
            if (batch.Count < 100) return n;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Command expiry job failed")]
    private static partial void LogFailed(ILogger logger, Exception ex);
}
