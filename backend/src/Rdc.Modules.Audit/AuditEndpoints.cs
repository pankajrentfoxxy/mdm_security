using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Modules.Audit;

public sealed class AuditModule : IModule
{
    public string Name => "Audit";

    public void Register(IServiceCollection services, IConfiguration config)
    {
        services.Configure<AuditOptions>(config.GetSection("Audit"));
        services.AddScoped<IAuditLog, AuditLog>();
        services.AddScoped<AuditChainVerifier>();
        services.AddSingleton<AuditDigestJob>();
        services.AddHostedService(sp => sp.GetRequiredService<AuditDigestJob>());
    }

    public void MapEndpoints(IEndpointRouteBuilder app) => AuditEndpoints.Map(app);
}

internal static class AuditEndpoints
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/v1/audit-events").WithTags("Audit");

        g.MapGet("", List).Produces<Page<AuditEventDto>>().RequirePermission(Permission.AuditRead)
            .WithSummary("Audit Explorer: filter by actor, target, action, correlation and time; newest first.");

        g.MapGet("/chain-status", async (AuditChainVerifier v, CancellationToken ct) => TypedResults.Ok(await v.VerifyAsync(ct)))
            .RequirePermission(Permission.AuditRead)
            .WithSummary("Recompute the hash chain and report the first broken link, if any.");
    }

    private static async Task<IResult> List(
        RdcDbContext db, CancellationToken ct,
        [FromQuery(Name = "actor_id")] string? actorId = null,
        [FromQuery(Name = "action")] string? action = null,
        [FromQuery(Name = "target_type")] string? targetType = null,
        [FromQuery(Name = "target_id")] string? targetId = null,
        [FromQuery(Name = "correlation_id")] Guid? correlationId = null,
        [FromQuery(Name = "from")] DateTimeOffset? from = null,
        [FromQuery(Name = "to")] DateTimeOffset? to = null,
        [FromQuery(Name = "cursor")] string? cursor = null,
        [FromQuery(Name = "limit")] int limit = 50)
    {
        if (limit is < 1 or > 200) return Problems.Of(400, "invalid_limit", "limit must be 1..200");
        var q = db.Set<AuditEvent>().AsNoTracking();
        if (actorId is not null) q = q.Where(e => e.ActorId == actorId);
        if (action is not null) q = q.Where(e => e.Action == action);
        if (targetType is not null) q = q.Where(e => e.TargetType == targetType);
        if (targetId is not null) q = q.Where(e => e.TargetId == targetId);
        if (correlationId is not null) q = q.Where(e => e.CorrelationId == correlationId);
        if (from is not null) q = q.Where(e => e.OccurredAt >= from);
        if (to is not null) q = q.Where(e => e.OccurredAt < to);
        if (cursor is not null)
        {
            if (!long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var before))
                return Problems.Of(400, "invalid_cursor");
            q = q.Where(e => e.Seq < before);
        }
        var rows = await q.OrderByDescending(e => e.Seq).Take(limit + 1).ToListAsync(ct);
        var next = rows.Count > limit ? rows[limit - 1].Seq.ToString(CultureInfo.InvariantCulture) : null;
        return TypedResults.Ok(new Page<AuditEventDto>(rows.Take(limit).Select(ToDto).ToList(), next));
    }

    internal static AuditEventDto ToDto(AuditEvent e) => new(
        e.Id, e.Seq, e.OccurredAt, Snake.ToSnake(e.ActorType.ToString()), e.ActorId, e.ActorIp, e.Action, e.TargetType,
        e.TargetId, e.CorrelationId, e.Before is null ? null : JsonNode.Parse(e.Before), e.After is null ? null : JsonNode.Parse(e.After),
        e.Reason, e.BreakGlass, e.PrevHash, e.Hash);
}
