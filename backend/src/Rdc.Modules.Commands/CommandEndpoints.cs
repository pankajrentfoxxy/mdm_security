using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Messaging;
using Rdc.Platform.Security;

namespace Rdc.Modules.Commands;

internal static class CommandEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/devices/{id:guid}/commands", Request).WithTags("Commands")
            .Produces<CommandDto>(201).ProducesProblem(400).ProducesProblem(403).ProducesProblem(404).ProducesProblem(422).ProducesProblem(501)
            .RequirePermission(Permission.CommandRequestRoutine)
            .WithSummary("Request a command. Runs the policy check synchronously and never executes anything itself. " +
                         "A policy refusal is recorded as REJECTED and answered with 422 policy_denied.");
        var g = app.MapGroup("/v1/commands").WithTags("Commands");
        g.MapGet("", List).Produces<Page<CommandDto>>().RequirePermission(Permission.CommandRead);
        g.MapGet("/{id:guid}", Detail).Produces<CommandDetailDto>().ProducesProblem(404).RequirePermission(Permission.CommandRead);
        g.MapPost("/{id:guid}/approvals", Approve).Produces<CommandDto>().ProducesProblem(403).ProducesProblem(409)
            .RequirePermission(Permission.CommandApprove).RequireStepUp()
            .WithSummary("Approve or reject. The approver must not be the requester (403 self_approval); one decision per approver (409 duplicate_approval).");
        g.MapPost("/{id:guid}/cancel", Cancel).Produces<CommandDto>().ProducesProblem(403).ProducesProblem(409)
            .RequirePermission(Permission.CommandRead)
            .WithSummary("Withdraw a command not yet delivered. Requester, or anyone who may approve commands.");
        app.MapPost("/v1/devices/{id:guid}/qc/test-notice", QcTestNotice).WithTags("Devices")
            .Produces<CommandDto>(201).ProducesProblem(404).ProducesProblem(422).RequirePermission(Permission.QcSignOff)
            .WithSummary("QC check: send the fixed test notice to a device that is not yet dispatched.");
    }

    internal static CommandDto ToDto(Command c) => new(c.Id, c.CorrelationId, c.DeviceId, c.Type, Snake.ToSnake(c.Sensitivity.ToString()),
        Snake.ToSnake(c.State.ToString()), c.Reason, c.RequestedBy, Catalogue.ApprovalsRequired(c.Sensitivity),
        c.PolicyVersion, c.KeyId, c.CreatedAt, c.ExpiresAt, c.QueuedAt, c.DeliveredAt, c.ExecutedAt, c.ResultCode, c.ResultDetail);

    private static readonly string[] InWarehouse = ["in_stock", "provisioning", "qc_passed"];

    /// <summary>The policy check (spec "Command pipeline"). Runs at request and again at approval: flags may change in between.</summary>
    private static async Task<(string Code, string Detail)?> PolicyCheckAsync(Command c, IDeviceRegistry devices, ICustomerDirectory customers,
        IPolicyQuery policies, INotices notices, LockPolicy lockPolicy, CancellationToken ct)
    {
        var d = await devices.FindAsync(c.DeviceId, ct);
        if (d is null) return ("device_not_found", "Unknown device.");
        if (Wipes.IsType(c.Type)) return await lockPolicy.CheckWipeAsync(c, d, d.ActiveContractId is { } wk ? await customers.GetContractAsync(wk, ct) : null, ct);
        if (d.CurrentEnrollmentId is null) return ("device_not_enrolled", "The device has no active enrollment.");
        if (d.LifecycleState is "decommissioned" or "returned" or "reimaging") return ("device_not_active", $"Device is {d.LifecycleState}.");
        if (LostModes.IsType(c.Type))
            return await lockPolicy.CheckLostModeAsync(c, d, d.ActiveContractId is { } k ? await customers.GetContractAsync(k, ct) : null, ct);
        if (c.Type is not ("session_lock" or "show_notice" or "vendor_lock" or "vendor_unlock" or "set_checkin_deadline")) return null;

        if (c.Type == "show_notice" && JsonNode.Parse(c.Payload)!["category"]!.GetValue<string>() == "qc_test")
            return InWarehouse.Contains(d.LifecycleState) ? null : ("not_in_warehouse", "The QC test notice is only for devices not yet dispatched.");

        if (d.LifecycleState != "dispatched" || d.ActiveContractId is null)
            return ("device_not_on_rental", $"{Label(c.Type)} applies only to a device on an active rental.");
        var terms = await customers.GetContractAsync(d.ActiveContractId.Value, ct);
        if (terms is null || terms.Status != "active") return ("contract_not_active", "The rental contract is not active.");

        if (c.Type == "show_notice")
        {
            if (!terms.NoticesAllowed) return ("notices_not_allowed", $"Notices are not allowed for {terms.CustomerName} (customer/contract flag).");
            var payload = JsonNode.Parse(c.Payload)!;
            var (current, error) = await notices.RenderAsync(payload["template_id"]!.GetValue<Guid>(), Context(d, terms), ct);
            if (current is null) return (error!, "The notice template is not published.");
            if (current.TemplateVersion != payload["template_version"]!.GetValue<int>())
                return ("template_changed", "A newer version of the template was published; request the notice again.");
            return null;
        }

        if (!terms.LockAllowed) return ("lock_not_allowed", $"Lock is not allowed for {terms.CustomerName} (customer/contract flag).");
        var policy = await policies.EffectiveAsync(c.DeviceId, terms.CustomerId, ct);
        if (!policy.LockAllowed) return ("lock_disabled_by_policy", "A published policy disables lock for this device.");
        if (c.Type is "session_lock" or "vendor_lock" && d.BusinessCritical && !c.BusinessCriticalAcknowledged)
            return ("business_critical_ack_required", "The device is marked business-critical; acknowledge the impact to request a lock.");
        return c.Type is "session_lock" ? null : await lockPolicy.CheckAsync(c, d, terms, ct);
    }

    private static string Label(string type) => type switch { "show_notice" => "A notice", "set_checkin_deadline" => "A check-in deadline", _ => "Lock" };

    private static NoticeContext Context(DeviceRef d, ContractTerms? t) => new(d.AssetId, t?.CustomerName, t?.ErpContractId, t?.SupportContact);

    /// <summary>Signed payload of show_notice: only server-rendered, approved text (spec "notices show only approved text").</summary>
    private static string NoticePayload(RenderedNotice n, string? vendorName) => new JsonObject
    {
        ["vendor_name"] = vendorName, // shown as the sender on the device (ADR-0023); never typed by the requester
        ["template_id"] = n.TemplateId?.ToString(), ["template_version"] = n.TemplateVersion, ["category"] = n.Category,
        ["text"] = n.Text, ["support_contact"] = n.SupportContact,
    }.ToJsonString();

    /// <summary>S21: this many sensitive or destructive requests by one person within an hour raise a critical mass_action alert.</summary>
    internal const int MassActionThreshold = 10;

    private static async Task<IResult> Request(Guid id, CreateCommandRequest req, RdcDbContext db, ActorContext actor, CommandMachine machine,
        IDeviceRegistry devices, ICustomerDirectory customers, IPolicyQuery policies, INotices notices, IOutbox outbox, ISecurityEvents security,
        LockPolicy lockPolicy, TimeProvider clock, CancellationToken ct)
    {
        var result = await RequestCoreAsync(id, req, db, actor, machine, devices, customers, policies, notices, outbox, lockPolicy, clock, ct);
        if (actor.UserId is { } user)
        {
            var since = clock.GetUtcNow().AddHours(-1);
            var n = await db.Set<Command>().CountAsync(c => c.RequestedBy == user && c.Sensitivity != Sensitivity.Standard && c.CreatedAt >= since, ct);
            if (n >= MassActionThreshold)
                await security.RaiseOnceAsync("mass_action", null, new JsonObject
                {
                    ["actor_id"] = user.ToString(), ["sensitive_requests_last_hour"] = n, ["threshold"] = MassActionThreshold,
                }, $"mass_action:{user}", TimeSpan.FromHours(1), ct);
        }
        return result;
    }

    private static async Task<IResult> RequestCoreAsync(Guid id, CreateCommandRequest req, RdcDbContext db, ActorContext actor, CommandMachine machine,
        IDeviceRegistry devices, ICustomerDirectory customers, IPolicyQuery policies, INotices notices, IOutbox outbox, LockPolicy lockPolicy, TimeProvider clock,
        CancellationToken ct)
    {
        var type = req.Type?.Trim() ?? "";
        if (!Catalogue.Types.TryGetValue(type, out var spec)) return Problems.Of(400, "unknown_command_type", $"Known types: {string.Join(", ", Catalogue.Types.Keys)}.");
        if (string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Trim().Length < 10) return Problems.Of(400, "reason_required", "Give a reason of at least 10 characters.");
        Guid? templateId = null;
        if (type == "show_notice")
        {
            // The requester picks an approved template; they can never supply the text.
            if (req.Payload is not { Count: 1 } p || !Guid.TryParse(p["template_id"]?.GetValue<string>(), out var tid))
                return Problems.Of(400, "invalid_payload", "show_notice takes exactly {\"template_id\": \"<uuid>\"}.");
            templateId = tid;
        }
        else if (type is "vendor_lock" or "vendor_unlock" or "set_checkin_deadline")
        {
            if (LockPayloadError(type, req) is { } bad) return Problems.Of(400, bad.Code, bad.Detail);
        }
        else if (type == "lost_mode_on")
        {
            if (req.Payload is not { Count: 1 } p || p["category"] is not JsonValue v || !v.TryGetValue<string>(out var category) || category is not ("lost" or "stolen"))
                return Problems.Of(400, "invalid_payload", "lost_mode_on takes exactly {\"category\": \"lost\" | \"stolen\"}.");
        }
        else if (!Wipes.IsType(type) && req.Payload is { Count: > 0 }) return Problems.Of(400, "invalid_payload", $"{type} takes no payload.");
        var expiresIn = req.ExpiresInSeconds is { } secs ? TimeSpan.FromSeconds(secs) : spec.DefaultExpiry;
        if (expiresIn < TimeSpan.FromMinutes(5) || expiresIn > spec.MaxExpiry)
            return Problems.Of(400, "invalid_expiry", $"expires_in_seconds must be 300–{(int)spec.MaxExpiry.TotalSeconds}.");
        // No punitive automation: only a signed-in human can request a command; ERP and system actors never can.
        if (actor.Type != ActorType.User || actor.UserId is null) return Problems.Of(403, "automation_not_allowed", "Commands are requested by people only.");
        if (!Rbac.Allows(actor.Roles, spec.RequestPermission)) return Problems.Of(403, "forbidden", $"Your role cannot request {type}.");
        var device = await devices.FindAsync(id, ct);
        if (device is null) return Problems.Of(404, "device_not_found");

        if (Wipes.IsType(type) && Wipes.PayloadError(type, req, device.AssetId) is { } wrong) return Problems.Of(400, wrong.Code, wrong.Detail);

        RenderedNotice? notice = null;
        var sensitivity = spec.Sensitivity;
        if (templateId is { } t)
        {
            var terms = device.ActiveContractId is { } k ? await customers.GetContractAsync(k, ct) : null;
            (notice, var error) = await notices.RenderAsync(t, Context(device, terms), ct);
            if (notice is null) return Problems.Of(422, "policy_denied", $"{error}: only published (approved) templates can be sent.");
            if (notice.Category == "payment") sensitivity = Sensitivity.Sensitive;
        }
        Guid? commandId = null;
        string? payload = null;
        if (type is "vendor_lock")
        {
            // The lock tile text is built here, from the tenant and contract, never from the requester (like notices).
            commandId = Guid.CreateVersion7();
            var terms = device.ActiveContractId is { } k ? await customers.GetContractAsync(k, ct) : null;
            var vendor = await lockPolicy.TenantAsync(ct);
            var category = req.Payload!["reason_category"]!.GetValue<string>();
            payload = new JsonObject
            {
                ["lock_id"] = commandId.Value.ToString(), ["reason_category"] = category,
                ["display"] = VendorLocks.Display(vendor?.DisplayName ?? "Your vendor", terms?.SupportContact ?? vendor?.SupportContact, device.AssetId, category),
            }.ToJsonString();
        }
        else if (type == "lost_mode_on")
        {
            commandId = Guid.CreateVersion7();
            var terms = device.ActiveContractId is { } k ? await customers.GetContractAsync(k, ct) : null;
            var vendor = await lockPolicy.TenantAsync(ct);
            payload = LostModes.Payload(commandId.Value, req.Payload!["category"]!.GetValue<string>(), vendor?.DisplayName ?? "its owner",
                terms?.SupportContact ?? vendor?.SupportContact).ToJsonString();
        }
        else if (Wipes.IsType(type))
        {
            commandId = Guid.CreateVersion7();
            var terms = device.ActiveContractId is { } k ? await customers.GetContractAsync(k, ct) : null;
            var vendor = await lockPolicy.TenantAsync(ct);
            payload = Wipes.Payload(commandId.Value, type, device, vendor?.DisplayName ?? "Its owner", terms?.SupportContact ?? vendor?.SupportContact).ToJsonString();
        }
        else if (LostModes.IsType(type)) // lost_mode_off, locate_now: the server names the Lost mode concerned
            payload = new JsonObject { ["lost_mode_id"] = (await LostModes.OpenAsync(db, id, null, ct))?.Mode.Id.ToString() }.ToJsonString();
        else if (type is "vendor_unlock" or "set_checkin_deadline") payload = req.Payload!.ToJsonString();
        return await CreateAsync(db, actor, machine, devices, customers, policies, notices, outbox, lockPolicy, clock, ct, id, type, req.Reason.Trim(), sensitivity,
            expiresIn, req.BusinessCriticalAcknowledged, notice, payload, commandId,
            type == "vendor_lock" ? req.Payload!["evidence_ref"]?.GetValue<string>() : null,
            Wipes.IsType(type) ? new Wipe
            {
                Id = commandId!.Value, DeviceId = id, ContractId = device.ActiveContractId, EnrollmentId = device.CurrentEnrollmentId ?? Guid.Empty,
                LegalReference = req.Payload!["legal_reference"]!.GetValue<string>().Trim(),
                SafeguardOverride = req.Payload["safeguard_override"]?.GetValue<string>().Trim(),
            } : null);
    }

    private static (string Code, string Detail)? LockPayloadError(string type, CreateCommandRequest req)
    {
        var p = req.Payload ?? [];
        string? Str(string n) => p[n] is JsonValue v && v.TryGetValue<string>(out var x) ? x : null;
        switch (type)
        {
            case "vendor_lock":
                if (req.Reason.Trim().Length < VendorLocks.MinReason) return ("reason_required", "A Vendor Lock needs a reason of at least 20 characters.");
                if (Str("reason_category") is not { } cat || !VendorLocks.Categories.Contains(cat))
                    return ("invalid_payload", "vendor_lock takes {\"reason_category\": non_payment|non_return|lost|stolen|contract_breach|other, \"evidence_ref\"?: string}.");
                if (p.Any(kv => kv.Key is not ("reason_category" or "evidence_ref")) || (p["evidence_ref"] is { } e && (Str("evidence_ref")?.Length ?? 999) > 200))
                    return ("invalid_payload", "vendor_lock takes only reason_category and an optional evidence_ref (≤ 200 characters).");
                return null;
            case "vendor_unlock":
                return p.Count == 1 && Guid.TryParse(Str("lock_id"), out _) ? null : ("invalid_payload", "vendor_unlock takes exactly {\"lock_id\": \"<uuid>\"}.");
            default: // set_checkin_deadline
                if (p.Count != 1 || !p.ContainsKey("checkin_deadline_days")) return ("invalid_payload", "set_checkin_deadline takes {\"checkin_deadline_days\": 7–60 | null}.");
                if (p["checkin_deadline_days"] is null) return null;
                return p["checkin_deadline_days"] is JsonValue d && d.TryGetValue<int>(out var days) && days is >= 7 and <= 60
                    ? null : ("invalid_payload", "checkin_deadline_days must be 7–60, or null to remove the deadline.");
        }
    }

    /// <summary>QC "test notice OK": a fixed notice to a device still in RentFoxxy's hands. Operations runs it as part of QC.</summary>
    private static async Task<IResult> QcTestNotice(Guid id, RdcDbContext db, ActorContext actor, CommandMachine machine, IDeviceRegistry devices,
        ICustomerDirectory customers, IPolicyQuery policies, INotices notices, IOutbox outbox, LockPolicy lockPolicy, TimeProvider clock, CancellationToken ct)
    {
        if (actor.Type != ActorType.User || actor.UserId is null) return Problems.Of(403, "automation_not_allowed");
        var device = await devices.FindAsync(id, ct);
        if (device is null) return Problems.Of(404, "device_not_found");
        return await CreateAsync(db, actor, machine, devices, customers, policies, notices, outbox, lockPolicy, clock, ct, id, "show_notice",
            "QC test notice during provisioning", Sensitivity.Standard, TimeSpan.FromHours(1), false, notices.QcTestNotice(Context(device, null)));
    }

    private static async Task<IResult> CreateAsync(RdcDbContext db, ActorContext actor, CommandMachine machine, IDeviceRegistry devices,
        ICustomerDirectory customers, IPolicyQuery policies, INotices notices, IOutbox outbox, LockPolicy lockPolicy, TimeProvider clock, CancellationToken ct,
        Guid deviceId, string type, string reason, Sensitivity sensitivity, TimeSpan expiresIn, bool businessCriticalAck, RenderedNotice? notice,
        string? payload = null, Guid? commandId = null, string? evidenceRef = null, Wipe? wipe = null)
    {
        var now = clock.GetUtcNow();
        var c = new Command
        {
            Id = commandId ?? Guid.CreateVersion7(),
            CorrelationId = actor.CorrelationId, DeviceId = deviceId, Type = type, Payload = payload ?? (notice is null ? "{}" : NoticePayload(notice, (await lockPolicy.TenantAsync(ct))?.DisplayName)), Reason = reason,
            RequestedBy = actor.UserId!.Value, Sensitivity = sensitivity, Nonce = CommandMachine.NewNonce(), CreatedAt = now,
            ExpiresAt = DateTimeOffset.FromUnixTimeSeconds((now + expiresIn).ToUnixTimeSeconds()), // whole seconds: the signed wire format
            BusinessCriticalAcknowledged = businessCriticalAck,
        };
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await machine.StartAsync(c, ct);
        if (notice is not null) await notices.RecordAsync(c.Id, notice, ct);
        if (wipe is not null) // the legal record is kept also when the request is refused
        {
            (wipe.RequestedBy, wipe.CreatedAt) = (c.RequestedBy, now);
            db.Set<Wipe>().Add(wipe);
            await db.SaveChangesAsync(ct);
        }
        if (await PolicyCheckAsync(c, devices, customers, policies, notices, lockPolicy, ct) is { } denied)
        {
            await machine.RejectAsync(c, denied.Code, denied.Detail, ct);
            await tx.CommitAsync(ct);
            return Problems.Of(422, "policy_denied", $"{denied.Code}: {denied.Detail} (recorded as rejected command {c.Id})");
        }
        await machine.MoveAsync(c, CommandState.PolicyChecked, null, ct);
        // Only a request that passed the policy check becomes a lock (rejections stay visible as rejected commands).
        if (type == "vendor_lock")
        {
            var p = JsonNode.Parse(c.Payload)!;
            db.Set<VendorLock>().Add(new VendorLock
            {
                Id = c.Id, DeviceId = deviceId, ReasonCategory = p["reason_category"]!.GetValue<string>(), RequestedBy = c.RequestedBy, CreatedAt = now,
                EvidenceRef = evidenceRef,
            });
            await db.SaveChangesAsync(ct);
        }
        else if (type == "lost_mode_on")
        {
            if (await LostModes.OpenAsync(db, deviceId, null, ct) is { } stale) await LostModes.EndAsync(db, lockPolicy.Audit, stale.Mode, "no_longer_permitted", now, ct);
            db.Set<LostMode>().Add(new LostMode
            {
                ContractId = (await devices.FindAsync(deviceId, ct))?.ActiveContractId,
                Id = c.Id, DeviceId = deviceId, Category = JsonNode.Parse(c.Payload)!["category"]!.GetValue<string>(), RequestedBy = c.RequestedBy, CreatedAt = now,
            });
            await db.SaveChangesAsync(ct);
        }
        else if (type == "lost_mode_off" && await LostModes.OpenAsync(db, deviceId, null, ct) is { } open)
        {
            // Acceptance stops now. A Lost mode still waiting for approval or delivery is withdrawn instead of being sent and then ended.
            await LostModes.EndAsync(db, lockPolicy.Audit, open.Mode, "console", now, ct);
            if (open.Command is CommandState.AwaitingApproval or CommandState.Approved or CommandState.Queued
                && await LockAsync(db, open.Mode.Id, ct) is { State: CommandState.AwaitingApproval or CommandState.Approved or CommandState.Queued } on)
                await machine.MoveAsync(on, CommandState.Cancelled, "lost mode turned off before it reached the device", ct);
            // The laptop was found: an erase that has not left yet must not catch up with it.
            foreach (var w in await db.Set<Command>().Where(x => x.DeviceId == deviceId && x.Type == Wipes.Stolen).Select(x => x.Id).ToListAsync(ct))
                if (await LockAsync(db, w, ct) is { State: CommandState.AwaitingApproval or CommandState.Approved or CommandState.Queued } erase)
                    await machine.MoveAsync(erase, CommandState.Cancelled, "lost mode was turned off", ct);
        }
        if (Catalogue.ApprovalsRequired(c.Sensitivity) > 0)
            await machine.MoveAsync(c, CommandState.AwaitingApproval, null, ct);
        else
        {
            await machine.MoveAsync(c, CommandState.Approved, "standard command: no approval required", ct);
            await machine.SignAndQueueAsync(c, ct);
        }
        await tx.CommitAsync(ct);
        outbox.Nudge();
        return TypedResults.Created($"/v1/commands/{c.Id}", ToDto(c));
    }

    private static async Task<IResult> List(RdcDbContext db, IDeviceRegistry devices, Guid? deviceId, string? state, string? cursor, int? limit, CancellationToken ct)
    {
        var q = db.Set<Command>().AsNoTracking();
        if (deviceId is { } d) q = q.Where(c => c.DeviceId == d);
        if (!string.IsNullOrEmpty(state))
        {
            if (!Enum.TryParse<CommandState>(Snake.ToPascal(state), out var s)) return Problems.Of(400, "invalid_state");
            q = q.Where(c => c.State == s);
        }
        if (!string.IsNullOrEmpty(cursor))
        {
            if (!Guid.TryParse(cursor, out var after)) return Problems.Of(400, "invalid_cursor");
            q = q.Where(c => c.Id.CompareTo(after) < 0); // UUIDv7: newest first
        }
        var n = Math.Clamp(limit ?? 50, 1, 200);
        var rows = await q.OrderByDescending(c => c.Id).Take(n + 1).ToListAsync(ct);
        var page = rows.Take(n).ToList();
        var names = await devices.AssetIdsAsync(page.Select(c => c.DeviceId).Distinct().ToList(), ct);
        return TypedResults.Ok(new Page<CommandDto>(page.Select(c => ToDto(c) with { DeviceAssetId = names.GetValueOrDefault(c.DeviceId) }).ToList(),
            rows.Count > n ? rows[n - 1].Id.ToString() : null));
    }

    private static async Task<IResult> Detail(Guid id, RdcDbContext db, IDeviceRegistry devices, IApprovalStore approvals, INotices notices, CancellationToken ct)
    {
        var c = await db.Set<Command>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (c is null) return Problems.Of(404, "command_not_found");
        var d = await devices.FindAsync(c.DeviceId, ct);
        var transitions = await db.Set<CommandTransition>().AsNoTracking().Where(t => t.CommandId == id).OrderBy(t => t.At).ThenBy(t => t.Id).ToListAsync(ct);
        static string? S(CommandState? s) => s is null ? null : Snake.ToSnake(s.Value.ToString());
        return TypedResults.Ok(new CommandDetailDto(ToDto(c), d?.Presence ?? "never_seen", d?.LastSeenAt, d?.AssetId ?? "",
            transitions.Select(t => new CommandTransitionDto(S(t.FromState), S(t.ToState)!, Snake.ToSnake(t.ActorType.ToString()), t.ActorId, t.Reason, t.At)).ToList(),
            (await approvals.ListAsync(id, ct)).Select(a => new ApprovalDto(a.ApproverId, a.Approved ? "approved" : "rejected", a.Comment, a.StepUpAuthAt, a.DecidedAt)).ToList(),
            c.Receipt is null ? null : JsonNode.Parse(c.Receipt)!.AsObject(), c.Result is null ? null : JsonNode.Parse(c.Result)!.AsObject(),
            await notices.GetAsync(id, ct) is { } n ? new NoticeDto(n.TemplateId, n.TemplateVersion, n.Category, n.RenderedText, n.SupportContact, n.ShownAt, n.DismissedAt) : null,
            await db.Set<Wipe>().AsNoTracking().FirstOrDefaultAsync(w => w.Id == id, ct) is { } wipe ? Wipes.Dto(wipe, c, d) : null));
    }

    private static Task<Command?> LockAsync(RdcDbContext db, Guid id, CancellationToken ct) =>
        db.Set<Command>().FromSql($"SELECT * FROM commands WHERE id = {id} FOR UPDATE").FirstOrDefaultAsync(ct);

    private static async Task<IResult> Approve(Guid id, ApprovalRequest req, RdcDbContext db, ActorContext actor, CommandMachine machine,
        IApprovalStore approvals, IDeviceRegistry devices, ICustomerDirectory customers, IPolicyQuery policies, INotices notices, IOutbox outbox, LockPolicy lockPolicy,
        TimeProvider clock, CancellationToken ct)
    {
        if (req.Decision is not ("approved" or "rejected")) return Problems.Of(400, "invalid_decision", "decision: approved|rejected.");
        if (req.Decision == "rejected" && (string.IsNullOrWhiteSpace(req.Comment) || req.Comment.Trim().Length < 10))
            return Problems.Of(400, "reason_required", "A rejection needs a comment of at least 10 characters.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var c = await LockAsync(db, id, ct);
        if (c is null) return Problems.Of(404, "command_not_found");
        if (c.RequestedBy == actor.UserId) return Problems.Of(403, "self_approval", "The requester of a command cannot approve it.");
        if (c.State != CommandState.AwaitingApproval) return Problems.Of(409, "not_awaiting_approval", $"Command is {Snake.ToSnake(c.State.ToString())}.");
        if (c.ExpiresAt <= clock.GetUtcNow()) return Problems.Of(409, "command_expired");
        if (Wipes.IsType(c.Type) && req.Decision == "approved" && req.ConfirmAssetId?.Trim() != (await devices.FindAsync(c.DeviceId, ct))?.AssetId)
            return Problems.Of(400, "asset_id_mismatch", "Type the asset ID of this device to approve erasing it.");
        try
        {
            if (!await approvals.TryRecordAsync(id, actor.UserId!.Value, req.Decision == "approved", req.Comment?.Trim(), actor.AuthTime ?? clock.GetUtcNow(), ct))
                return Problems.Of(409, "duplicate_approval", "You already decided on this command.");
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Problems.Of(409, "duplicate_approval", "You already decided on this command.");
        }

        if (req.Decision == "rejected")
            await machine.RejectAsync(c, "approver_rejected", req.Comment!.Trim(), ct);
        else if ((await approvals.ListAsync(id, ct)).Count(a => a.Approved) >= Catalogue.ApprovalsRequired(c.Sensitivity))
        {
            await machine.MoveAsync(c, CommandState.Approved, req.Comment?.Trim(), ct);
            if (await PolicyCheckAsync(c, devices, customers, policies, notices, lockPolicy, ct) is { } denied)
                await machine.RejectAsync(c, denied.Code, "At approval: " + denied.Detail, ct);
            else
                await machine.SignAndQueueAsync(c, ct);
        }
        await tx.CommitAsync(ct);
        outbox.Nudge();
        return TypedResults.Ok(ToDto(c));
    }

    private static async Task<IResult> Cancel(Guid id, CancelCommandRequest req, RdcDbContext db, ActorContext actor, CommandMachine machine,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Trim().Length < 10) return Problems.Of(400, "reason_required");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var c = await LockAsync(db, id, ct);
        if (c is null) return Problems.Of(404, "command_not_found");
        if (c.RequestedBy != actor.UserId && !Rbac.Allows(actor.Roles, Permission.CommandApprove))
            return Problems.Of(403, "forbidden", "Only the requester or an approver can cancel a command.");
        if (c.State is not (CommandState.AwaitingApproval or CommandState.Approved or CommandState.Queued))
            return Problems.Of(409, c.State == CommandState.Delivered ? "already_delivered" : "not_cancellable", $"Command is {Snake.ToSnake(c.State.ToString())}.");
        c.ResultCode = "cancelled";
        c.ResultDetail = req.Reason.Trim();
        await machine.MoveAsync(c, CommandState.Cancelled, req.Reason.Trim(), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(ToDto(c));
    }
}

/// <summary>Agent side of delivery (ADR-0002): long-poll, signed receipt, signed result.</summary>
internal static class AgentCommandEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/v1/agents/commands").WithTags("Agent").AgentEndpoint();
        g.MapGet("", Poll).Produces<AgentCommandsResponse>()
            .WithSummary("Long-poll: returns queued, unexpired signed envelopes for this device, waiting up to `wait` seconds (≤30) for one.");
        g.MapPost("/{id:guid}/receipt", Receipt).Accepts<JsonObject>("application/json").Produces(200).ProducesProblem(400).ProducesProblem(404).ProducesProblem(409)
            .WithSummary("Signed receipt: the agent validated the command and will execute it. 409 = do not execute (cancelled/expired).");
        g.MapPost("/{id:guid}/result", Result).Accepts<JsonObject>("application/json").Produces(200).ProducesProblem(400).ProducesProblem(404).ProducesProblem(409)
            .WithSummary("Signed result. Codes: docs/api/failure-codes.md. Idempotent: re-sends of a stored result return 200.");
        g.MapPost("/{id:guid}/notice-dismissed", NoticeDismissed).Accepts<JsonObject>("application/json").Produces(200).ProducesProblem(400).ProducesProblem(404)
            .WithSummary("Signed report that the user closed a notice window.");
    }

    private static async Task<IResult> Poll(int? wait, DeviceContext device, RdcDbContext db, CommandSignals signals, TimeProvider clock, CancellationToken ct)
    {
        var deviceId = device.Required.DeviceId;
        var deadline = clock.GetUtcNow() + TimeSpan.FromSeconds(Math.Clamp(wait ?? 0, 0, 30));
        while (true)
        {
            var wake = signals.WaitHandle(deviceId);
            var now = clock.GetUtcNow();
            var envelopes = await db.Set<Command>().AsNoTracking()
                .Where(c => c.DeviceId == deviceId && c.State == CommandState.Queued && c.ExpiresAt > now)
                .OrderBy(c => c.QueuedAt).Select(c => c.Envelope!).Take(20).ToListAsync(ct);
            var remaining = deadline - now;
            if (envelopes.Count > 0 || remaining <= TimeSpan.Zero)
                return TypedResults.Ok(new AgentCommandsResponse(envelopes.Select(e => JsonNode.Parse(e)!.AsObject()).ToList()));
            await Task.WhenAny(wake, Task.Delay(remaining, clock, ct));
            ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>Schema, ids and device signature. Runs outside the transaction so a signature_mismatch event is kept.</summary>
    private static async Task<(JsonElement Body, IResult? Error)> ReadSignedAsync(Guid id, HttpRequest request,
        Json.Schema.JsonSchema schema, DeviceContext device, ISecurityEvents security, CancellationToken ct)
    {
        var (body, error) = await SchemaGate.ReadAsync(request, ct);
        if (error is not null) return (default, error);
        if (SchemaGate.Check(schema, body) is { } invalid) return (default, invalid);
        var identity = device.Required;
        if (body.GetProperty("command_id").GetGuid() != id || body.GetProperty("device_id").GetGuid() != identity.DeviceId)
            return (default, Problems.Of(400, "id_mismatch", "command_id/device_id must match the URL and the client certificate."));
        if (!SchemaGate.VerifyDeviceSignature(device.Certificate!, body))
        {
            await security.RaiseAsync("signature_mismatch", "high", identity.DeviceId,
                new JsonObject { ["reason"] = "agent_ack_signature_invalid", ["command_id"] = id.ToString() }, false, ct);
            return (default, Problems.Of(400, "bad_signature", "The message signature does not verify against the device certificate."));
        }
        return (body, null);
    }

    private static Task<Command?> LockForDeviceAsync(RdcDbContext db, Guid id, Guid deviceId, CancellationToken ct) =>
        db.Set<Command>().FromSql($"SELECT * FROM commands WHERE id = {id} AND device_id = {deviceId} FOR UPDATE").FirstOrDefaultAsync(ct);

    private static async Task<IResult> Receipt(Guid id, HttpRequest request, DeviceContext device, RdcDbContext db, CommandMachine machine,
        ISecurityEvents security, IDeviceRegistry devices, ICustomerDirectory customers, LockPolicy policy, TimeProvider clock, CancellationToken ct)
    {
        var (body, error) = await ReadSignedAsync(id, request, SchemaGate.CommandReceipt, device, security, ct);
        if (error is not null) return error;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var c = await LockForDeviceAsync(db, id, device.Required.DeviceId, ct);
        if (c is null) return Problems.Of(404, "command_not_found");
        switch (c.State)
        {
            case CommandState.Queued when c.ExpiresAt > clock.GetUtcNow():
                // A wipe can wait weeks for an offline laptop. This is the last moment it can be stopped, so everything is checked again.
                if (Wipes.IsType(c.Type))
                {
                    var d = (await devices.FindAsync(c.DeviceId, ct))!;
                    if (await policy.CheckWipeAsync(c, d, d.ActiveContractId is { } k ? await customers.GetContractAsync(k, ct) : null, ct) is { } denied)
                    {
                        (c.ResultCode, c.ResultDetail) = denied;
                        await machine.MoveAsync(c, CommandState.Cancelled, $"At delivery: {denied.Code}: {denied.Detail}", ct);
                        await tx.CommitAsync(ct);
                        return Problems.Of(409, "command_not_deliverable", "Command is cancelled; do not execute.");
                    }
                }
                c.DeliveredAt = clock.GetUtcNow();
                c.Receipt = body.GetRawText();
                await machine.MoveAsync(c, CommandState.Delivered, null, ct);
                await tx.CommitAsync(ct);
                return TypedResults.Ok(new { state = "delivered" });
            case CommandState.Delivered or CommandState.Executed or CommandState.Failed:
                return TypedResults.Ok(new { state = Snake.ToSnake(c.State.ToString()) }); // re-sent receipt
            default:
                return Problems.Of(409, "command_not_deliverable", $"Command is {Snake.ToSnake(c.State.ToString())}; do not execute.");
        }
    }

    private static async Task<IResult> NoticeDismissed(Guid id, HttpRequest request, DeviceContext device, RdcDbContext db, INotices notices,
        ISecurityEvents security, CancellationToken ct)
    {
        var (body, error) = await ReadSignedAsync(id, request, SchemaGate.NoticeDismissed, device, security, ct);
        if (error is not null) return error;
        var deviceId = device.Required.DeviceId;
        if (!await db.Set<Command>().AnyAsync(c => c.Id == id && c.DeviceId == deviceId && c.Type == "show_notice", ct))
            return Problems.Of(404, "command_not_found");
        await notices.MarkDismissedAsync(id, body.GetProperty("at").GetDateTimeOffset(), ct);
        return TypedResults.Ok(new { dismissed = true });
    }

    private static async Task<IResult> Result(Guid id, HttpRequest request, DeviceContext device, RdcDbContext db, CommandMachine machine,
        ISecurityEvents security, IAuditLog audit, INotices notices, TimeProvider clock, CancellationToken ct)
    {
        var (body, error) = await ReadSignedAsync(id, request, SchemaGate.CommandResult, device, security, ct);
        if (error is not null) return error;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var c = await LockForDeviceAsync(db, id, device.Required.DeviceId, ct);
        if (c is null) return Problems.Of(404, "command_not_found");
        var executed = body.GetProperty("outcome").GetString() == "executed";
        var code = body.GetProperty("result_code").GetString()!;
        if (executed != (code == "ok")) return Problems.Of(400, "invalid_result", "outcome executed ⇔ result_code ok.");
        if (c.State == CommandState.Queued) return Problems.Of(409, "receipt_required", "Send the signed receipt first.");
        if (c.State != CommandState.Delivered)
        {
            if (c.State == CommandState.Expired && c.Result is null)
            {
                await audit.AppendAsync(new AuditEntry("command.late_result", "command", id.ToString(), After: JsonNode.Parse(body.GetRawText())), ct);
                await tx.CommitAsync(ct);
            }
            return TypedResults.Ok(new { state = Snake.ToSnake(c.State.ToString()) }); // re-sent or late result; terminal rows never change
        }
        c.Result = body.GetRawText();
        c.ResultCode = code;
        c.ResultDetail = body.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        c.ExecutedAt = body.GetProperty("at").GetDateTimeOffset();
        c.AckedAt = clock.GetUtcNow();
        if (c.Type == "show_notice" && body.TryGetProperty("shown_at", out var shown) && shown.ValueKind == JsonValueKind.String)
            await notices.MarkShownAsync(id, shown.GetDateTimeOffset(), ct);
        await machine.MoveAsync(c, executed ? CommandState.Executed : CommandState.Failed, executed ? null : code, ct);
        if (executed && c.Type == "vendor_lock")
            await VendorLocks.OnAgentEventAsync(db, audit, c.DeviceId, "vendor_lock_applied", c.Id, null, c.ExecutedAt.Value, ct);
        if (executed && c.Type == "lost_mode_on")
            await db.Set<LostMode>().Where(m => m.Id == c.Id).ExecuteUpdateAsync(u => u.SetProperty(m => m.AppliedAt, c.ExecutedAt), ct);
        if (executed && c.Type == "vendor_unlock")
            await VendorLocks.EndAsync(db, audit, JsonNode.Parse(c.Payload)!["lock_id"]!.GetValue<Guid>(), "online_unlock", c.ExecutedAt.Value, ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(new { state = Snake.ToSnake(c.State.ToString()) });
    }
}
