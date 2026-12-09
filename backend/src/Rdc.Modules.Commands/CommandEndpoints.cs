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
            .WithSummary("QC check: send the fixed RentFoxxy test notice to a device that is not yet dispatched.");
    }

    internal static CommandDto ToDto(Command c) => new(c.Id, c.CorrelationId, c.DeviceId, c.Type, Snake.ToSnake(c.Sensitivity.ToString()),
        Snake.ToSnake(c.State.ToString()), c.Reason, c.RequestedBy, Catalogue.ApprovalsRequired(c.Sensitivity),
        c.PolicyVersion, c.KeyId, c.CreatedAt, c.ExpiresAt, c.QueuedAt, c.DeliveredAt, c.ExecutedAt, c.ResultCode, c.ResultDetail);

    private static readonly string[] InWarehouse = ["in_stock", "provisioning", "qc_passed"];

    /// <summary>The policy check (spec "Command pipeline"). Runs at request and again at approval: flags may change in between.</summary>
    private static async Task<(string Code, string Detail)?> PolicyCheckAsync(Command c, IDeviceRegistry devices, ICustomerDirectory customers,
        IPolicyQuery policies, INotices notices, CancellationToken ct)
    {
        var d = await devices.FindAsync(c.DeviceId, ct);
        if (d is null) return ("device_not_found", "Unknown device.");
        if (d.CurrentEnrollmentId is null) return ("device_not_enrolled", "The device has no active enrollment.");
        if (d.LifecycleState is "decommissioned" or "returned" or "reimaging") return ("device_not_active", $"Device is {d.LifecycleState}.");
        if (c.Type is not ("session_lock" or "show_notice")) return null;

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
        if (d.BusinessCritical && !c.BusinessCriticalAcknowledged)
            return ("business_critical_ack_required", "The device is marked business-critical; acknowledge the impact to request a lock.");
        return null;
    }

    private static string Label(string type) => type == "show_notice" ? "A notice" : "Lock";

    private static NoticeContext Context(DeviceRef d, ContractTerms? t) => new(d.AssetId, t?.CustomerName, t?.ErpContractId, t?.SupportContact);

    /// <summary>Signed payload of show_notice: only server-rendered, approved text (spec "notices show only approved text").</summary>
    private static string NoticePayload(RenderedNotice n) => new JsonObject
    {
        ["template_id"] = n.TemplateId?.ToString(), ["template_version"] = n.TemplateVersion, ["category"] = n.Category,
        ["text"] = n.Text, ["support_contact"] = n.SupportContact,
    }.ToJsonString();

    /// <summary>S21: this many sensitive or destructive requests by one person within an hour raise a critical mass_action alert.</summary>
    internal const int MassActionThreshold = 10;

    private static async Task<IResult> Request(Guid id, CreateCommandRequest req, RdcDbContext db, ActorContext actor, CommandMachine machine,
        IDeviceRegistry devices, ICustomerDirectory customers, IPolicyQuery policies, INotices notices, IOutbox outbox, ISecurityEvents security,
        TimeProvider clock, CancellationToken ct)
    {
        var result = await RequestCoreAsync(id, req, db, actor, machine, devices, customers, policies, notices, outbox, clock, ct);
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
        IDeviceRegistry devices, ICustomerDirectory customers, IPolicyQuery policies, INotices notices, IOutbox outbox, TimeProvider clock, CancellationToken ct)
    {
        var type = req.Type?.Trim() ?? "";
        if (Catalogue.IsWipe(type)) return Problems.Of(501, "not_supported", "Wipe is not part of the MVP.");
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
        else if (req.Payload is { Count: > 0 }) return Problems.Of(400, "invalid_payload", $"{type} takes no payload.");
        var expiresIn = req.ExpiresInSeconds is { } secs ? TimeSpan.FromSeconds(secs) : spec.DefaultExpiry;
        if (expiresIn < TimeSpan.FromMinutes(5) || expiresIn > spec.MaxExpiry)
            return Problems.Of(400, "invalid_expiry", $"expires_in_seconds must be 300–{(int)spec.MaxExpiry.TotalSeconds}.");
        // No punitive automation: only a signed-in human can request a command; ERP and system actors never can.
        if (actor.Type != ActorType.User || actor.UserId is null) return Problems.Of(403, "automation_not_allowed", "Commands are requested by people only.");
        if (!Rbac.Allows(actor.Roles, spec.RequestPermission)) return Problems.Of(403, "forbidden", $"Your role cannot request {type}.");
        var device = await devices.FindAsync(id, ct);
        if (device is null) return Problems.Of(404, "device_not_found");

        RenderedNotice? notice = null;
        var sensitivity = spec.Sensitivity;
        if (templateId is { } t)
        {
            var terms = device.ActiveContractId is { } k ? await customers.GetContractAsync(k, ct) : null;
            (notice, var error) = await notices.RenderAsync(t, Context(device, terms), ct);
            if (notice is null) return Problems.Of(422, "policy_denied", $"{error}: only published (approved) templates can be sent.");
            if (notice.Category == "payment") sensitivity = Sensitivity.Sensitive;
        }
        return await CreateAsync(db, actor, machine, devices, customers, policies, notices, outbox, clock, ct, id, type, req.Reason.Trim(), sensitivity,
            expiresIn, req.BusinessCriticalAcknowledged, notice);
    }

    /// <summary>QC "test notice OK": a fixed notice to a device still in RentFoxxy's hands. Operations runs it as part of QC.</summary>
    private static async Task<IResult> QcTestNotice(Guid id, RdcDbContext db, ActorContext actor, CommandMachine machine, IDeviceRegistry devices,
        ICustomerDirectory customers, IPolicyQuery policies, INotices notices, IOutbox outbox, TimeProvider clock, CancellationToken ct)
    {
        if (actor.Type != ActorType.User || actor.UserId is null) return Problems.Of(403, "automation_not_allowed");
        var device = await devices.FindAsync(id, ct);
        if (device is null) return Problems.Of(404, "device_not_found");
        return await CreateAsync(db, actor, machine, devices, customers, policies, notices, outbox, clock, ct, id, "show_notice",
            "QC test notice during provisioning", Sensitivity.Standard, TimeSpan.FromHours(1), false, notices.QcTestNotice(Context(device, null)));
    }

    private static async Task<IResult> CreateAsync(RdcDbContext db, ActorContext actor, CommandMachine machine, IDeviceRegistry devices,
        ICustomerDirectory customers, IPolicyQuery policies, INotices notices, IOutbox outbox, TimeProvider clock, CancellationToken ct,
        Guid deviceId, string type, string reason, Sensitivity sensitivity, TimeSpan expiresIn, bool businessCriticalAck, RenderedNotice? notice)
    {
        var now = clock.GetUtcNow();
        var c = new Command
        {
            CorrelationId = actor.CorrelationId, DeviceId = deviceId, Type = type, Payload = notice is null ? "{}" : NoticePayload(notice), Reason = reason,
            RequestedBy = actor.UserId!.Value, Sensitivity = sensitivity, Nonce = CommandMachine.NewNonce(), CreatedAt = now,
            ExpiresAt = DateTimeOffset.FromUnixTimeSeconds((now + expiresIn).ToUnixTimeSeconds()), // whole seconds: the signed wire format
            BusinessCriticalAcknowledged = businessCriticalAck,
        };
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await machine.StartAsync(c, ct);
        if (notice is not null) await notices.RecordAsync(c.Id, notice, ct);
        if (await PolicyCheckAsync(c, devices, customers, policies, notices, ct) is { } denied)
        {
            await machine.RejectAsync(c, denied.Code, denied.Detail, ct);
            await tx.CommitAsync(ct);
            return Problems.Of(422, "policy_denied", $"{denied.Code}: {denied.Detail} (recorded as rejected command {c.Id})");
        }
        await machine.MoveAsync(c, CommandState.PolicyChecked, null, ct);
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

    private static async Task<IResult> List(RdcDbContext db, Guid? deviceId, string? state, string? cursor, int? limit, CancellationToken ct)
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
        return TypedResults.Ok(new Page<CommandDto>(rows.Take(n).Select(ToDto).ToList(), rows.Count > n ? rows[n - 1].Id.ToString() : null));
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
            await notices.GetAsync(id, ct) is { } n ? new NoticeDto(n.TemplateId, n.TemplateVersion, n.Category, n.RenderedText, n.SupportContact, n.ShownAt, n.DismissedAt) : null));
    }

    private static Task<Command?> LockAsync(RdcDbContext db, Guid id, CancellationToken ct) =>
        db.Set<Command>().FromSql($"SELECT * FROM commands WHERE id = {id} FOR UPDATE").FirstOrDefaultAsync(ct);

    private static async Task<IResult> Approve(Guid id, ApprovalRequest req, RdcDbContext db, ActorContext actor, CommandMachine machine,
        IApprovalStore approvals, IDeviceRegistry devices, ICustomerDirectory customers, IPolicyQuery policies, INotices notices, IOutbox outbox, TimeProvider clock,
        CancellationToken ct)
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
            if (await PolicyCheckAsync(c, devices, customers, policies, notices, ct) is { } denied)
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
        ISecurityEvents security, TimeProvider clock, CancellationToken ct)
    {
        var (body, error) = await ReadSignedAsync(id, request, SchemaGate.CommandReceipt, device, security, ct);
        if (error is not null) return error;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var c = await LockForDeviceAsync(db, id, device.Required.DeviceId, ct);
        if (c is null) return Problems.Of(404, "command_not_found");
        switch (c.State)
        {
            case CommandState.Queued when c.ExpiresAt > clock.GetUtcNow():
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
        await tx.CommitAsync(ct);
        return TypedResults.Ok(new { state = Snake.ToSnake(c.State.ToString()) });
    }
}
