using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Modules.Recovery;

/// <summary>
/// Recovery cases: a human workflow record. Nothing here creates a command or a notice; linked commands are
/// requested separately through the Command Center with their own policy check and approval.
/// Visible to Operations, Finance, Security roles and Auditors (RecoveryRead); written by Operations and Finance.
/// </summary>
internal static class RecoveryEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/v1/recovery-cases").WithTags("Recovery");
        g.MapGet("", List).Produces<IReadOnlyList<RecoveryCaseDto>>().RequirePermission(Permission.RecoveryRead);
        g.MapGet("/{id:guid}", Detail).Produces<RecoveryCaseDto>().ProducesProblem(404).RequirePermission(Permission.RecoveryRead);
        g.MapPost("", Create).Produces<RecoveryCaseDto>(201).ProducesProblem(400).ProducesProblem(404).RequirePermission(Permission.RecoveryWrite);
        g.MapPost("/{id:guid}/notes", Note).Produces<RecoveryNoteDto>(201).ProducesProblem(409).RequirePermission(Permission.RecoveryWrite)
            .WithSummary("Append a note. Notes are append-only.");
        g.MapPost("/{id:guid}/owner", Assign).Produces<RecoveryCaseDto>().ProducesProblem(409).RequirePermission(Permission.RecoveryWrite);
        g.MapPost("/{id:guid}/status", SetStatus).Produces<RecoveryCaseDto>().ProducesProblem(400).ProducesProblem(409)
            .RequirePermission(Permission.RecoveryWrite).WithSummary("under_review, or closed with a disposition.");
    }

    private static bool BadReason(string? r) => string.IsNullOrWhiteSpace(r) || r.Trim().Length < 10;

    private static async Task<RecoveryCaseDto> ToDto(RecoveryCase c, IDeviceRegistry devices, ICustomerDirectory customers, IReadOnlyList<RecoveryNoteDto>? notes,
        CancellationToken ct)
    {
        var d = await devices.FindAsync(c.DeviceId, ct);
        var k = c.ContractId is { } kid ? await customers.GetContractAsync(kid, ct) : null;
        return new(c.Id, c.DeviceId, d?.AssetId, c.ContractId, k?.ErpContractId, c.ErpCaseRef, c.OpenedBy, c.OwnerId, Snake.ToSnake(c.Status.ToString()),
            c.Disposition, c.CreatedAt, notes);
    }

    private static async Task<IResult> List(RdcDbContext db, IDeviceRegistry devices, ICustomerDirectory customers, string? status, Guid? deviceId,
        CancellationToken ct)
    {
        var q = db.Set<RecoveryCase>().AsNoTracking();
        if (status is not null)
        {
            if (!Enum.TryParse<RecoveryStatus>(Snake.ToPascal(status), out var s)) return Problems.Of(400, "invalid_status");
            q = q.Where(c => c.Status == s);
        }
        if (deviceId is { } dv) q = q.Where(c => c.DeviceId == dv);
        var rows = await q.OrderByDescending(c => c.CreatedAt).Take(200).ToListAsync(ct);
        var list = new List<RecoveryCaseDto>(rows.Count);
        foreach (var c in rows) list.Add(await ToDto(c, devices, customers, null, ct)); // ponytail: N+1 lookups; batch when case volume grows
        return TypedResults.Ok(list);
    }

    private static async Task<IReadOnlyList<RecoveryNoteDto>> NotesAsync(RdcDbContext db, Guid id, CancellationToken ct) =>
        await db.Set<RecoveryCaseNote>().AsNoTracking().Where(n => n.CaseId == id).OrderBy(n => n.CreatedAt)
            .Select(n => new RecoveryNoteDto(n.Id, n.AuthorId, n.Body, n.CreatedAt)).ToListAsync(ct);

    private static async Task<IResult> Detail(Guid id, RdcDbContext db, IDeviceRegistry devices, ICustomerDirectory customers, CancellationToken ct) =>
        await db.Set<RecoveryCase>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct) is { } c
            ? TypedResults.Ok(await ToDto(c, devices, customers, await NotesAsync(db, id, ct), ct))
            : Problems.Of(404, "case_not_found");

    private static async Task<IResult> Create(CreateRecoveryCaseRequest req, RdcDbContext db, IDeviceRegistry devices, ICustomerDirectory customers,
        IAuditLog audit, ActorContext actor, TimeProvider clock, CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        if (req.ErpCaseRef is { Length: > 100 }) return Problems.Of(400, "invalid_case_ref");
        var d = await devices.FindAsync(req.DeviceId, ct);
        if (d is null) return Problems.Of(404, "device_not_found");
        var contractId = req.ContractId ?? d.ActiveContractId;
        if (contractId is { } k && await customers.GetContractAsync(k, ct) is null) return Problems.Of(404, "contract_not_found");
        var c = new RecoveryCase
        {
            DeviceId = d.Id, ContractId = contractId, ErpCaseRef = req.ErpCaseRef?.Trim(), OpenedBy = actor.UserId!.Value, OwnerId = actor.UserId,
            CreatedAt = clock.GetUtcNow(),
        };
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Set<RecoveryCase>().Add(c);
        db.Set<RecoveryCaseNote>().Add(new RecoveryCaseNote { CaseId = c.Id, AuthorId = actor.UserId!.Value, Body = req.Reason.Trim(), CreatedAt = c.CreatedAt });
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("recovery_case.opened", "recovery_case", c.Id.ToString(), After: new JsonObject
        {
            ["device_id"] = d.Id.ToString(), ["contract_id"] = contractId?.ToString(), ["erp_case_ref"] = c.ErpCaseRef,
        }, Reason: req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Created($"/v1/recovery-cases/{c.Id}", await ToDto(c, devices, customers, await NotesAsync(db, c.Id, ct), ct));
    }

    private static async Task<IResult> Note(Guid id, RecoveryNoteRequest req, RdcDbContext db, IAuditLog audit, ActorContext actor, TimeProvider clock,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Body) || req.Body.Length > 4000) return Problems.Of(400, "invalid_note", "1–4000 characters.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var c = await db.Set<RecoveryCase>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (c is null) return Problems.Of(404, "case_not_found");
        if (c.Status == RecoveryStatus.Closed) return Problems.Of(409, "case_closed");
        var n = new RecoveryCaseNote { CaseId = id, AuthorId = actor.UserId!.Value, Body = req.Body.Trim(), CreatedAt = clock.GetUtcNow() };
        db.Set<RecoveryCaseNote>().Add(n);
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("recovery_case.note_added", "recovery_case", id.ToString(), After: new JsonObject { ["note_id"] = n.Id.ToString() }), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Created($"/v1/recovery-cases/{id}", new RecoveryNoteDto(n.Id, n.AuthorId, n.Body, n.CreatedAt));
    }

    private static async Task<IResult> Assign(Guid id, AssignRecoveryOwnerRequest req, RdcDbContext db, IDeviceRegistry devices, ICustomerDirectory customers,
        IAuditLog audit, CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var c = await db.Set<RecoveryCase>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (c is null) return Problems.Of(404, "case_not_found");
        if (c.Status == RecoveryStatus.Closed) return Problems.Of(409, "case_closed");
        var before = c.OwnerId;
        c.OwnerId = req.OwnerId; // ponytail: owner is not checked against the user directory (no port yet); the UI offers RDC users only
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("recovery_case.owner_changed", "recovery_case", id.ToString(),
            new JsonObject { ["owner_id"] = before?.ToString() }, new JsonObject { ["owner_id"] = req.OwnerId.ToString() }, req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(await ToDto(c, devices, customers, null, ct));
    }

    private static async Task<IResult> SetStatus(Guid id, RecoveryStatusRequest req, RdcDbContext db, IDeviceRegistry devices, ICustomerDirectory customers,
        IAuditLog audit, CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        if (!Enum.TryParse<RecoveryStatus>(Snake.ToPascal(req.Status ?? ""), out var to) || to == RecoveryStatus.Open)
            return Problems.Of(400, "invalid_status", "under_review | closed");
        if (to == RecoveryStatus.Closed && string.IsNullOrWhiteSpace(req.Disposition)) return Problems.Of(400, "disposition_required");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var c = await db.Set<RecoveryCase>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (c is null) return Problems.Of(404, "case_not_found");
        if (c.Status == RecoveryStatus.Closed) return Problems.Of(409, "case_closed");
        var before = Snake.ToSnake(c.Status.ToString());
        c.Status = to;
        if (to == RecoveryStatus.Closed) c.Disposition = req.Disposition!.Trim();
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("recovery_case.status_changed", "recovery_case", id.ToString(), new JsonObject { ["status"] = before },
            new JsonObject { ["status"] = Snake.ToSnake(to.ToString()), ["disposition"] = c.Disposition }, req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(await ToDto(c, devices, customers, null, ct));
    }
}
