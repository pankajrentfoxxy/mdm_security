using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Modules.Erp;

internal static class ErpSyncEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        // CRM-facing (HMAC). These grant the CRM nothing else in RDC.
        var erp = app.MapGroup("/v1/erp/events").WithTags("ERP (CRM-facing)");
        erp.MapPost("", Receive).ErpEndpoint().Accepts<JsonObject>("application/json")
            .Produces<ErpEventAckDto>(202).Produces<ErpEventAckDto>(200).ProducesProblem(400).ProducesProblem(401)
            .WithSummary("Inbound CRM event (shared/erp/erp-event.v1.schema.json). Deduplicated by message_id; 200 on a duplicate.");
        erp.MapGet("/{messageId:guid}", Status).ErpEndpoint().Produces<ErpEventAckDto>().ProducesProblem(404)
            .WithSummary("Processing status of an event the CRM sent.");

        // Admin (ERP Sync screen).
        var g = app.MapGroup("/v1/erp/sync").WithTags("ERP sync");
        g.MapGet("/status", SyncStatus).Produces<ErpSyncStatusDto>().RequirePermission(Permission.ErpSyncRead);
        g.MapGet("/messages", Messages).Produces<IReadOnlyList<ErpMessageDto>>().RequirePermission(Permission.ErpSyncRead)
            .WithSummary("direction=inbox|outbox, optional status filter (dead_lettered for the dead-letter view).");
        g.MapPost("/inbox/{id:guid}/replay", ReplayInbox).Produces<ErpMessageDto>().ProducesProblem(409).RequirePermission(Permission.ErpSyncManage);
        g.MapPost("/outbox/{id:guid}/replay", ReplayOutbox).Produces<ErpMessageDto>().ProducesProblem(409).RequirePermission(Permission.ErpSyncManage);
        g.MapGet("/mismatches", Mismatches).Produces<IReadOnlyList<MismatchDto>>().RequirePermission(Permission.ErpSyncRead);
        g.MapPost("/mismatches/{id:guid}/review", Review).Produces<MismatchDto>().ProducesProblem(409).RequirePermission(Permission.ErpSyncManage);
        g.MapPost("/reconcile", Reconcile).Produces<object>().RequirePermission(Permission.ErpSyncManage)
            .WithSummary("Run the reconciliation now (it also runs on a schedule).");
    }

    private static ErpEventAckDto Ack(ErpInboxMessage m, bool duplicate) =>
        new(m.MessageId, Snake.ToSnake(m.Status.ToString()), m.Outcome, m.LastError, duplicate);

    private static async Task<IResult> Receive(HttpContext ctx, RdcDbContext db, InboxProcessor processor, TimeProvider clock, CancellationToken ct)
    {
        var bytes = (byte[])ctx.Items[ErpSignature.BodyItem]!;
        JsonElement body;
        try { body = JsonDocument.Parse(bytes).RootElement; }
        catch (JsonException) { return Problems.Of(400, "invalid_json"); }
        if (SchemaGate.Check(SchemaGate.ErpEvent, body) is { } invalid) return invalid;
        var id = body.GetProperty("message_id").GetGuid();
        var inserted = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO erp_event_inbox (message_id, tenant_id, source, type, payload, occurred_at, received_at, status, attempts)
            VALUES ({id}, current_setting('rdc.tenant_id')::uuid, 'crm', {body.GetProperty("type").GetString()}, {body.GetRawText()}::jsonb, {body.GetProperty("occurred_at").GetDateTimeOffset()},
                    {clock.GetUtcNow()}, 'received', 0)
            ON CONFLICT (message_id) DO NOTHING
            """, ct);
        if (inserted == 0)
            return TypedResults.Ok(Ack(await db.Set<ErpInboxMessage>().AsNoTracking().FirstAsync(m => m.MessageId == id, ct), true));
        var m = await processor.ProcessAsync(id, ct);
        return TypedResults.Accepted($"/v1/erp/events/{id}", Ack(m!, false));
    }

    private static async Task<IResult> Status(Guid messageId, RdcDbContext db, CancellationToken ct) =>
        await db.Set<ErpInboxMessage>().AsNoTracking().FirstOrDefaultAsync(m => m.MessageId == messageId, ct) is { } m
            ? TypedResults.Ok(Ack(m, false)) : Problems.Of(404, "message_not_found");

    private static async Task<IResult> SyncStatus(RdcDbContext db, IOptions<ErpOptions> options, TimeProvider clock, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var inbox = await db.Set<ErpInboxMessage>().GroupBy(m => m.Status).Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct);
        var outbox = await db.Set<ErpOutboxMessage>().GroupBy(m => m.Status).Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct);
        var oldestIn = await db.Set<ErpInboxMessage>().Where(m => m.Status == MessageStatus.Received || m.Status == MessageStatus.Failed)
            .MinAsync(m => (DateTimeOffset?)m.ReceivedAt, ct);
        var oldestOut = await db.Set<ErpOutboxMessage>().Where(m => m.Status == OutboxStatus.Pending || m.Status == OutboxStatus.Failed)
            .MinAsync(m => (DateTimeOffset?)m.OccurredAt, ct);
        var run = await db.Set<ReconciliationRun>().AsNoTracking().Where(r => r.FinishedAt != null).OrderByDescending(r => r.StartedAt).FirstOrDefaultAsync(ct);
        return TypedResults.Ok(new ErpSyncStatusDto(
            inbox.ToDictionary(x => Snake.ToSnake(x.Key.ToString()), x => x.N), outbox.ToDictionary(x => Snake.ToSnake(x.Key.ToString()), x => x.N),
            oldestIn is { } i ? Math.Round((now - i).TotalSeconds, 1) : null, oldestOut is { } o ? Math.Round((now - o).TotalSeconds, 1) : null,
            await db.Set<ReconciliationMismatch>().CountAsync(m => m.Status == MismatchStatus.Open, ct),
            run?.FinishedAt, run?.Error, run?.Checked, options.Value.CrmBaseUrl is not null, now));
    }

    private static ErpMessageDto In(ErpInboxMessage m) => new(m.MessageId, "inbox", m.Type, Snake.ToSnake(m.Status.ToString()), m.Outcome, m.Attempts,
        m.LastError, m.OccurredAt, m.ReceivedAt, m.ProcessedAt, m.NextAttemptAt, JsonNode.Parse(m.Payload));

    private static ErpMessageDto Out(ErpOutboxMessage m) => new(m.MessageId, "outbox", m.Type, Snake.ToSnake(m.Status.ToString()), null, m.Attempts,
        m.LastError, m.OccurredAt, null, m.DeliveredAt, m.NextAttemptAt, JsonNode.Parse(m.Payload));

    private static async Task<IResult> Messages(RdcDbContext db, string? direction, string? status, int? limit, CancellationToken ct)
    {
        var n = Math.Clamp(limit ?? 100, 1, 500);
        if (direction is null or "inbox")
        {
            var q = db.Set<ErpInboxMessage>().AsNoTracking();
            if (status is not null)
            {
                if (!Enum.TryParse<MessageStatus>(Snake.ToPascal(status), out var s)) return Problems.Of(400, "invalid_status");
                q = q.Where(m => m.Status == s);
            }
            return TypedResults.Ok((await q.OrderByDescending(m => m.ReceivedAt).Take(n).ToListAsync(ct)).Select(In).ToList());
        }
        if (direction != "outbox") return Problems.Of(400, "invalid_direction", "inbox|outbox");
        var oq = db.Set<ErpOutboxMessage>().AsNoTracking();
        if (status is not null)
        {
            if (!Enum.TryParse<OutboxStatus>(Snake.ToPascal(status), out var s)) return Problems.Of(400, "invalid_status");
            oq = oq.Where(m => m.Status == s);
        }
        return TypedResults.Ok((await oq.OrderByDescending(m => m.OccurredAt).Take(n).ToListAsync(ct)).Select(Out).ToList());
    }

    private static bool BadReason(string? r) => string.IsNullOrWhiteSpace(r) || r.Trim().Length < 10;

    private static async Task<IResult> ReplayInbox(Guid id, PolicyActionRequest req, RdcDbContext db, IAuditLog audit, InboxProcessor processor,
        ActorContext actor, CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            var m = await db.Set<ErpInboxMessage>().FirstOrDefaultAsync(x => x.MessageId == id, ct);
            if (m is null) return Problems.Of(404, "message_not_found");
            if (m.Status != MessageStatus.DeadLettered) return Problems.Of(409, "not_dead_lettered");
            m.Status = MessageStatus.Received;
            m.Attempts = 0;
            m.LastError = null;
            await db.SaveChangesAsync(ct);
            await audit.AppendAsync(new AuditEntry("erp.inbox_replayed", "erp_message", id.ToString(), Reason: req.Reason.Trim()), ct);
            await tx.CommitAsync(ct);
        }
        // The replayed event is applied as the CRM (it is CRM data), and the audit row above records who asked.
        var userCorrelation = actor.CorrelationId;
        var done = await processor.ProcessAsync(id, ct);
        actor.CorrelationId = userCorrelation;
        return TypedResults.Ok(In(done!));
    }

    private static async Task<IResult> ReplayOutbox(Guid id, PolicyActionRequest req, RdcDbContext db, IAuditLog audit, CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var m = await db.Set<ErpOutboxMessage>().FirstOrDefaultAsync(x => x.MessageId == id, ct);
        if (m is null) return Problems.Of(404, "message_not_found");
        if (m.Status != OutboxStatus.DeadLettered) return Problems.Of(409, "not_dead_lettered");
        m.Status = OutboxStatus.Pending;
        m.Attempts = 0;
        m.NextAttemptAt = null;
        m.LastError = null;
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("erp.outbox_replayed", "erp_message", id.ToString(), Reason: req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(Out(m));
    }

    private static MismatchDto ToDto(ReconciliationMismatch m) => new(m.Id, m.AssetId, m.Kind, m.CrmValue, m.RdcValue, Snake.ToSnake(m.Status.ToString()),
        m.DetectedAt, m.LastSeenAt, m.ReviewedBy, m.ReviewedAt, m.ReviewNote);

    private static async Task<IResult> Mismatches(RdcDbContext db, string? status, CancellationToken ct)
    {
        var q = db.Set<ReconciliationMismatch>().AsNoTracking();
        if (status is not null)
        {
            if (!Enum.TryParse<MismatchStatus>(Snake.ToPascal(status), out var s)) return Problems.Of(400, "invalid_status");
            q = q.Where(m => m.Status == s);
        }
        return TypedResults.Ok((await q.OrderByDescending(m => m.LastSeenAt).Take(500).ToListAsync(ct)).Select(ToDto).ToList());
    }

    private static async Task<IResult> Review(Guid id, PolicyActionRequest req, RdcDbContext db, IAuditLog audit, ActorContext actor, TimeProvider clock,
        CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var m = await db.Set<ReconciliationMismatch>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (m is null) return Problems.Of(404, "mismatch_not_found");
        if (m.Status != MismatchStatus.Open) return Problems.Of(409, "mismatch_not_open");
        m.Status = MismatchStatus.Reviewed;
        m.ReviewedBy = actor.UserId;
        m.ReviewedAt = clock.GetUtcNow();
        m.ReviewNote = req.Reason.Trim();
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("erp.mismatch_reviewed", "erp_mismatch", id.ToString(),
            After: new JsonObject { ["asset_id"] = m.AssetId, ["kind"] = m.Kind }, Reason: m.ReviewNote), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(ToDto(m));
    }

    private static async Task<IResult> Reconcile(ErpWorker worker, TenantContext tenant, IOptions<ErpOptions> options, CancellationToken ct)
    {
        if (tenant.Required != options.Value.TenantId) return Problems.Of(409, "erp_not_connected", "This organisation has no CRM connector yet.");
        var run = await worker.ReconcileAsync(ct);
        return TypedResults.Ok(new { run.Id, run.Checked, run.Mismatches, run.Error, run.FinishedAt });
    }
}
