using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Modules.Security;

/// <summary>Records security events. Raising one never queues a command: alerts are for humans (no punitive automation).</summary>
internal sealed class SecurityEventService(RdcDbContext db, IErpOutbound erp, TimeProvider clock) : ISecurityEvents
{
    /// <summary>Signs someone may have interfered with the agent; forwarded to the CRM as device.tamper_alert (type and time only).</summary>
    internal static readonly HashSet<SecurityEventType> Tamper =
    [
        SecurityEventType.AgentMissing, SecurityEventType.ServiceStopped, SecurityEventType.SignatureMismatch, SecurityEventType.CertInvalid,
        SecurityEventType.WrongDeviceRejected, SecurityEventType.ReplayRejected, SecurityEventType.AgentUninstalled, SecurityEventType.WatchdogRestart,
        SecurityEventType.SafeModeBoot, SecurityEventType.ComponentChanged,
    ];

    internal static Task ForwardAsync(IErpOutbound erp, SecurityEvent e, CancellationToken ct) =>
        e.DeviceId is { } d && Tamper.Contains(e.Type)
            ? erp.EmitAsync("device.tamper_alert", d, new JsonObject
            {
                ["alert_type"] = Snake.ToSnake(e.Type.ToString()), ["severity"] = Snake.ToSnake(e.Severity.ToString()), ["occurred_at"] = e.CreatedAt,
            }, ct)
            : Task.CompletedTask;

    public async Task RaiseAsync(string type, string severity, Guid? deviceId, JsonObject details, bool? signatureValid = null, CancellationToken ct = default)
    {
        var e = new SecurityEvent
        {
            DeviceId = deviceId,
            Type = Enum.Parse<SecurityEventType>(Snake.ToPascal(type)),
            Severity = severity == "default" ? SecurityEndpoints.SeverityOf(Enum.Parse<SecurityEventType>(Snake.ToPascal(type)))
                : Enum.Parse<Severity>(Snake.ToPascal(severity)),
            Source = EventSource.Backend,
            Details = details.ToJsonString(),
            SignatureValid = signatureValid,
            CreatedAt = clock.GetUtcNow(),
        };
        db.Set<SecurityEvent>().Add(e);
        await AlertDeliveries.EnqueueAsync(db, e, ct);
        await db.SaveChangesAsync(ct);
        await ForwardAsync(erp, e, ct);
    }

    public async Task<bool> RaiseOnceAsync(string type, Guid? deviceId, JsonObject details, string dedupeKey, TimeSpan? window = null,
        CancellationToken ct = default)
    {
        var t = Enum.Parse<SecurityEventType>(Snake.ToPascal(type));
        var since = clock.GetUtcNow() - (window ?? TimeSpan.Zero);
        var key = new JsonObject { ["dedupe_key"] = dedupeKey }.ToJsonString();
        if (await db.Set<SecurityEvent>().AnyAsync(e => e.Type == t && e.DeviceId == deviceId && EF.Functions.JsonContains(e.Details, key)
                && (e.Status != AlertStatus.Resolved || e.CreatedAt >= since), ct))
            return false;
        details["dedupe_key"] = dedupeKey;
        await RaiseAsync(type, "default", deviceId, details, ct: ct);
        return true;
    }

    public Task<int> CountOpenAsync(Guid? deviceId, CancellationToken ct = default) =>
        db.Set<SecurityEvent>().CountAsync(e => (deviceId == null || e.DeviceId == deviceId) && e.Status == AlertStatus.Open, ct);

    public async Task<IReadOnlyDictionary<Guid, int>> OpenCountsAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken ct = default) =>
        await db.Set<SecurityEvent>().Where(e => e.DeviceId != null && deviceIds.Contains(e.DeviceId.Value) && e.Status == AlertStatus.Open)
            .GroupBy(e => e.DeviceId!.Value).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
}

internal static class SecurityEndpoints
{
    private static readonly HashSet<SecurityEventType> CommandRejections =
    [
        SecurityEventType.SignatureMismatch, SecurityEventType.ReplayRejected, SecurityEventType.WrongDeviceRejected,
        SecurityEventType.ExpiredRejected, SecurityEventType.ClockSkew, SecurityEventType.UnknownTypeRejected, SecurityEventType.StalePolicyRejected,
    ];

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/v1/security-events", List).Produces<Page<SecurityEventDto>>().ProducesProblem(400)
            .RequirePermission(Permission.SecurityEventRead).WithTags("Security");
        var g = app.MapGroup("/v1/security-events/{id:guid}").WithTags("Security");
        g.MapPost("/acknowledge", (Guid id, AlertActionRequest req, RdcDbContext db, IAuditLog audit, ActorContext actor, TimeProvider clock, CancellationToken ct) =>
            Transition(id, req, AlertStatus.Acknowledged, db, audit, actor, clock, ct)).Produces<SecurityEventDto>().ProducesProblem(404).ProducesProblem(409)
            .RequirePermission(Permission.SecurityEventManage).WithSummary("Take ownership of an open alert.");
        g.MapPost("/resolve", (Guid id, AlertActionRequest req, RdcDbContext db, IAuditLog audit, ActorContext actor, TimeProvider clock, CancellationToken ct) =>
            Transition(id, req, AlertStatus.Resolved, db, audit, actor, clock, ct)).Produces<SecurityEventDto>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(409)
            .RequirePermission(Permission.SecurityEventManage).WithSummary("Close an alert with a note (what was found / done).");
        app.MapPost("/v1/security-events", FromAgent).Accepts<JsonObject>("application/json").Produces(202).ProducesProblem(400)
            .AgentEndpoint().WithTags("Agent")
            .WithSummary("Agent-signed security event. Invalid signatures are stored with signature_valid=false and raise signature_mismatch.");
    }

    /// <summary>Default severities (prompt "Alert catalogue").</summary>
    internal static Severity SeverityOf(SecurityEventType t) => t switch
    {
        SecurityEventType.MassAction or SecurityEventType.BreakGlassEnabled or SecurityEventType.LockBypassSuspected => Severity.Critical,
        SecurityEventType.UnlockBackoff => Severity.High,
        SecurityEventType.CheckinRestricted or SecurityEventType.UnlockCodeFailed => Severity.Medium,
        SecurityEventType.SignatureMismatch or SecurityEventType.WrongDeviceRejected or SecurityEventType.ReplayRejected or SecurityEventType.CertInvalid
            or SecurityEventType.ServiceStopped or SecurityEventType.AgentUninstalled or SecurityEventType.WatchdogRestart or SecurityEventType.SafeModeBoot
            or SecurityEventType.ComponentChanged or SecurityEventType.BitlockerOff or SecurityEventType.SecureBootOff or SecurityEventType.DefenderOff
            or SecurityEventType.FirewallOff => Severity.High,
        SecurityEventType.UpdateFailed or SecurityEventType.UpdateRolledBack or SecurityEventType.ServiceUnhealthy or SecurityEventType.ClockSkew
            or SecurityEventType.AgentMissing or SecurityEventType.JoinStateChanged => Severity.Medium,
        _ => Severity.Low,
    };

    private static async Task<IResult> FromAgent(HttpRequest request, DeviceContext device, RdcDbContext db, ICommandQueue commands, IErpOutbound erp,
        TimeProvider clock, CancellationToken ct)
    {
        var (body, error) = await SchemaGate.ReadAsync(request, ct);
        if (error is not null) return error;
        if (SchemaGate.Check(SchemaGate.SecurityEvent, body) is { } invalid) return invalid;
        var id = device.Required;
        if (body.GetProperty("device_id").GetGuid() != id.DeviceId)
            return Problems.Of(400, "device_mismatch", "device_id must be the device the certificate belongs to.");

        var eventId = body.GetProperty("event_id").GetGuid();
        if (await db.Set<SecurityEvent>().AnyAsync(e => e.AgentEventId == eventId, ct))
            return TypedResults.Accepted((string?)null, new { duplicate = true });

        var signatureValid = SchemaGate.VerifyDeviceSignature(device.Certificate!, body);
        var type = Enum.Parse<SecurityEventType>(Snake.ToPascal(body.GetProperty("type").GetString()!));
        string? Str(string n) => body.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var commandId = Str("command_id") is { } c ? Guid.Parse(c) : (Guid?)null;
        var details = new JsonObject
        {
            ["command_id"] = commandId?.ToString(), ["key_id"] = Str("key_id"), ["reason"] = Str("reason"), ["occurred_at"] = Str("occurred_at"),
        };
        var now = clock.GetUtcNow();
        var recorded = new SecurityEvent
        {
            DeviceId = id.DeviceId, Type = type, Severity = SeverityOf(type), Source = EventSource.Agent, Details = details.ToJsonString(),
            SignatureValid = signatureValid, AgentEventId = eventId, CreatedAt = now,
        };
        db.Set<SecurityEvent>().Add(recorded);
        // An unsigned claim is not passed on as such; the mismatch it causes is.
        var mismatch = signatureValid ? null : new SecurityEvent
            {
                DeviceId = id.DeviceId, Type = SecurityEventType.SignatureMismatch, Severity = Severity.High, Source = EventSource.Backend,
                Details = new JsonObject { ["reason"] = "agent_event_signature_invalid", ["agent_event_id"] = eventId.ToString() }.ToJsonString(),
                SignatureValid = false, CreatedAt = now,
            };
        if (mismatch is not null) db.Set<SecurityEvent>().Add(mismatch);
        await AlertDeliveries.EnqueueAsync(db, mismatch ?? recorded, ct);
        await db.SaveChangesAsync(ct);
        if (signatureValid) await SecurityEventService.ForwardAsync(erp, recorded, ct);

        // Only a validly signed refusal from this device ends that device's command; an unsigned claim changes nothing.
        if (signatureValid && commandId is { } cmd && CommandRejections.Contains(type))
            await commands.FailFromAgentRejectionAsync(id.DeviceId, cmd, Snake.ToSnake(type.ToString()), ct);
        if (signatureValid && type is SecurityEventType.VendorLockApplied or SecurityEventType.UnlockCodeUsed)
            await commands.OnLockEventAsync(id.DeviceId, Snake.ToSnake(type.ToString()), commandId, Str("reason"),
                body.GetProperty("occurred_at").GetDateTimeOffset(), ct);
        return TypedResults.Accepted((string?)null, new { duplicate = false, signature_valid = signatureValid });
    }

    private static async Task<IResult> Transition(Guid id, AlertActionRequest req, AlertStatus to, RdcDbContext db, IAuditLog audit, ActorContext actor,
        TimeProvider clock, CancellationToken ct)
    {
        if (to == AlertStatus.Resolved && (req.Note?.Trim().Length ?? 0) < 10)
            return Problems.Of(400, "note_required", "Say what was found or done (at least 10 characters).");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var e = await db.Set<SecurityEvent>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (e is null) return Problems.Of(404, "alert_not_found");
        if (e.Status == AlertStatus.Resolved || e.Status == to) return Problems.Of(409, "alert_state", $"The alert is already {Snake.ToSnake(e.Status.ToString())}.");
        var before = Snake.ToSnake(e.Status.ToString());
        var now = clock.GetUtcNow();
        e.Status = to;
        if (to == AlertStatus.Acknowledged || e.AcknowledgedBy is null) { e.AcknowledgedBy = actor.UserId; e.AcknowledgedAt = now; }
        if (to == AlertStatus.Resolved) { e.ResolvedBy = actor.UserId; e.ResolvedAt = now; e.ResolutionNote = req.Note!.Trim(); }
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry($"alert.{Snake.ToSnake(to.ToString())}", "security_event", id.ToString(),
            new JsonObject { ["status"] = before }, new JsonObject { ["status"] = Snake.ToSnake(to.ToString()), ["type"] = Snake.ToSnake(e.Type.ToString()) },
            req.Note?.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(ToDto(e));
    }

    internal static SecurityEventDto ToDto(SecurityEvent e) => new(e.Id, e.DeviceId, Snake.ToSnake(e.Type.ToString()),
        Snake.ToSnake(e.Severity.ToString()), Snake.ToSnake(e.Source.ToString()), JsonNode.Parse(e.Details), e.SignatureValid,
        Snake.ToSnake(e.Status.ToString()), e.CreatedAt, e.AcknowledgedBy, e.AcknowledgedAt, e.ResolvedBy, e.ResolvedAt, e.ResolutionNote);

    private static async Task<IResult> List(RdcDbContext db, IDeviceRegistry devices, CancellationToken ct,
        [FromQuery(Name = "device_id")] Guid? deviceId = null,
        [FromQuery(Name = "type")] string? type = null,
        [FromQuery(Name = "status")] string? status = null,
        [FromQuery(Name = "severity")] string? severity = null,
        [FromQuery(Name = "cursor")] Guid? cursor = null,
        [FromQuery(Name = "limit")] int limit = 50)
    {
        if (limit is < 1 or > 200) return Problems.Of(400, "invalid_limit", "limit must be 1..200");
        var q = db.Set<SecurityEvent>().AsNoTracking();
        if (deviceId is not null) q = q.Where(e => e.DeviceId == deviceId);
        if (type is not null)
        {
            if (!Enum.TryParse<SecurityEventType>(Snake.ToPascal(type), out var t)) return Problems.Of(400, "invalid_type");
            q = q.Where(e => e.Type == t);
        }
        if (status is not null)
        {
            if (!Enum.TryParse<AlertStatus>(Snake.ToPascal(status), out var st)) return Problems.Of(400, "invalid_status");
            q = q.Where(e => e.Status == st);
        }
        if (severity is not null)
        {
            if (!Enum.TryParse<Severity>(Snake.ToPascal(severity), out var sv)) return Problems.Of(400, "invalid_severity");
            var atLeast = Enum.GetValues<Severity>().Where(x => x >= sv).ToList(); // stored as text: compare as a set, not lexically
            q = q.Where(e => atLeast.Contains(e.Severity));
        }
        if (cursor is not null) q = q.Where(e => e.Id < cursor); // UUIDv7: newest first
        var rows = await q.OrderByDescending(e => e.Id).Take(limit + 1).ToListAsync(ct);
        var page = rows.Take(limit).ToList();
        var names = await devices.AssetIdsAsync(page.Where(e => e.DeviceId is not null).Select(e => e.DeviceId!.Value).Distinct().ToList(), ct);
        var items = page.Select(e => ToDto(e) with { DeviceAssetId = e.DeviceId is { } d ? names.GetValueOrDefault(d) : null }).ToList();
        return TypedResults.Ok(new Page<SecurityEventDto>(items, rows.Count > limit ? items[^1].Id.ToString() : null));
    }
}
