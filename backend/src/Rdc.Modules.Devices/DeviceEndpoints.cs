using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Modules.Devices;

internal static class DeviceEndpoints
{
    /// <summary>QC "test notice OK": ok once the device signed an executed ack for a QC test notice sent after its current enrollment.</summary>
    private static string TestNotice(EnrollmentSummary? e, (string State, DateTimeOffset RequestedAt)? n) =>
        n is not { } q || e is null || q.RequestedAt < e.EnrolledAt ? "not_sent"
        : q.State == "executed" ? "ok"
        : q.State is "failed" or "expired" or "rejected" or "cancelled" ? "failed" : "pending";

    public static void Map(IEndpointRouteBuilder app)
    {
        LifecycleEndpoints.Map(app);
        UpdateEndpoints.Map(app);
        EscrowEndpoints.Map(app);
        FleetEndpoints.Map(app);
        var g = app.MapGroup("/v1/devices").WithTags("Devices");
        g.MapPost("", Register).Produces<DeviceListItemDto>(201).ProducesProblem(400).ProducesProblem(409)
            .RequirePermission(Permission.DeviceRegister).WithSummary("Register an asset before provisioning.");
        g.MapPatch("/{id:guid}", Update).Produces<DeviceListItemDto>().ProducesProblem(400).ProducesProblem(404)
            .RequirePermission(Permission.DeviceRegister);
        g.MapGet("", List).Produces<Page<DeviceListItemDto>>().RequirePermission(Permission.DeviceRead);
        g.MapGet("/{id:guid}", Detail).Produces<DeviceDetailDto>().ProducesProblem(404).RequirePermission(Permission.DeviceRead);
        g.MapGet("/{id:guid}/heartbeats", Heartbeats).Produces<IReadOnlyList<HeartbeatBucketDto>>().ProducesProblem(404).RequirePermission(Permission.DeviceRead)
            .WithSummary("Hourly received vs expected heartbeats (timeline).");
        g.MapPost("/{id:guid}/qc-signoff", QcSignOff).Produces<QcStatusDto>().ProducesProblem(409)
            .RequirePermission(Permission.QcSignOff).WithSummary("Technician sign-off after certificate and heartbeat checks pass.");

        g.MapPost("/{id:guid}/assignments", Assign).Produces<AssignmentDto>(201).ProducesProblem(404).ProducesProblem(409)
            .RequirePermission(Permission.LifecycleManage)
            .WithSummary("Dispatch: assign a QC-passed device to a rental contract (interim manual entry until the CRM sync).");
        app.MapGet("/v1/fleet/summary", FleetSummary).Produces<FleetSummaryDto>().RequirePermission(Permission.FleetRead).WithTags("Fleet");

        app.MapGet("/v1/qc/queue", QcQueue).Produces<IReadOnlyList<QcQueueItemDto>>().RequirePermission(Permission.QcSignOff)
            .WithTags("Devices").WithSummary("Provisioning queue: devices being provisioned, plus devices passed QC today.");
    }

    private static DeviceListItemDto ToItem(Device d) => new(d.Id, d.RentfoxxyAssetId, d.SerialNumber, d.Manufacturer, d.Model,
        Snake.ToSnake(d.LifecycleState.ToString()), Snake.ToSnake(d.Presence.ToString()), Snake.ToSnake(d.Health.ToString()),
        d.LastSeenAt, d.BusinessCritical, d.CurrentEnrollmentId != null, d.CreatedAt);

    internal static bool Blank(string? s, int max) => string.IsNullOrWhiteSpace(s) || s.Trim().Length > max;

    private static async Task<IResult> Register(RegisterDeviceRequest req, RdcDbContext db, IAuditLog audit, CancellationToken ct)
    {
        if (Blank(req.RentfoxxyAssetId, 64) || Blank(req.SerialNumber, 64) || Blank(req.Manufacturer, 100) || Blank(req.Model, 100))
            return Problems.Of(400, "invalid_device", "Asset ID, serial (≤64), manufacturer and model (≤100) are required.");
        var d = new Device
        {
            RentfoxxyAssetId = req.RentfoxxyAssetId.Trim(), SerialNumber = Device.NormaliseSerial(req.SerialNumber),
            Manufacturer = req.Manufacturer.Trim(), Model = req.Model.Trim(), BusinessCritical = req.BusinessCritical,
        };
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.Set<Device>().AnyAsync(x => x.RentfoxxyAssetId == d.RentfoxxyAssetId, ct))
            return Problems.Of(409, "asset_conflict", "This asset ID is already registered.");
        if (await db.Set<Device>().AnyAsync(x => x.SerialNumber == d.SerialNumber, ct))
            return Problems.Of(409, "serial_conflict", "This serial number is already registered to another asset.");
        db.Set<Device>().Add(d);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Problems.Of(409, "asset_conflict", "Asset ID or serial was registered concurrently.");
        }
        await audit.AppendAsync(new AuditEntry("device.registered", "device", d.Id.ToString(), After: new JsonObject
        {
            ["rentfoxxy_asset_id"] = d.RentfoxxyAssetId, ["serial_number"] = d.SerialNumber, ["manufacturer"] = d.Manufacturer,
            ["model"] = d.Model, ["business_critical"] = d.BusinessCritical,
        }, Reason: req.Reason), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Created($"/v1/devices/{d.Id}", ToItem(d));
    }

    private static async Task<IResult> Update(Guid id, UpdateDeviceRequest req, RdcDbContext db, IAuditLog audit, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Trim().Length < 10)
            return Problems.Of(400, "reason_required", "A reason of at least 10 characters is required.");
        if ((req.Manufacturer is not null && Blank(req.Manufacturer, 100)) || (req.Model is not null && Blank(req.Model, 100)))
            return Problems.Of(400, "invalid_device");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var d = await db.Set<Device>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (d is null) return Problems.Of(404, "device_not_found");
        var before = new JsonObject { ["manufacturer"] = d.Manufacturer, ["model"] = d.Model, ["business_critical"] = d.BusinessCritical };
        if (req.Manufacturer is not null) d.Manufacturer = req.Manufacturer.Trim();
        if (req.Model is not null) d.Model = req.Model.Trim();
        if (req.BusinessCritical is { } bc) d.BusinessCritical = bc;
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("device.updated", "device", id.ToString(), before,
            new JsonObject { ["manufacturer"] = d.Manufacturer, ["model"] = d.Model, ["business_critical"] = d.BusinessCritical }, req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(ToItem(d));
    }

    private static async Task<IResult> List(RdcDbContext db, CancellationToken ct,
        [FromQuery(Name = "presence")] string? presence = null,
        [FromQuery(Name = "lifecycle_state")] string? lifecycleState = null,
        [FromQuery(Name = "q")] string? q = null,
        [FromQuery(Name = "cursor")] Guid? cursor = null,
        [FromQuery(Name = "limit")] int limit = 50)
    {
        if (limit is < 1 or > 200) return Problems.Of(400, "invalid_limit", "limit must be 1..200");
        var query = db.Set<Device>().AsNoTracking();
        if (presence is not null)
        {
            if (!Enum.TryParse<Presence>(Snake.ToPascal(presence), out var p)) return Problems.Of(400, "invalid_presence");
            query = query.Where(d => d.Presence == p);
        }
        if (lifecycleState is not null)
        {
            if (!Enum.TryParse<LifecycleState>(Snake.ToPascal(lifecycleState), out var l)) return Problems.Of(400, "invalid_lifecycle_state");
            query = query.Where(d => d.LifecycleState == l);
        }
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim().ToUpperInvariant();
            var like = "%" + term + "%"; // ponytail: a typed % or _ only widens the match (still parameterised)
            query = query.Where(d => d.SerialNumber.StartsWith(term) || d.RentfoxxyAssetId.ToUpper().StartsWith(term)
                || EF.Functions.ILike(d.Manufacturer + " " + d.Model, like));
        }
        if (cursor is not null) query = query.Where(d => d.Id > cursor);
        var rows = await query.OrderBy(d => d.Id).Take(limit + 1).ToListAsync(ct);
        var items = rows.Take(limit).Select(ToItem).ToList();
        return TypedResults.Ok(new Page<DeviceListItemDto>(items, rows.Count > limit ? items[^1].Id.ToString() : null));
    }

    private static async Task<IResult> Detail(Guid id, RdcDbContext db, IDeviceIdentityService identities, ITelemetryQuery telemetry, ICommandQueue commands,
        ISecurityEvents security, ICustomerDirectory customers, IOptions<OsSupportOptions> os, TimeProvider clock, CancellationToken ct)
    {
        var d = await db.Set<Device>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (d is null) return Problems.Of(404, "device_not_found");
        var hw = d.HardwareRevisionId is null ? null : await db.Set<HardwareRevision>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == d.HardwareRevisionId, ct);
        var enrollment = (await identities.GetCurrentAsync([id], ct)).GetValueOrDefault(id);
        var hb = (await telemetry.LatestHeartbeatsAsync([id], ct)).GetValueOrDefault(id);
        var inv = await telemetry.LatestInventoryAsync(id, ct);
        var qc = Qc(d, enrollment, await commands.QcNoticesAsync([id], ct));

        return TypedResults.Ok(new DeviceDetailDto(d.Id, d.RentfoxxyAssetId, d.SerialNumber, d.Manufacturer, d.Model,
            hw is null ? null : new HardwareRevisionDto(hw.Id, hw.Manufacturer, hw.Model, hw.TpmVersion, hw.BiosVendor),
            Snake.ToSnake(d.LifecycleState.ToString()), Snake.ToSnake(d.Presence.ToString()), Snake.ToSnake(d.Health.ToString()),
            d.LastSeenAt, d.BusinessCritical, d.CreatedAt,
            enrollment is null ? null : new EnrollmentDto(enrollment.EnrollmentId, enrollment.Status, enrollment.KeyProtection,
                enrollment.CertThumbprint, enrollment.CertNotAfter, enrollment.AgentVersion, enrollment.EnrolledAt),
            hb is null ? null : new LatestHeartbeatDto(hb.ReceivedAt, hb.AgentVersion, hb.OsEdition, hb.OsBuild, hb.UptimeS, hb.Power,
                hb.BatteryPercent, hb.Network, hb.ServiceHealth, hb.PolicyVersionApplied, os.Value.IsSupported(hb.OsBuild)),
            inv?.Payload, inv?.CapturedAt, await security.CountOpenAsync(id, ct), qc, await AssignmentAsync(db, customers, id, ct), clock.GetUtcNow()));
    }

    private static async Task<AssignmentDto?> AssignmentAsync(RdcDbContext db, ICustomerDirectory customers, Guid deviceId, CancellationToken ct)
    {
        var a = await db.Set<Assignment>().AsNoTracking().FirstOrDefaultAsync(x => x.DeviceId == deviceId && x.Status == AssignmentStatus.Active, ct);
        if (a is null) return null;
        var t = await customers.GetContractAsync(a.ContractId, ct);
        return t is null ? null : new AssignmentDto(a.Id, t.ContractId, t.ErpContractId, t.Status, t.CustomerId, t.CustomerName, t.LockAllowed,
            t.NoticesAllowed, t.ManagementModel, a.DispatchedAt);
    }

    private static async Task<IResult> Assign(Guid id, AssignDeviceRequest req, RdcDbContext db, ICustomerDirectory customers, IAuditLog audit,
        ActorContext actor, TimeProvider clock, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Trim().Length < 10) return Problems.Of(400, "reason_required");
        var terms = await customers.GetContractAsync(req.ContractId, ct);
        if (terms is null) return Problems.Of(404, "contract_not_found");
        if (terms.Status != "active") return Problems.Of(409, "contract_not_active", $"Contract is {terms.Status}.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var d = await db.Set<Device>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (d is null) return Problems.Of(404, "device_not_found");
        if (d.LifecycleState != LifecycleState.QcPassed)
            return Problems.Of(409, "device_not_ready", $"Only QC-passed devices can be dispatched; device is {Snake.ToSnake(d.LifecycleState.ToString())}.");
        var a = new Assignment { DeviceId = id, ContractId = terms.ContractId, CustomerId = terms.CustomerId, DispatchedAt = clock.GetUtcNow() };
        db.Set<Assignment>().Add(a);
        d.LifecycleState = LifecycleState.Dispatched;
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("device.dispatched", "device", id.ToString(),
            new JsonObject { ["lifecycle_state"] = "qc_passed" },
            new JsonObject { ["lifecycle_state"] = "dispatched", ["contract_id"] = terms.ContractId.ToString(), ["customer_id"] = terms.CustomerId.ToString() },
            req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Created($"/v1/devices/{id}", new AssignmentDto(a.Id, terms.ContractId, terms.ErpContractId, terms.Status, terms.CustomerId,
            terms.CustomerName, terms.LockAllowed, terms.NoticesAllowed, terms.ManagementModel, a.DispatchedAt));
    }

    private static async Task<IResult> FleetSummary(RdcDbContext db, ISecurityEvents security, IPolicyQuery policies, ITelemetryQuery telemetry, ICustomerDirectory customers,
        ICommandQueue commands, IRecoveryQuery recovery, TimeProvider clock, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var byPresence = await db.Set<Device>().AsNoTracking().Where(d => d.LifecycleState != LifecycleState.Decommissioned)
            .GroupBy(d => d.Presence).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var enrolled = await db.Set<Device>().CountAsync(d => d.CurrentEnrollmentId != null && d.LifecycleState != LifecycleState.Decommissioned, ct);
        var dispatched = await db.Set<Device>().CountAsync(d => d.LifecycleState == LifecycleState.Dispatched, ct);
        var dispatchedEnrolled = await db.Set<Device>().CountAsync(d => d.LifecycleState == LifecycleState.Dispatched && d.CurrentEnrollmentId != null, ct);
        var epoch = await policies.CurrentEpochAsync(ct);
        var stats = await commands.StatsAsync(now.AddHours(-24), ct);
        static double? Pct(int n, int d) => d == 0 ? null : Math.Round(100.0 * n / d, 1);
        return TypedResults.Ok(new FleetSummaryDto(byPresence.Values.Sum(), enrolled, byPresence.GetValueOrDefault(Presence.Online),
            byPresence.GetValueOrDefault(Presence.Stale), byPresence.GetValueOrDefault(Presence.Offline), byPresence.GetValueOrDefault(Presence.NeverSeen),
            await security.CountOpenAsync(null, ct), epoch, epoch == 0 ? 0 : await telemetry.CountOnPolicyAsync(epoch, ct),
            await recovery.CountOpenAsync(ct), dispatched, dispatchedEnrolled, Pct(dispatchedEnrolled, dispatched), stats.Total, stats.Failed,
            Pct(stats.Failed, stats.Total), stats.ReceiptP50Seconds, stats.ReceiptP95Seconds, await customers.CountOpenOverdueAsync(ct), now));
    }

    private static QcStatusDto Qc(Device d, EnrollmentSummary? e, IReadOnlyDictionary<Guid, (string State, DateTimeOffset RequestedAt)> notices) => new(
        CertificateOk: e is not null && e.Status == "active",
        HeartbeatOk: e is not null && d.LastSeenAt >= e.EnrolledAt,
        TestNotice: TestNotice(e, notices.TryGetValue(d.Id, out var n) ? n : null), d.QcPassedAt, d.QcSignedOffBy);

    private static async Task<IResult> Heartbeats(Guid id, RdcDbContext db, ITelemetryQuery telemetry, IOptions<HeartbeatOptions> hb, TimeProvider clock,
        CancellationToken ct, [FromQuery(Name = "hours")] int hours = 24)
    {
        if (hours is < 1 or > 24 * 31) return Problems.Of(400, "invalid_hours", "hours must be 1..744");
        if (!await db.Set<Device>().AnyAsync(d => d.Id == id, ct)) return Problems.Of(404, "device_not_found");
        var now = clock.GetUtcNow();
        var to = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero).AddHours(1);
        var from = to.AddHours(-hours);
        var got = (await telemetry.HourlyBucketsAsync(id, from, to, ct)).ToDictionary(b => b.Hour, b => b.Received);
        var expected = 3600 / hb.Value.EffectiveIntervalSeconds;
        return TypedResults.Ok(Enumerable.Range(0, hours).Select(i => from.AddHours(i))
            .Select(h => new HeartbeatBucketDto(h, got.GetValueOrDefault(h), expected)).ToList());
    }

    private static async Task<IResult> QcSignOff(Guid id, QcSignOffRequest req, RdcDbContext db, IDeviceIdentityService identities,
        ICommandQueue commands, IAuditLog audit, IErpOutbound erp, ActorContext actor, TimeProvider clock, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Notes) || req.Notes.Trim().Length < 10)
            return Problems.Of(400, "reason_required", "QC notes of at least 10 characters are required.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var d = await db.Set<Device>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (d is null) return Problems.Of(404, "device_not_found");
        if (d.LifecycleState != LifecycleState.Provisioning)
            return Problems.Of(409, "device_not_provisioning", $"Device is {Snake.ToSnake(d.LifecycleState.ToString())}.");
        var qc = Qc(d, (await identities.GetCurrentAsync([id], ct)).GetValueOrDefault(id), await commands.QcNoticesAsync([id], ct));
        if (!qc.CertificateOk) return Problems.Of(409, "qc_certificate_missing", "The device has no active certificate yet.");
        if (!qc.HeartbeatOk) return Problems.Of(409, "qc_heartbeat_missing", "No heartbeat received since enrollment.");
        if (qc.TestNotice != "ok") return Problems.Of(409, "qc_test_notice_missing", $"The QC test notice is {qc.TestNotice}; send it and wait for the device's signed ack.");

        d.LifecycleState = LifecycleState.QcPassed;
        d.QcPassedAt = clock.GetUtcNow();
        d.QcSignedOffBy = actor.UserId;
        d.QcNotes = req.Notes.Trim();
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("device.qc_passed", "device", id.ToString(),
            After: new JsonObject { ["certificate_ok"] = true, ["heartbeat_ok"] = true, ["test_notice"] = "ok" },
            Reason: d.QcNotes), ct);
        await erp.EmitAsync("device.qc_passed", id, new JsonObject { ["asset_id"] = d.RentfoxxyAssetId, ["qc_passed_at"] = d.QcPassedAt }, ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(qc with { SignedOffAt = d.QcPassedAt, SignedOffBy = d.QcSignedOffBy });
    }

    private static async Task<IResult> QcQueue(RdcDbContext db, IDeviceIdentityService identities, ICommandQueue commands, TimeProvider clock, CancellationToken ct)
    {
        var startOfDay = new DateTimeOffset(clock.GetUtcNow().UtcDateTime.Date, TimeSpan.Zero);
        var rows = await db.Set<Device>().AsNoTracking()
            .Where(d => d.LifecycleState == LifecycleState.Provisioning || (d.LifecycleState == LifecycleState.QcPassed && d.QcPassedAt >= startOfDay))
            .OrderBy(d => d.Id).Take(500).ToListAsync(ct);
        var enrollments = await identities.GetCurrentAsync(rows.Select(r => r.Id).ToList(), ct);
        var notices = await commands.QcNoticesAsync(rows.Select(r => r.Id).ToList(), ct);
        return TypedResults.Ok(rows.Select(d =>
        {
            var e = enrollments.GetValueOrDefault(d.Id);
            var qc = Qc(d, e, notices);
            return new QcQueueItemDto(d.Id, d.RentfoxxyAssetId, d.SerialNumber, d.Model, Snake.ToSnake(d.LifecycleState.ToString()),
                qc.CertificateOk, qc.HeartbeatOk, qc.TestNotice, e?.KeyProtection, e?.EnrolledAt, d.LastSeenAt, d.QcPassedAt);
        }).ToList());
    }
}
