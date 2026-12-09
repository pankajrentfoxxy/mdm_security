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

namespace Rdc.Modules.Devices;

/// <summary>
/// Return → reimage → re-enroll (token → provisioning → QC), and decommission with an independent verifier (prompt S20, ADR-0021).
/// Every step needs a reason and is audited. Decommission and reimage revoke the certificate and cancel open commands.
/// </summary>
internal static class LifecycleEndpoints
{
    private static readonly HashSet<string> Methods = ["nist_clear", "nist_purge", "crypto_erase", "physical_destruction", "devicesure_certified_wipe"];
    private static readonly LifecycleState[] InWarehouse =
        [LifecycleState.InStock, LifecycleState.Provisioning, LifecycleState.QcPassed, LifecycleState.Returned, LifecycleState.Reimaging];

    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/v1/devices/{id:guid}").WithTags("Devices");
        g.MapPost("/return", Return).Produces<DeviceDetailRef>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(409)
            .RequirePermission(Permission.LifecycleManage).WithSummary("Record a dispatched device as back in the warehouse (tenants without an ERP feed).");
        g.MapPost("/reimage", Reimage).Produces<DeviceDetailRef>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(409)
            .RequirePermission(Permission.LifecycleManage)
            .WithSummary("Start a reimage: revokes the certificate and cancels open commands. Re-enroll afterwards with a new token.");
        g.MapGet("/decommission", Current).Produces<DecommissionDto>().ProducesProblem(404).RequirePermission(Permission.DeviceRead);
        g.MapPost("/decommission", RequestDecommission).Produces<DecommissionDto>(201).ProducesProblem(400).ProducesProblem(404).ProducesProblem(409)
            .RequirePermission(Permission.DecommissionRequest).WithSummary("Record sanitisation and ask for independent verification.");
        g.MapPost("/decommission/verify", Verify).Produces<DecommissionDto>().ProducesProblem(400).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409)
            .RequirePermission(Permission.DecommissionVerify).RequireStepUp()
            .WithSummary("A different person verifies (or sends back) the decommission. Approval revokes the certificate for good.");
    }

    private static bool BadReason(string? r) => string.IsNullOrWhiteSpace(r) || r.Trim().Length < 10;

    private static async Task<IResult> Return(Guid id, LifecycleActionRequest req, RdcDbContext db, IAuditLog audit, ActorContext actor, TimeProvider clock,
        CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var d = await db.Set<Device>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (d is null) return Problems.Of(404, "device_not_found");
        if (d.LifecycleState != LifecycleState.Dispatched) return Problems.Of(409, "not_dispatched", $"Device is {Snake.ToSnake(d.LifecycleState.ToString())}.");
        var now = clock.GetUtcNow();
        var a = await db.Set<Assignment>().FirstOrDefaultAsync(x => x.DeviceId == id && x.Status == AssignmentStatus.Active, ct);
        if (a is not null)
        {
            a.Status = AssignmentStatus.Closed;
            a.ReturnedAt = now;
            a.ClosedBy = actor.Id;
        }
        d.LifecycleState = LifecycleState.Returned;
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("device.returned", "device", id.ToString(), new JsonObject { ["lifecycle_state"] = "dispatched" },
            new JsonObject { ["lifecycle_state"] = "returned", ["assignment_id"] = a?.Id.ToString() }, req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(new DeviceDetailRef(id, "returned"));
    }

    private static async Task<IResult> Reimage(Guid id, LifecycleActionRequest req, RdcDbContext db, IDeviceIdentityService identities,
        ICommandQueue commands, IAuditLog audit, CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var d = await db.Set<Device>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (d is null) return Problems.Of(404, "device_not_found");
        if (d.LifecycleState is not (LifecycleState.Returned or LifecycleState.InStock or LifecycleState.Provisioning or LifecycleState.QcPassed))
            return Problems.Of(409, "not_in_warehouse", $"Device is {Snake.ToSnake(d.LifecycleState.ToString())}. Return it first.");
        var before = Snake.ToSnake(d.LifecycleState.ToString());
        var revoked = await identities.RevokeAsync(id, "reimage", ct);
        var cancelled = await commands.CancelOpenAsync(id, "device reimage started", ct);
        d.LifecycleState = LifecycleState.Reimaging;
        d.CurrentEnrollmentId = null;
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("device.reimage_started", "device", id.ToString(), new JsonObject { ["lifecycle_state"] = before },
            new JsonObject { ["lifecycle_state"] = "reimaging", ["revoked_enrollment_id"] = revoked?.ToString(), ["cancelled_commands"] = cancelled },
            req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(new DeviceDetailRef(id, "reimaging"));
    }

    private static async Task<IResult> Current(Guid id, RdcDbContext db, CancellationToken ct)
    {
        var r = await db.Set<DecommissionRecord>().AsNoTracking().Where(x => x.DeviceId == id).OrderByDescending(x => x.RequestedAt).FirstOrDefaultAsync(ct);
        return r is null ? Problems.Of(404, "no_decommission") : TypedResults.Ok(Dto(r));
    }

    private static async Task<IResult> RequestDecommission(Guid id, RequestDecommissionRequest req, RdcDbContext db, IAuditLog audit, ActorContext actor,
        TimeProvider clock, CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        if (!Methods.Contains(req.SanitisationMethod ?? ""))
            return Problems.Of(400, "invalid_sanitisation_method", "Use nist_clear, nist_purge, crypto_erase, physical_destruction or devicesure_certified_wipe.");
        if (req.SanitisationEvidenceRef is { Length: > 200 }) return Problems.Of(400, "invalid_evidence_ref");
        if (actor.UserId is not { } me) return Problems.Of(403, "forbidden");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var d = await db.Set<Device>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (d is null) return Problems.Of(404, "device_not_found");
        if (!InWarehouse.Contains(d.LifecycleState))
            return Problems.Of(409, "not_in_warehouse", $"Device is {Snake.ToSnake(d.LifecycleState.ToString())}. Only a device in the warehouse can be decommissioned.");
        if (await db.Set<DecommissionRecord>().AnyAsync(x => x.DeviceId == id && x.Status == "pending", ct))
            return Problems.Of(409, "decommission_pending", "A decommission is already waiting for verification.");
        var r = new DecommissionRecord
        {
            DeviceId = id, Reason = req.Reason.Trim(), SanitisationMethod = req.SanitisationMethod!, SanitisationEvidenceRef = req.SanitisationEvidenceRef?.Trim(),
            PerformedBy = me, RequestedAt = clock.GetUtcNow(),
        };
        db.Set<DecommissionRecord>().Add(r);
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("device.decommission_requested", "device", id.ToString(), After: new JsonObject
        {
            ["decommission_id"] = r.Id.ToString(), ["sanitisation_method"] = r.SanitisationMethod, ["evidence_ref"] = r.SanitisationEvidenceRef,
        }, Reason: r.Reason), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Created($"/v1/devices/{id}/decommission", Dto(r));
    }

    private static async Task<IResult> Verify(Guid id, VerifyDecommissionRequest req, RdcDbContext db, IDeviceIdentityService identities,
        ICommandQueue commands, IAuditLog audit, IErpOutbound erp, ActorContext actor, TimeProvider clock, CancellationToken ct)
    {
        if (BadReason(req.Note)) return Problems.Of(400, "note_required", "Say what you checked (at least 10 characters).");
        if (actor.UserId is not { } me) return Problems.Of(403, "forbidden");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var d = await db.Set<Device>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (d is null) return Problems.Of(404, "device_not_found");
        var r = await db.Set<DecommissionRecord>().FirstOrDefaultAsync(x => x.DeviceId == id && x.Status == "pending", ct);
        if (r is null) return Problems.Of(409, "no_pending_decommission");
        if (r.PerformedBy == me) return Problems.Of(403, "same_person", "The person who did the sanitisation cannot verify it.");
        var now = clock.GetUtcNow();
        r.VerifiedBy = me;
        r.VerifierNote = req.Note.Trim();
        Guid? revoked = null;
        var cancelled = 0;
        if (req.Approve)
        {
            r.Status = "completed";
            r.CompletedAt = now;
            revoked = await identities.RevokeAsync(id, "decommissioned", ct);
            r.CertificateRevokedAt = now;
            cancelled = await commands.CancelOpenAsync(id, "device decommissioned", ct);
            d.LifecycleState = LifecycleState.Decommissioned;
            d.CurrentEnrollmentId = null;
        }
        else
        {
            r.Status = "rejected";
        }
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry(req.Approve ? "device.decommissioned" : "device.decommission_rejected", "device", id.ToString(),
            new JsonObject { ["decommission_id"] = r.Id.ToString(), ["performed_by"] = r.PerformedBy.ToString() },
            new JsonObject { ["status"] = r.Status, ["revoked_enrollment_id"] = revoked?.ToString(), ["cancelled_commands"] = cancelled }, r.VerifierNote), ct);
        if (req.Approve)
            await erp.EmitAsync("device.decommissioned", id, new JsonObject
            {
                ["asset_id"] = d.RentfoxxyAssetId, ["decommissioned_at"] = now, ["sanitisation_method"] = r.SanitisationMethod,
            }, ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(Dto(r));
    }

    private static DecommissionDto Dto(DecommissionRecord r) => new(r.Id, r.DeviceId, r.Status, r.Reason, r.SanitisationMethod, r.SanitisationEvidenceRef,
        r.PerformedBy, r.RequestedAt, r.VerifiedBy, r.CompletedAt, r.VerifierNote, r.CertificateRevokedAt);
}
