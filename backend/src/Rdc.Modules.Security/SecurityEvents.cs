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
internal sealed class SecurityEventService(RdcDbContext db, TimeProvider clock) : ISecurityEvents
{
    public async Task RaiseAsync(string type, string severity, Guid? deviceId, JsonObject details, bool? signatureValid = null, CancellationToken ct = default)
    {
        db.Set<SecurityEvent>().Add(new SecurityEvent
        {
            DeviceId = deviceId,
            Type = Enum.Parse<SecurityEventType>(Snake.ToPascal(type)),
            Severity = Enum.Parse<Severity>(Snake.ToPascal(severity)),
            Source = EventSource.Backend,
            Details = details.ToJsonString(),
            SignatureValid = signatureValid,
            CreatedAt = clock.GetUtcNow(),
        });
        await db.SaveChangesAsync(ct);
    }

    public Task<int> CountOpenAsync(Guid deviceId, CancellationToken ct = default) =>
        db.Set<SecurityEvent>().CountAsync(e => e.DeviceId == deviceId && e.Status == AlertStatus.Open, ct);
}

internal static class SecurityEndpoints
{
    public static void Map(IEndpointRouteBuilder app) =>
        app.MapGet("/v1/security-events", List).Produces<Page<SecurityEventDto>>().ProducesProblem(400)
            .RequirePermission(Permission.SecurityEventRead).WithTags("Security");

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
