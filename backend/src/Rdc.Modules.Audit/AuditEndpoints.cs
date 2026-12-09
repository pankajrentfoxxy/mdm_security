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

        g.MapGet("/export", Export).Produces(200, contentType: "text/csv").ProducesProblem(400).ProducesProblem(413)
            .RequirePermission(Permission.AuditExport).RequireStepUp()
            .WithSummary("Export CSV/JSON with the same filters as the list (≤50,000 rows). Step-up; the export is itself audited.");

        g.MapGet("/chain-status", async (AuditChainVerifier v, CancellationToken ct) => TypedResults.Ok(await v.VerifyAsync(ct)))
            .RequirePermission(Permission.AuditRead)
            .WithSummary("Recompute the hash chain and report the first broken link, if any.");
    }

    private static IQueryable<AuditEvent> Filter(IQueryable<AuditEvent> q, string? actorId, string? action, string? targetType, string? targetId,
        Guid? correlationId, DateTimeOffset? from, DateTimeOffset? to)
    {
        if (actorId is not null) q = q.Where(e => e.ActorId == actorId);
        if (action is not null) q = q.Where(e => e.Action == action);
        if (targetType is not null) q = q.Where(e => e.TargetType == targetType);
        if (targetId is not null) q = q.Where(e => e.TargetId == targetId);
        if (correlationId is not null) q = q.Where(e => e.CorrelationId == correlationId);
        if (from is not null) q = q.Where(e => e.OccurredAt >= from);
        if (to is not null) q = q.Where(e => e.OccurredAt < to);
        return q;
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
        var q = Filter(db.Set<AuditEvent>().AsNoTracking(), actorId, action, targetType, targetId, correlationId, from, to);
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

    public const int MaxExportRows = 50_000;

    /// <summary>
    /// Export (step-up). The export is itself an audit event, committed before the file is returned, recording the
    /// filters, row count and SHA-256 of the exact bytes handed out.
    /// </summary>
    private static async Task<IResult> Export(
        RdcDbContext db, IAuditLog audit, CancellationToken ct,
        [FromQuery(Name = "format")] string format = "csv",
        [FromQuery(Name = "actor_id")] string? actorId = null,
        [FromQuery(Name = "action")] string? action = null,
        [FromQuery(Name = "target_type")] string? targetType = null,
        [FromQuery(Name = "target_id")] string? targetId = null,
        [FromQuery(Name = "correlation_id")] Guid? correlationId = null,
        [FromQuery(Name = "from")] DateTimeOffset? from = null,
        [FromQuery(Name = "to")] DateTimeOffset? to = null,
        [FromQuery(Name = "reason")] string? reason = null)
    {
        if (format is not ("csv" or "json")) return Problems.Of(400, "invalid_format", "csv | json");
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 10) return Problems.Of(400, "reason_required");
        var q = Filter(db.Set<AuditEvent>().AsNoTracking(), actorId, action, targetType, targetId, correlationId, from, to);
        var rows = await q.OrderBy(e => e.Seq).Take(MaxExportRows + 1).ToListAsync(ct);
        if (rows.Count > MaxExportRows) return Problems.Of(413, "export_too_large", $"Narrow the filters: at most {MaxExportRows} rows per export.");
        var dtos = rows.Select(ToDto).ToList();
        var bytes = format == "json" ? JsonSerializer.SerializeToUtf8Bytes(dtos, Json) : System.Text.Encoding.UTF8.GetBytes(Csv(dtos));
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await audit.AppendAsync(new AuditEntry("audit.exported", "audit_events", null, After: new JsonObject
        {
            ["format"] = format, ["rows"] = dtos.Count, ["sha256"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)),
            ["first_seq"] = dtos.FirstOrDefault()?.Seq, ["last_seq"] = dtos.LastOrDefault()?.Seq,
            ["filters"] = new JsonObject
            {
                ["actor_id"] = actorId, ["action"] = action, ["target_type"] = targetType, ["target_id"] = targetId,
                ["correlation_id"] = correlationId?.ToString(), ["from"] = from, ["to"] = to,
            },
        }, Reason: reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.File(bytes, format == "json" ? "application/json" : "text/csv", $"rdc-audit-{DateTime.UtcNow:yyyyMMddHHmmss}.{format}");
    }

    private static string Csv(IEnumerable<AuditEventDto> rows)
    {
        static string F(object? v)
        {
            var s = v switch
            {
                null => "",
                DateTimeOffset d => d.ToString("O", CultureInfo.InvariantCulture),
                JsonNode n => n.ToJsonString(),
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => v.ToString() ?? "",
            };
            // Quote everything; neutralise spreadsheet formula injection.
            if (s.Length > 0 && "=+-@\t\r".Contains(s[0], StringComparison.Ordinal)) s = "'" + s;
            return "\"" + s.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        }
        var sb = new System.Text.StringBuilder("seq,occurred_at,actor_type,actor_id,actor_ip,action,target_type,target_id,correlation_id,reason,break_glass,before,after,prev_hash,hash\n");
        foreach (var e in rows)
            sb.AppendJoin(',', F(e.Seq), F(e.OccurredAt), F(e.ActorType), F(e.ActorId), F(e.ActorIp), F(e.Action), F(e.TargetType), F(e.TargetId),
                F(e.CorrelationId), F(e.Reason), F(e.BreakGlass), F(e.Before), F(e.After), F(e.PrevHash), F(e.Hash)).Append('\n');
        return sb.ToString();
    }

    internal static AuditEventDto ToDto(AuditEvent e) => new(
        e.Id, e.Seq, e.OccurredAt, Snake.ToSnake(e.ActorType.ToString()), e.ActorId, e.ActorIp, e.Action, e.TargetType,
        e.TargetId, e.CorrelationId, e.Before is null ? null : JsonNode.Parse(e.Before), e.After is null ? null : JsonNode.Parse(e.After),
        e.Reason, e.BreakGlass, e.PrevHash, e.Hash);
}
