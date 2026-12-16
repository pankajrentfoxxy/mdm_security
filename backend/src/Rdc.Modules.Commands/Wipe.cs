using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.Configuration;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Modules.Commands;

/// <summary>
/// The legal authorisation record and the verification of one remote wipe (ADR-0026). Its id is the id of the wipe command. Like a
/// Vendor Lock, its state is derived, never stored twice. "Started" is the most a device can prove; only a person can verify a wipe.
/// </summary>
internal sealed class Wipe
{
    public Guid Id { get; set; }
    public Guid DeviceId { get; set; }
    public Guid? ContractId { get; set; }
    /// <summary>The enrollment that was told to wipe: a report from it long after the start means the wipe did not work.</summary>
    public Guid EnrollmentId { get; set; }
    /// <summary>Contract clause, police complaint number or the customer's written request. A reference, never the document.</summary>
    public required string LegalReference { get; set; }
    /// <summary>wipe_stolen only: why the 72 hours of Lost mode are skipped. Both approvers see it.</summary>
    public string? SafeguardOverride { get; set; }
    public Guid RequestedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? VerifiedAt { get; set; }
    public Guid? VerifiedBy { get; set; }
    /// <summary>technician_inspection | autopilot_setup_screen</summary>
    public string? VerificationMethod { get; set; }
    public string? EvidenceRef { get; set; }
}

internal sealed class WipeConfig : IEntityTypeConfiguration<Wipe>
{
    public void Configure(EntityTypeBuilder<Wipe> b)
    {
        b.ToTable("wipes", t =>
        {
            t.HasCheckConstraint("ck_wipes_legal_reference", "char_length(btrim(legal_reference)) >= 5");
            t.HasCheckConstraint("ck_wipes_verifier_not_requester", "verified_by IS NULL OR verified_by <> requested_by");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<Command>().WithOne().HasForeignKey<Wipe>(x => x.Id);
        b.HasIndex(x => new { x.DeviceId, x.CreatedAt });
    }
}

/// <summary>One laptop a Security Approver has allowed to be wiped, for a few days and for one enrollment only (ADR-0026). One row per device.</summary>
internal sealed class WipePermit
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid DeviceId { get; set; }
    public Guid EnrollmentId { get; set; }
    public Guid AllowedBy { get; set; }
    public DateTimeOffset AllowedAt { get; set; }
    /// <summary>Switching it off sets this to now.</summary>
    public DateTimeOffset ExpiresAt { get; set; }
}

internal sealed class WipePermitConfig : IEntityTypeConfiguration<WipePermit>
{
    public void Configure(EntityTypeBuilder<WipePermit> b)
    {
        b.ToTable("wipe_permits");
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasIndex(x => x.DeviceId).IsUnique();
    }
}

internal static class Wipes
{
    /// <summary>A forgotten switch must not stay on. Long enough for Lost mode's 72 hours plus the approvals.</summary>
    public static readonly TimeSpan PermitLasts = TimeSpan.FromDays(7);

    /// <summary>Named by the server operator, or "*" (only after legal sign-off).</summary>
    public static bool Listed(string? allowedSerials, string serial)
    {
        var allowed = (allowedSerials ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return allowed.Contains("*") || allowed.Contains(serial, StringComparer.OrdinalIgnoreCase);
    }

    public static async Task<WipePermit?> PermitAsync(RdcDbContext db, DeviceRef d, TimeProvider clock, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return await db.Set<WipePermit>().AsNoTracking().FirstOrDefaultAsync(p => p.DeviceId == d.Id && p.EnrollmentId == d.CurrentEnrollmentId && p.ExpiresAt > now, ct);
    }

    public const string Return = "wipe_return_sanitisation", Stolen = "wipe_stolen", CustomerRequested = "wipe_customer_requested";

    /// <summary>Customer data safeguard: Lost mode runs this long before a stolen laptop is erased, unless the approvers accept an override.</summary>
    public static readonly TimeSpan LostModeFirst = TimeSpan.FromHours(72);

    /// <summary>A laptop may report a few more times before Windows restarts into the reset. After this it should be silent.</summary>
    public static readonly TimeSpan SilentAfter = TimeSpan.FromHours(2);

    private static readonly CommandState[] InFlight = [CommandState.Requested, CommandState.PolicyChecked, CommandState.AwaitingApproval,
        CommandState.Approved, CommandState.Queued, CommandState.Delivered];

    public static bool IsType(string type) => type.StartsWith("wipe_", StringComparison.Ordinal);

    /// <summary>sent: the laptop accepted the order but sent no result, so it may or may not be erased.</summary>
    public static string State(Wipe w, Command c) =>
        w.VerifiedAt is not null ? "verified"
        : c.State == CommandState.Executed ? "started"
        : c.DeliveredAt is not null && (c.State is CommandState.Delivered or CommandState.Expired) ? "sent"
        : InFlight.Contains(c.State) ? "pending" : "not_applied";

    public static bool StillReporting(Wipe w, Command c, DeviceRef? d) =>
        c.State is CommandState.Executed or CommandState.Expired && d?.CurrentEnrollmentId == w.EnrollmentId && d.LastSeenAt > c.DeliveredAt + SilentAfter;

    public static WipeDto Dto(Wipe w, Command c, DeviceRef? d) => new(w.Id, c.Type, State(w, c), Snake.ToSnake(c.State.ToString()), c.Reason, w.LegalReference,
        w.SafeguardOverride, w.RequestedBy, w.CreatedAt, c.ExecutedAt, StillReporting(w, c, d), w.VerifiedAt, w.VerifiedBy, w.VerificationMethod, w.EvidenceRef);

    /// <summary>Shape of the request. The requester types the asset ID; a wrong one is refused before anything is recorded.</summary>
    public static (string Code, string Detail)? PayloadError(string type, CreateCommandRequest req, string assetId)
    {
        var p = req.Payload ?? [];
        string? Str(string n) => p[n] is JsonValue v && v.TryGetValue<string>(out var x) ? x.Trim() : null;
        if (req.Reason.Trim().Length < 20) return ("reason_required", "A wipe needs a reason of at least 20 characters.");
        if (p.Any(kv => kv.Key is not ("legal_reference" or "confirm_asset_id" or "safeguard_override")) || Str("legal_reference") is not { Length: >= 5 and <= 200 })
            return ("invalid_payload", $"{type} takes legal_reference (5–200 characters), confirm_asset_id and, for {Stolen} only, safeguard_override.");
        if (p.ContainsKey("safeguard_override") && (type != Stolen || Str("safeguard_override") is not { Length: >= 20 and <= 500 }))
            return ("invalid_payload", $"safeguard_override is a reason of 20–500 characters, for {Stolen} only.");
        return Str("confirm_asset_id") == assetId ? null : ("asset_id_mismatch", "The typed asset ID is not the asset ID of this device.");
    }

    /// <summary>The signed order. The laptop compares the serial number with its own before it does anything.</summary>
    public static JsonObject Payload(Guid id, string type, DeviceRef d, string vendor, string? support)
    {
        var o = new JsonObject { ["wipe_id"] = id.ToString(), ["serial_number"] = d.SerialNumber };
        if (type == Return) return o; // in the vendor's own hands: nobody to tell
        o["vendor_name"] = vendor;
        o["support_contact"] = string.IsNullOrWhiteSpace(support) ? "your device administrator" : support;
        o["notice"] = type == CustomerRequested
            ? $"{vendor} is erasing this laptop as you asked in writing. It starts in 5 minutes and cannot be undone. Save what you need now."
            : $"{vendor} is erasing this laptop because it was reported stolen.";
        o["warning_seconds"] = type == CustomerRequested ? 300 : 0;
        return o;
    }

    /// <summary>Runs at request, at the last approval, and once more when the laptop picks the order up.</summary>
    public static async Task<(string Code, string Detail)?> CheckAsync(RdcDbContext db, Command c, DeviceRef d, ContractTerms? terms, TenantInfo? tenant,
        string? allowedSerials, bool consolePermits, TimeProvider clock, CancellationToken ct)
    {
        // Off unless the operator lists the serial number, or (where the operator allows that) a Security Approver switched it on for this laptop.
        if (!Listed(allowedSerials, d.SerialNumber) && !(consolePermits && await PermitAsync(db, d, clock, ct) is not null))
            return ("wipe_not_enabled", "Remote wipe is not allowed for this laptop. A Security Approver can allow it on the device page.");
        if (tenant is not { IsActive: true } || !Plans.Includes(tenant.Plan, Plans.Recover)) return ("plan_does_not_include_recover", "Remote wipe needs the Recover plan.");
        if (d.CurrentEnrollmentId is null) return ("device_not_enrolled", "The device has no active enrollment.");
        var w = await db.Set<Wipe>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == c.Id, ct);
        if (w is not null && (w.ContractId != d.ActiveContractId || w.EnrollmentId != d.CurrentEnrollmentId))
            return ("device_changed_hands", "The device was returned, dispatched or enrolled again since this was requested.");
        if (await db.Set<Wipe>().Where(x => x.DeviceId == c.DeviceId && x.Id != c.Id)
                .Join(db.Set<Command>().Where(x => InFlight.Contains(x.State)), x => x.Id, x => x.Id, (x, _) => x.Id).AnyAsync(ct))
            return ("wipe_already_open", "This device already has a wipe that is waiting or on its way.");

        if (c.Type == Return)
            return d.LifecycleState is "in_stock" or "provisioning" or "qc_passed" or "returned" ? null
                : ("not_in_warehouse", "This purpose is only for a laptop that is back in your hands.");
        if (d.LifecycleState != "dispatched" || terms is null) return ("device_not_on_rental", "This purpose applies only to a device on an active rental.");
        if (!terms.ManagementDisclosed) return ("not_disclosed", "The contract must disclose management, including wipe, before it can be used.");
        if (d.BusinessCritical && !c.BusinessCriticalAcknowledged)
            return ("business_critical_ack_required", "The device is marked business-critical; acknowledge the impact to request a wipe.");
        if (c.Type != Stolen || w?.SafeguardOverride is not null) return null;
        var since = clock.GetUtcNow() - LostModeFirst;
        return await db.Set<LostMode>().AnyAsync(m => m.DeviceId == c.DeviceId && m.Category == "stolen" && m.EndedAt == null && m.AppliedAt <= since, ct)
            ? null : ("lost_mode_first", "Lost mode (stolen) must have been on for 72 hours, or both approvers must accept a written override.");
    }
}

internal static class WipeEndpoints
{
    private static readonly string[] Methods = ["technician_inspection", "autopilot_setup_screen"];

    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/v1/devices/{id:guid}/wipes").WithTags("Remote wipe");
        g.MapGet("", List).Produces<List<WipeDto>>().ProducesProblem(404).RequirePermission(Permission.DeviceRead)
            .WithSummary("Remote wipes of a device, newest first. started is not proof: only verified is.");
        g.MapPost("/{wipeId:guid}/verify", Verify).Produces<WipeDto>().ProducesProblem(400).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409)
            .RequirePermission(Permission.DecommissionVerify).RequireStepUp()
            .WithSummary("Record independent evidence that the laptop was erased. Not by the requester.");

        var p = app.MapGroup("/v1/devices/{id:guid}/wipe-permit").WithTags("Remote wipe");
        p.MapGet("", Permit).Produces<WipePermitDto>().ProducesProblem(404).RequirePermission(Permission.DeviceRead)
            .WithSummary("Whether this laptop may be wiped at all. Every wipe still needs its request and two approvers.");
        p.MapPut("", SetPermit).Produces<WipePermitDto>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(409)
            .RequirePermission(Permission.WipePermit).RequireStepUp()
            .WithSummary("Allow wipe for one laptop for 7 days, or stop allowing it. Stopping also stops a wipe that the laptop has not picked up yet.");
    }

    private static bool ConsolePermits(IConfiguration config) => config.GetValue("Wipe:ConsolePermits", false);

    private static async Task<WipePermitDto> PermitDtoAsync(RdcDbContext db, DeviceRef d, IConfiguration config, TimeProvider clock, CancellationToken ct)
    {
        var console = ConsolePermits(config);
        var listed = Wipes.Listed(config["Wipe:AllowedSerials"], d.SerialNumber);
        var p = console ? await Wipes.PermitAsync(db, d, clock, ct) : null;
        return new(listed || p is not null, listed, console, p?.AllowedBy, p?.AllowedAt, p?.ExpiresAt);
    }

    private static async Task<IResult> Permit(Guid id, RdcDbContext db, IDeviceRegistry devices, IConfiguration config, TimeProvider clock, CancellationToken ct) =>
        await devices.FindAsync(id, ct) is { } d ? TypedResults.Ok(await PermitDtoAsync(db, d, config, clock, ct)) : Problems.Of(404, "device_not_found");

    private static async Task<IResult> SetPermit(Guid id, SetWipePermitRequest req, RdcDbContext db, IDeviceRegistry devices, IAuditLog audit, ActorContext actor,
        IConfiguration config, TimeProvider clock, CancellationToken ct)
    {
        if (req.Reason?.Trim() is not { Length: >= 10 and <= 500 } reason) return Problems.Of(400, "reason_required", "Give a reason of 10–500 characters.");
        if (await devices.FindAsync(id, ct) is not { } d) return Problems.Of(404, "device_not_found");
        if (req.Allowed)
        {
            if (!ConsolePermits(config)) return Problems.Of(409, "wipe_permits_disabled", "On this server only the operator can allow a wipe.");
            if (req.ConfirmAssetId?.Trim() != d.AssetId) return Problems.Of(400, "asset_id_mismatch", "The typed asset ID is not the asset ID of this device.");
            if (d.CurrentEnrollmentId is null) return Problems.Of(409, "device_not_enrolled", "The device has no active enrollment.");
        }
        var now = clock.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtext({"wipe_permit:" + id}))", ct); // one row per device, also for two clicks at once
        var p = await db.Set<WipePermit>().FirstOrDefaultAsync(x => x.DeviceId == id, ct);
        if (req.Allowed)
        {
            if (p is null) db.Set<WipePermit>().Add(p = new WipePermit { DeviceId = id });
            (p.EnrollmentId, p.AllowedBy, p.AllowedAt, p.ExpiresAt) = (d.CurrentEnrollmentId!.Value, actor.UserId!.Value, now, now + Wipes.PermitLasts);
        }
        else if (p is not null && p.ExpiresAt > now) p.ExpiresAt = now;
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry(req.Allowed ? "wipe.allowed" : "wipe.disallowed", "device", id.ToString(),
            After: new JsonObject { ["expires_at"] = p?.ExpiresAt.ToString("O") }, Reason: reason), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(await PermitDtoAsync(db, d, config, clock, ct));
    }

    private static async Task<IResult> List(Guid id, RdcDbContext db, IDeviceRegistry devices, CancellationToken ct)
    {
        if (await devices.FindAsync(id, ct) is not { } d) return Problems.Of(404, "device_not_found");
        var rows = await db.Set<Wipe>().AsNoTracking().Where(w => w.DeviceId == id)
            .Join(db.Set<Command>(), w => w.Id, c => c.Id, (w, c) => new { w, c }).OrderByDescending(x => x.w.CreatedAt).ToListAsync(ct);
        return TypedResults.Ok(rows.Select(x => Wipes.Dto(x.w, x.c, d)).ToList());
    }

    private static async Task<IResult> Verify(Guid id, Guid wipeId, VerifyWipeRequest req, RdcDbContext db, IDeviceRegistry devices, IAuditLog audit,
        ActorContext actor, TimeProvider clock, CancellationToken ct)
    {
        if (!Methods.Contains(req.Method)) return Problems.Of(400, "invalid_method", $"method: {string.Join('|', Methods)}.");
        if (req.EvidenceRef?.Trim() is not { Length: >= 5 and <= 200 } evidence) return Problems.Of(400, "evidence_required", "Give an evidence reference of 5–200 characters.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var w = await db.Set<Wipe>().FromSql($"SELECT * FROM wipes WHERE id = {wipeId} AND device_id = {id} FOR UPDATE").FirstOrDefaultAsync(ct);
        if (w is null) return Problems.Of(404, "wipe_not_found");
        if (w.RequestedBy == actor.UserId) return Problems.Of(403, "same_person", "The requester of a wipe cannot verify it.");
        var c = await db.Set<Command>().AsNoTracking().FirstAsync(x => x.Id == wipeId, ct);
        var d = await devices.FindAsync(id, ct);
        if (Wipes.State(w, c) is not ("started" or "sent") and var state) return Problems.Of(409, "not_verifiable", $"The wipe is {state}.");
        if (Wipes.StillReporting(w, c, d)) return Problems.Of(409, "device_still_reporting", "The laptop kept reporting after the wipe started, so it was not erased.");
        w.VerifiedAt = clock.GetUtcNow();
        w.VerifiedBy = actor.UserId;
        w.VerificationMethod = req.Method;
        w.EvidenceRef = evidence;
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("wipe.verified", "device", id.ToString(),
            After: new JsonObject { ["wipe_id"] = wipeId.ToString(), ["method"] = req.Method, ["evidence_ref"] = evidence }), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(Wipes.Dto(w, c, d));
    }
}
