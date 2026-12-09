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
        SecurityEventType.WrongDeviceRejected, SecurityEventType.ReplayRejected,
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
            Severity = Enum.Parse<Severity>(Snake.ToPascal(severity)),
            Source = EventSource.Backend,
            Details = details.ToJsonString(),
            SignatureValid = signatureValid,
            CreatedAt = clock.GetUtcNow(),
        };
        db.Set<SecurityEvent>().Add(e);
        await db.SaveChangesAsync(ct);
        await ForwardAsync(erp, e, ct);
    }

    public Task<int> CountOpenAsync(Guid? deviceId, CancellationToken ct = default) =>
        db.Set<SecurityEvent>().CountAsync(e => (deviceId == null || e.DeviceId == deviceId) && e.Status == AlertStatus.Open, ct);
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
        app.MapPost("/v1/security-events", FromAgent).Accepts<JsonObject>("application/json").Produces(202).ProducesProblem(400)
            .AgentEndpoint().WithTags("Agent")
            .WithSummary("Agent-signed security event. Invalid signatures are stored with signature_valid=false and raise signature_mismatch.");
    }

    private static Severity SeverityOf(SecurityEventType t) => t switch
    {
        SecurityEventType.SignatureMismatch or SecurityEventType.WrongDeviceRejected or SecurityEventType.ReplayRejected => Severity.High,
        SecurityEventType.UpdateFailed or SecurityEventType.ServiceUnhealthy or SecurityEventType.ClockSkew => Severity.Medium,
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
        if (!signatureValid)
            db.Set<SecurityEvent>().Add(new SecurityEvent
            {
                DeviceId = id.DeviceId, Type = SecurityEventType.SignatureMismatch, Severity = Severity.High, Source = EventSource.Backend,
                Details = new JsonObject { ["reason"] = "agent_event_signature_invalid", ["agent_event_id"] = eventId.ToString() }.ToJsonString(),
                SignatureValid = false, CreatedAt = now,
            });
        await db.SaveChangesAsync(ct);
        if (signatureValid) await SecurityEventService.ForwardAsync(erp, recorded, ct);

        // Only a validly signed refusal from this device ends that device's command; an unsigned claim changes nothing.
        if (signatureValid && commandId is { } cmd && CommandRejections.Contains(type))
            await commands.FailFromAgentRejectionAsync(id.DeviceId, cmd, Snake.ToSnake(type.ToString()), ct);
        return TypedResults.Accepted((string?)null, new { duplicate = false, signature_valid = signatureValid });
    }

    private static async Task<IResult> List(RdcDbContext db, CancellationToken ct,
        [FromQuery(Name = "device_id")] Guid? deviceId = null,
        [FromQuery(Name = "type")] string? type = null,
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
        if (cursor is not null) q = q.Where(e => e.Id < cursor); // UUIDv7: newest first
        var rows = await q.OrderByDescending(e => e.Id).Take(limit + 1).ToListAsync(ct);
        var items = rows.Take(limit).Select(e => new SecurityEventDto(e.Id, e.DeviceId, Snake.ToSnake(e.Type.ToString()),
            Snake.ToSnake(e.Severity.ToString()), Snake.ToSnake(e.Source.ToString()), JsonNode.Parse(e.Details), e.SignatureValid,
            Snake.ToSnake(e.Status.ToString()), e.CreatedAt)).ToList();
        return TypedResults.Ok(new Page<SecurityEventDto>(items, rows.Count > limit ? items[^1].Id.ToString() : null));
    }
}
