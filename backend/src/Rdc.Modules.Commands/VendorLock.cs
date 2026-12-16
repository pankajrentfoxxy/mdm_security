using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.Configuration;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Crypto;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Modules.Commands;

/// <summary>
/// One Vendor Lock event (ADR-0022). Its id is the id of the vendor_lock command, so the signed envelope, the unlock codes and the
/// agent's reports all name the same lock. State is derived from the command plus <see cref="EndedAt"/>, never stored twice.
/// </summary>
internal sealed class VendorLock
{
    public Guid Id { get; set; }
    public Guid DeviceId { get; set; }
    public required string ReasonCategory { get; set; }
    public string? EvidenceRef { get; set; }
    public Guid RequestedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>When the agent reported restricted mode (signed vendor_lock_applied event or the command result).</summary>
    public DateTimeOffset? AppliedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    /// <summary>permanent_code | recovery_code | online_unlock</summary>
    public string? EndedBy { get; set; }
    /// <summary>Next unlock-code counter to issue (codes are single use; the agent accepts only counters above its last used one).</summary>
    public int NextCounter { get; set; } = 1;
}

internal sealed class UnlockCode
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid DeviceId { get; set; }
    /// <summary>Null for a technician recovery code.</summary>
    public Guid? LockId { get; set; }
    /// <summary>permanent | temporary | recovery</summary>
    public required string Kind { get; set; }
    public int Counter { get; set; }
    public int ValidHours { get; set; }
    public Guid IssuedBy { get; set; }
    public required string Reason { get; set; }
    public DateTimeOffset IssuedAt { get; set; }
    /// <summary>Reported by the agent (signed unlock_code_used). The code itself is never stored.</summary>
    public DateTimeOffset? UsedAt { get; set; }
}

/// <summary>Platform, append-only: each row is a signed kill-switch statement. The latest one is served to every agent.</summary>
internal sealed class LockKillSwitch : IPlatformEntity, IAppendOnly
{
    public int Seq { get; set; }
    public bool Active { get; set; }
    public required string Reason { get; set; }
    public Guid SetBy { get; set; }
    public DateTimeOffset SetAt { get; set; }
    public required string Statement { get; set; }
}

internal sealed class VendorLockConfig : IEntityTypeConfiguration<VendorLock>
{
    public void Configure(EntityTypeBuilder<VendorLock> b)
    {
        b.ToTable("vendor_locks", t => t.HasCheckConstraint("ck_vendor_locks_category",
            "reason_category IN ('non_payment','non_return','lost','stolen','contract_breach','other')"));
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasOne<Command>().WithOne().HasForeignKey<VendorLock>(x => x.Id);
        b.HasIndex(x => new { x.DeviceId, x.CreatedAt });
    }
}

internal sealed class UnlockCodeConfig : IEntityTypeConfiguration<UnlockCode>
{
    public void Configure(EntityTypeBuilder<UnlockCode> b)
    {
        b.ToTable("unlock_codes", t => t.HasCheckConstraint("ck_unlock_codes_kind", "kind IN ('permanent','temporary','recovery')"));
        b.HasIndex(x => new { x.DeviceId, x.LockId, x.Kind, x.Counter }).IsUnique();
    }
}

internal sealed class LockKillSwitchConfig : IEntityTypeConfiguration<LockKillSwitch>
{
    public void Configure(EntityTypeBuilder<LockKillSwitch> b)
    {
        b.ToTable("lock_kill_switch");
        b.HasKey(x => x.Seq);
        b.Property(x => x.Seq).ValueGeneratedNever();
        b.Property(x => x.Statement).HasColumnType("jsonb");
    }
}

internal static class VendorLocks
{
    public static readonly HashSet<string> Categories = ["non_payment", "non_return", "lost", "stolen", "contract_breach", "other"];

    /// <summary>Prompt default: a payment or return notice delivered at least this long before a lock, except for lost and stolen devices.</summary>
    public static readonly TimeSpan NoticePeriod = TimeSpan.FromHours(72);

    public const int MinReason = 20;

    public static string State(VendorLock l, CommandState command) =>
        l.EndedAt is not null ? "unlocked"
        : command == CommandState.Executed || l.AppliedAt is not null ? "active"
        : command is CommandState.Failed or CommandState.Expired or CommandState.Rejected or CommandState.Cancelled ? "not_applied"
        : "pending";

    /// <summary>What the lock tile shows. Vendor first (brand rule): the customer's relationship is with the vendor.</summary>
    public static JsonObject Display(string vendor, string? support, string assetId, string category) => new()
    {
        ["vendor_name"] = vendor,
        ["device_ref"] = assetId,
        ["support_contact"] = support ?? "",
        ["reason_category"] = category,
        ["instructions"] = category switch
        {
            "non_payment" => "This laptop is restricted because a payment is overdue. Contact the vendor to pay or to dispute, then enter the unlock code they give you.",
            "non_return" => "This laptop is restricted because it was due back to the vendor. Contact the vendor to arrange the return or to dispute.",
            "lost" or "stolen" => "This laptop was reported missing. If you found it, please contact the vendor.",
            _ => "This laptop is restricted by its owner. Contact the vendor to resolve this or to dispute it.",
        },
    };

    /// <summary>Lock checks on top of the generic ones (prompt "Request and approval flow" step 3). Runs at request and at approval.</summary>
    public static async Task<(string Code, string Detail)?> CheckAsync(RdcDbContext db, Command c, DeviceRef d, ContractTerms terms, TenantInfo? tenant,
        TimeProvider clock, CancellationToken ct)
    {
        if (tenant is null || !Plans.Includes(tenant.Plan, Plans.Protect))
            return ("plan_does_not_include_protect", "Vendor Lock needs the Protect plan.");
        if (c.Type == "set_checkin_deadline")
            return terms.ManagementDisclosed ? null : ("not_disclosed", "The contract must disclose management before a check-in deadline is set.");
        if (c.Type == "vendor_unlock")
        {
            var lockId = JsonNode.Parse(c.Payload)!["lock_id"]!.GetValue<Guid>();
            var l = await db.Set<VendorLock>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == lockId && x.DeviceId == c.DeviceId, ct);
            return l is null ? ("lock_not_found", "No such lock on this device.") : l.EndedAt is not null ? ("lock_already_ended", "The lock has already ended.") : null;
        }
        // vendor_lock
        var category = JsonNode.Parse(c.Payload)!["reason_category"]!.GetValue<string>();
        CommandState[] open = [CommandState.Requested, CommandState.PolicyChecked, CommandState.AwaitingApproval, CommandState.Approved,
            CommandState.Queued, CommandState.Delivered];
        var other = await db.Set<VendorLock>().AsNoTracking().Where(l => l.DeviceId == c.DeviceId && l.Id != c.Id && l.EndedAt == null)
            .Join(db.Set<Command>(), l => l.Id, x => x.Id, (l, x) => new { l.AppliedAt, x.State }).ToListAsync(ct);
        if (other.Any(o => o.AppliedAt is not null || o.State == CommandState.Executed || open.Contains(o.State)))
            return ("lock_already_open", "This device already has a lock that is pending or active.");
        if (category is not ("lost" or "stolen"))
        {
            var before = clock.GetUtcNow() - NoticePeriod;
            // A real notice (payment or administrative template), shown on the device, not the QC test notice.
            var noticed = await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (SELECT 1 FROM commands WHERE tenant_id = {db.CurrentTenant} AND device_id = {c.DeviceId} AND type = 'show_notice'
                  AND state = 'executed' AND executed_at <= {before} AND payload->>'category' IN ('payment','administrative')) AS "Value"
                """).SingleAsync(ct);
            if (!noticed) return ("notice_period_not_met", "Send a payment or return notice and wait 72 hours after it was shown (lost and stolen are exempt).");
        }
        return null;
    }

    public static async Task<byte[]> DeviceKeyAsync(IKms kms, Guid tenantId, Guid deviceId, CancellationToken ct) =>
        await kms.DeriveAsync(KeyRef.Tenant(KeyPurpose.UnlockRoot, tenantId), UnlockCodes.DeviceKeyInfo(deviceId), UnlockCodes.KeyLength, ct);

    public static async Task EndAsync(RdcDbContext db, IAuditLog audit, Guid lockId, string by, DateTimeOffset at, CancellationToken ct)
    {
        var l = await db.Set<VendorLock>().FirstOrDefaultAsync(x => x.Id == lockId, ct);
        if (l is null || l.EndedAt is not null) return;
        l.EndedAt = at;
        l.EndedBy = by;
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("vendor_lock.ended", "device", l.DeviceId.ToString(),
            After: new JsonObject { ["lock_id"] = lockId.ToString(), ["ended_by"] = by }), ct);
    }

    /// <summary>
    /// Signed agent events about a lock (reason "kind:permanent;counter:3"). Only validly signed events from the device reach here.
    /// The caller owns the transaction.
    /// </summary>
    public static async Task OnAgentEventAsync(RdcDbContext db, IAuditLog audit, Guid deviceId, string type, Guid? lockId, string? reason,
        DateTimeOffset at, CancellationToken ct)
    {
        var f = (reason ?? "").Split(';').Select(p => p.Split(':', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
        switch (type)
        {
            case "vendor_lock_applied" when lockId is { } id:
                var l = await db.Set<VendorLock>().FirstOrDefaultAsync(x => x.Id == id && x.DeviceId == deviceId, ct);
                if (l is { AppliedAt: null }) { l.AppliedAt = at; await db.SaveChangesAsync(ct); }
                break;
            case "unlock_code_used" when f.TryGetValue("kind", out var kind) && int.TryParse(f.GetValueOrDefault("counter"), CultureInfo.InvariantCulture, out var counter):
                var codeLock = kind == "recovery" ? null : lockId;
                var code = await db.Set<UnlockCode>().FirstOrDefaultAsync(x => x.DeviceId == deviceId && x.LockId == codeLock && x.Kind == kind && x.Counter == counter, ct);
                if (code is { UsedAt: null }) { code.UsedAt = at; await db.SaveChangesAsync(ct); }
                if (kind == "permanent" && lockId is { } pl) await EndAsync(db, audit, pl, "permanent_code", at, ct);
                if (kind == "recovery")
                    foreach (var open in await db.Set<VendorLock>().Where(x => x.DeviceId == deviceId && x.EndedAt == null).Select(x => x.Id).ToListAsync(ct))
                        await EndAsync(db, audit, open, "recovery_code", at, ct);
                break;
        }
    }
}

internal static class VendorLockEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/v1/devices/{id:guid}").WithTags("Vendor Lock");
        g.MapGet("/locks", List).Produces<List<VendorLockDto>>().ProducesProblem(404).RequirePermission(Permission.DeviceRead);
        g.MapPost("/locks/{lockId:guid}/unlock-codes", IssueCode).Produces<UnlockCodeIssuedDto>(201).ProducesProblem(400).ProducesProblem(404).ProducesProblem(409)
            .RequirePermission(Permission.UnlockCodeIssue).RequireStepUp()
            .WithSummary("Issue a permanent or temporary (1–72 h) unlock code. Shown once; only its counter is stored. The agent verifies it offline.");
        g.MapPost("/recovery-codes", IssueRecovery).Produces<UnlockCodeIssuedDto>(201).ProducesProblem(400).ProducesProblem(404)
            .RequirePermission(Permission.RecoveryCodeIssue).RequireStepUp()
            .WithSummary("Issue a technician recovery code: ends any restriction on this device (vendor lock or check-in deadline).");

        var p = app.MapGroup("/v1/platform/lock-kill-switch").WithTags("Platform");
        p.MapGet("", Current).Produces<LockKillSwitchDto>().RequirePermission(Permission.PlatformLockKillSwitch);
        p.MapPost("", Set).Produces<LockKillSwitchDto>().ProducesProblem(400).RequirePermission(Permission.PlatformLockKillSwitch).RequireStepUp()
            .WithSummary("Signed fleet-wide kill switch. Active: every agent drops the sign-in filter and stops enforcing restriction until it is lifted.");
    }

    private static UnlockCodeDto CodeDto(UnlockCode c) => new(c.Id, c.Kind, c.Counter, c.ValidHours == 0 ? null : c.ValidHours, c.IssuedBy, c.Reason, c.IssuedAt, c.UsedAt);

    private static async Task<IResult> List(Guid id, RdcDbContext db, IDeviceRegistry devices, CancellationToken ct)
    {
        if (await devices.FindAsync(id, ct) is null) return Problems.Of(404, "device_not_found");
        var rows = await db.Set<VendorLock>().AsNoTracking().Where(l => l.DeviceId == id)
            .Join(db.Set<Command>(), l => l.Id, c => c.Id, (l, c) => new { l, c.State, c.Reason }).OrderByDescending(x => x.l.CreatedAt).ToListAsync(ct);
        var codes = await db.Set<UnlockCode>().AsNoTracking().Where(c => c.DeviceId == id).OrderBy(c => c.IssuedAt).ToListAsync(ct);
        return TypedResults.Ok(rows.Select(x => new VendorLockDto(x.l.Id, x.l.ReasonCategory, x.Reason, x.l.EvidenceRef, VendorLocks.State(x.l, x.State),
            Snake.ToSnake(x.State.ToString()), x.l.RequestedBy, x.l.CreatedAt, x.l.AppliedAt, x.l.EndedAt, x.l.EndedBy,
            codes.Where(c => c.LockId == x.l.Id).Select(CodeDto).ToList())).ToList());
    }

    private static async Task<IResult> IssueCode(Guid id, Guid lockId, IssueUnlockCodeRequest req, RdcDbContext db, IKms kms, IAuditLog audit,
        ActorContext actor, TenantContext tenant, TimeProvider clock, CancellationToken ct)
    {
        if ((req.Reason?.Trim().Length ?? 0) < 10) return Problems.Of(400, "reason_required", "Give a reason of at least 10 characters.");
        if (req.Kind is not ("permanent" or "temporary")) return Problems.Of(400, "invalid_kind", "kind: permanent|temporary.");
        var hours = req.Kind == "temporary" ? req.ValidHours ?? 0 : 0;
        if (req.Kind == "temporary" && hours is < 1 or > UnlockCodes.MaxTemporaryHours) return Problems.Of(400, "invalid_valid_hours", "valid_hours: 1–72.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var l = await db.Set<VendorLock>().FromSql($"SELECT * FROM vendor_locks WHERE id = {lockId} AND device_id = {id} FOR UPDATE").FirstOrDefaultAsync(ct);
        if (l is null) return Problems.Of(404, "lock_not_found");
        if (l.EndedAt is not null) return Problems.Of(409, "lock_already_ended");
        var unused = await db.Set<UnlockCode>().CountAsync(c => c.LockId == lockId && c.UsedAt == null, ct);
        if (unused >= UnlockCodes.CounterWindow)
            return Problems.Of(409, "too_many_unused_codes", $"{unused} codes for this lock are unused; the device accepts at most {UnlockCodes.CounterWindow} ahead.");
        var kind = req.Kind == "permanent" ? UnlockCodes.Kind.Permanent : UnlockCodes.Kind.Temporary;
        var counter = l.NextCounter++;
        var code = UnlockCodes.Generate(await VendorLocks.DeviceKeyAsync(kms, tenant.Required, id, ct), kind, lockId, counter, hours);
        var row = new UnlockCode
        {
            DeviceId = id, LockId = lockId, Kind = req.Kind, Counter = counter, ValidHours = hours, IssuedBy = actor.UserId!.Value,
            Reason = req.Reason!.Trim(), IssuedAt = clock.GetUtcNow(),
        };
        db.Set<UnlockCode>().Add(row);
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("vendor_lock.unlock_code_issued", "device", id.ToString(),
            After: new JsonObject { ["lock_id"] = lockId.ToString(), ["kind"] = req.Kind, ["counter"] = counter, ["valid_hours"] = hours }, Reason: row.Reason), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Created($"/v1/devices/{id}/locks", new UnlockCodeIssuedDto(UnlockCodes.Display(code), CodeDto(row)));
    }

    private static async Task<IResult> IssueRecovery(Guid id, IssueRecoveryCodeRequest req, RdcDbContext db, IDeviceRegistry devices, IKms kms, IAuditLog audit,
        ActorContext actor, TenantContext tenant, TimeProvider clock, CancellationToken ct)
    {
        if ((req.Reason?.Trim().Length ?? 0) < 10) return Problems.Of(400, "reason_required", "Give a reason of at least 10 characters.");
        if (await devices.FindAsync(id, ct) is null) return Problems.Of(404, "device_not_found");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtext({"recovery:" + id}))", ct);
        var counter = (await db.Set<UnlockCode>().Where(c => c.DeviceId == id && c.Kind == "recovery").MaxAsync(c => (int?)c.Counter, ct) ?? 0) + 1;
        var code = UnlockCodes.Generate(await VendorLocks.DeviceKeyAsync(kms, tenant.Required, id, ct), UnlockCodes.Kind.Recovery, null, counter);
        var row = new UnlockCode { DeviceId = id, Kind = "recovery", Counter = counter, IssuedBy = actor.UserId!.Value, Reason = req.Reason!.Trim(), IssuedAt = clock.GetUtcNow() };
        db.Set<UnlockCode>().Add(row);
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("vendor_lock.recovery_code_issued", "device", id.ToString(), After: new JsonObject { ["counter"] = counter },
            Reason: row.Reason), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Created($"/v1/devices/{id}/locks", new UnlockCodeIssuedDto(UnlockCodes.Display(code), CodeDto(row)));
    }

    private static LockKillSwitchDto Dto(LockKillSwitch? k) => k is null ? new(0, false, null, null, null) : new(k.Seq, k.Active, k.Reason, k.SetBy, k.SetAt);

    private static async Task<IResult> Current(RdcDbContext db, CancellationToken ct) =>
        TypedResults.Ok(Dto(await db.Set<LockKillSwitch>().AsNoTracking().OrderByDescending(k => k.Seq).FirstOrDefaultAsync(ct)));

    private static async Task<IResult> Set(SetLockKillSwitchRequest req, RdcDbContext db, IKms kms, IAuditLog audit, ActorContext actor, TimeProvider clock,
        CancellationToken ct)
    {
        if ((req.Reason?.Trim().Length ?? 0) < 10) return Problems.Of(400, "reason_required");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtext('lock_kill_switch'))", ct); // append-only: no UPDATE grant to LOCK with
        var seq = (await db.Set<LockKillSwitch>().MaxAsync(k => (int?)k.Seq, ct) ?? 0) + 1;
        var now = clock.GetUtcNow();
        var body = new JsonObject
        {
            ["kind"] = "lock_kill_switch", ["seq"] = seq, ["active"] = req.Active, ["issued_at"] = CommandMachine.Wire(now),
            ["key_id"] = kms.KeyId(KeyPurpose.UpdateSigning),
        };
        body["signature"] = Convert.ToBase64String(await kms.SignAsync(KeyPurpose.UpdateSigning, Encoding.UTF8.GetBytes(Jcs.Canonicalize(body.ToJsonString())), ct));
        var row = new LockKillSwitch { Seq = seq, Active = req.Active, Reason = req.Reason!.Trim(), SetBy = actor.UserId!.Value, SetAt = now, Statement = body.ToJsonString() };
        db.Set<LockKillSwitch>().Add(row);
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry(req.Active ? "platform.lock_kill_switch_on" : "platform.lock_kill_switch_off", "platform", null,
            After: new JsonObject { ["seq"] = seq }, Reason: row.Reason), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(Dto(row));
    }
}

/// <summary>Scoped helper so the command endpoints can run the lock checks without threading five more dependencies.</summary>
internal sealed class LockPolicy(RdcDbContext db, ITenants tenants, TenantContext tenant, IAuditLog audit, TimeProvider clock,
    IConfiguration config)
{
    public IAuditLog Audit => audit;

    internal async Task<(string Code, string Detail)?> CheckLostModeAsync(Command c, DeviceRef d, ContractTerms? terms, CancellationToken ct) =>
        await LostModes.CheckAsync(db, c, d, terms, await TenantAsync(ct), ct);

    internal async Task<(string Code, string Detail)?> CheckWipeAsync(Command c, DeviceRef d, ContractTerms? terms, CancellationToken ct) =>
        await Wipes.CheckAsync(db, c, d, terms, await TenantAsync(ct), config["Wipe:AllowedSerials"],
            config.GetValue("Wipe:ConsolePermits", false), clock, ct);

    public Task<TenantInfo?> TenantAsync(CancellationToken ct) => tenants.GetAsync(tenant.Required, ct);

    internal async Task<(string Code, string Detail)?> CheckAsync(Command c, DeviceRef d, ContractTerms terms, CancellationToken ct) =>
        await VendorLocks.CheckAsync(db, c, d, terms, await TenantAsync(ct), clock, ct);
}

/// <summary>The latest signed kill-switch statement, served in every heartbeat response.</summary>
internal sealed class LockControl(RdcDbContext db) : ILockControl
{
    public async Task<JsonObject?> CurrentStatementAsync(CancellationToken ct = default) =>
        await db.Set<LockKillSwitch>().AsNoTracking().OrderByDescending(k => k.Seq).Select(k => k.Statement).FirstOrDefaultAsync(ct) is { } s
            ? JsonNode.Parse(s)!.AsObject() : null;
}
