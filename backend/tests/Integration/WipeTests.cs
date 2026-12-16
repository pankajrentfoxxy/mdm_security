using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rdc.Contracts;

namespace Rdc.IntegrationTests;

/// <summary>ADR-0026: remote wipe needs a legal record, two other people, the right laptop, and proof before it counts as done.</summary>
public sealed class WipeTests(RdcFixture f) : PipelineTestBase(f)
{
    private const string Return = "wipe_return_sanitisation", Stolen = "wipe_stolen", Customer = "wipe_customer_requested";

    private static async Task<DeviceDetailDto> DeviceAsync(HttpClient c, Guid id) => await Ok<DeviceDetailDto>(await c.GetAsync($"/v1/devices/{id}"));

    private static Task<HttpResponseMessage> WipeAsync(HttpClient c, DeviceDetailDto d, string type, string? confirm = null, string? over = null, string legal = "MSA clause 9.3")
    {
        var p = new JsonObject { ["legal_reference"] = legal, ["confirm_asset_id"] = confirm ?? d.RentfoxxyAssetId };
        if (over is not null) p["safeguard_override"] = over;
        return c.PostAsJsonAsync($"/v1/devices/{d.Id}/commands", new CreateCommandRequest(type, p, "spare laptop, erase before the next rental", null), Json);
    }

    private static Task<HttpResponseMessage> ApproveAsync(HttpClient c, Guid id, string? assetId) =>
        c.PostAsJsonAsync($"/v1/commands/{id}/approvals", new ApprovalRequest("approved", "checked the paperwork", assetId), Json);

    private async Task<CommandDto> QueuedAsync(HttpClient security, DeviceDetailDto d, string type, string? over = null)
    {
        var c = await Ok<CommandDto>(await WipeAsync(security, d, type, over: over));
        await Ok<CommandDto>(await ApproveAsync(await UserAsync(Role.SecurityApprover), c.Id, d.RentfoxxyAssetId));
        c = await Ok<CommandDto>(await ApproveAsync(await UserAsync(Role.SecurityApprover), c.Id, d.RentfoxxyAssetId));
        Assert.Equal("queued", c.State);
        return c;
    }

    private static async Task<WipeDto> OneAsync(HttpClient c, Guid device, Guid wipe) =>
        (await Ok<List<WipeDto>>(await c.GetAsync($"/v1/devices/{device}/wipes"))).Single(w => w.Id == wipe);

    [Fact]
    public async Task A_wipe_needs_two_other_people_and_counts_as_done_only_when_a_person_verifies_it()
    {
        Tenant = await F.CreateTenantAsync();
        var dev = await EnrolledAsync();
        var security = await UserAsync(Role.SecurityAdmin, Role.SecurityApprover); // holding both roles must not help
        var d = await DeviceAsync(security, dev.Id);

        Assert.Equal(HttpStatusCode.Forbidden, (await WipeAsync(await UserAsync(Role.Finance, Role.SecurityApprover), d, Return)).StatusCode);
        Assert.Equal("asset_id_mismatch", await Code(await WipeAsync(security, d, Return, confirm: "RF-OTHER")));
        Assert.Equal("invalid_payload", await Code(await WipeAsync(security, d, Return, legal: "x")));
        Assert.Equal("invalid_payload", await Code(await WipeAsync(security, d, Return, over: "this purpose has no safeguard to skip")));

        var c = await Ok<CommandDto>(await WipeAsync(security, d, Return));
        Assert.Equal(("awaiting_approval", "destructive", 2), (c.State, c.Sensitivity, c.ApprovalsRequired));
        Assert.Contains("wipe_already_open", await (await WipeAsync(security, d, Return)).Content.ReadAsStringAsync());
        Assert.Equal("self_approval", await Code(await ApproveAsync(security, c.Id, d.RentfoxxyAssetId)));

        var first = await UserAsync(Role.SecurityApprover);
        Assert.Equal("asset_id_mismatch", await Code(await ApproveAsync(first, c.Id, null)));
        Assert.Equal("awaiting_approval", (await Ok<CommandDto>(await ApproveAsync(first, c.Id, d.RentfoxxyAssetId))).State);
        Assert.Equal("duplicate_approval", await Code(await ApproveAsync(first, c.Id, d.RentfoxxyAssetId)));
        Assert.Empty(await PollAsync(dev)); // one approval sends nothing
        // Not even the database lets it through with one approval.
        var refused = await Assert.ThrowsAsync<PostgresException>(() => SqlAsync("UPDATE commands SET state = 'queued' WHERE id = @c", ("c", c.Id)));
        Assert.Contains("needs two approvers", refused.MessageText);

        Assert.Equal("queued", (await Ok<CommandDto>(await ApproveAsync(await UserAsync(Role.SecurityApprover), c.Id, d.RentfoxxyAssetId))).State);
        var order = Assert.Single(await PollAsync(dev));
        Assert.Equal(d.SerialNumber, order["payload"]!["serial_number"]!.GetValue<string>());
        Assert.DoesNotContain("clause", order.ToJsonString()); // the legal record stays here

        Assert.Equal("not_verifiable", await Code(await VerifyAsync(first, dev.Id, c.Id)));
        await Ok<JsonObject>(await dev.Agent.PostAsJsonAsync($"/v1/agents/commands/{c.Id}/receipt", Receipt(c.Id, dev)));
        Assert.Equal("sent", (await OneAsync(security, dev.Id, c.Id)).State);
        await Ok<JsonObject>(await dev.Agent.PostAsJsonAsync($"/v1/agents/commands/{c.Id}/result", Result(c.Id, dev)));
        Assert.Equal("started", (await OneAsync(security, dev.Id, c.Id)).State);

        // A laptop that keeps talking was not erased.
        await SqlAsync("UPDATE devices SET last_seen_at = now() + interval '3 hours' WHERE id = @d", ("d", dev.Id));
        Assert.True((await OneAsync(security, dev.Id, c.Id)).StillReporting);
        Assert.Equal("device_still_reporting", await Code(await VerifyAsync(first, dev.Id, c.Id)));
        await SqlAsync("UPDATE devices SET last_seen_at = now() WHERE id = @d", ("d", dev.Id));

        Assert.Equal("same_person", await Code(await VerifyAsync(security, dev.Id, c.Id)));
        Assert.Equal("evidence_required", await Code(await VerifyAsync(first, dev.Id, c.Id, "")));
        Assert.Equal("verified", (await Ok<WipeDto>(await VerifyAsync(first, dev.Id, c.Id))).State);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM audit_events WHERE action = 'wipe.verified' AND target_id = @d", ("d", dev.Id.ToString())));
    }

    private static Task<HttpResponseMessage> VerifyAsync(HttpClient c, Guid device, Guid wipe, string evidence = "PHOTO-0001") =>
        c.PostAsJsonAsync($"/v1/devices/{device}/wipes/{wipe}/verify", new VerifyWipeRequest("technician_inspection", evidence), Json);

    [Fact]
    public async Task Each_purpose_has_its_own_conditions()
    {
        Tenant = await F.CreateTenantAsync();
        var security = await UserAsync(Role.SecurityAdmin);
        async Task Denied(string code, DeviceDetailDto d, string type) => Assert.Contains(code, await (await WipeAsync(security, d, type)).Content.ReadAsStringAsync());

        var stock = await DeviceAsync(security, (await EnrolledAsync()).Id);
        await Denied("device_not_on_rental", stock, Stolen);
        await Denied("device_not_on_rental", stock, Customer);
        var undisclosed = await DeviceAsync(security, (await DispatchedAsync(lockAllowed: false)).Id);
        await Denied("not_disclosed", undisclosed, Customer);

        var dev = await DispatchedAsync();
        var d = await DeviceAsync(security, dev.Id);
        await Denied("not_in_warehouse", d, Return);
        await Denied("lost_mode_first", d, Stolen);

        // The customer's own request: told on screen, with time to save.
        await QueuedAsync(security, d, Customer);
        var payload = Assert.Single(await PollAsync(dev))["payload"]!;
        Assert.Contains("cannot be undone", payload["notice"]!.GetValue<string>());
        Assert.Equal(300, payload["warning_seconds"]!.GetValue<int>());

        // Stolen with an override: both approvers can read why.
        var second = await DispatchedAsync();
        var c = await QueuedAsync(security, await DeviceAsync(security, second.Id), Stolen, over: "police confirmed the buyer already opened it");
        var detail = await Ok<CommandDetailDto>(await security.GetAsync($"/v1/commands/{c.Id}"));
        Assert.Equal("police confirmed the buyer already opened it", detail.Wipe!.SafeguardOverride);
        Assert.Equal(2, detail.Approvals.Count);
    }

    [Fact]
    public async Task A_queued_wipe_is_stopped_at_delivery_when_the_laptop_changed_hands_or_was_found()
    {
        Tenant = await F.CreateTenantAsync();
        var security = await UserAsync(Role.SecurityAdmin);
        await Ok<TenantDto>(await (await UserAsync(Role.TenantAdmin)).PutAsJsonAsync("/v1/tenant",
            new UpdateTenantSettingsRequest("Vendor", "support@vendor.test", "contract templates updated with disclosure", null, true, null), Json));

        // Approved while out on rental, back in the warehouse before it was delivered.
        var dev = await DispatchedAsync();
        var c = await QueuedAsync(security, await DeviceAsync(security, dev.Id), Customer);
        await SqlAsync("UPDATE assignments SET status = 'closed' WHERE device_id = @d; UPDATE devices SET lifecycle_state = 'returned' WHERE id = @d", ("d", dev.Id));
        Assert.Equal(HttpStatusCode.Conflict, (await dev.Agent.PostAsJsonAsync($"/v1/agents/commands/{c.Id}/receipt", Receipt(c.Id, dev))).StatusCode);
        Assert.Equal(("cancelled", "device_changed_hands"), await StateAsync(security, c.Id));
        Assert.Equal("not_applied", (await OneAsync(security, dev.Id, c.Id)).State);

        // Stolen: Lost mode ran 72 hours, the wipe waits for the laptop, then the laptop is found and Lost mode is turned off.
        var stolen = await DispatchedAsync();
        var d = await DeviceAsync(security, stolen.Id);
        var lost = await Ok<CommandDto>(await security.PostAsJsonAsync($"/v1/devices/{stolen.Id}/commands",
            new CreateCommandRequest("lost_mode_on", new JsonObject { ["category"] = "stolen" }, "police complaint filed today", null), Json));
        await Ok<CommandDto>(await ApproveAsync(await UserAsync(Role.SecurityApprover), lost.Id, null));
        await Ok<JsonObject>(await stolen.Agent.PostAsJsonAsync($"/v1/agents/commands/{lost.Id}/receipt", Receipt(lost.Id, stolen)));
        await Ok<JsonObject>(await stolen.Agent.PostAsJsonAsync($"/v1/agents/commands/{lost.Id}/result", Result(lost.Id, stolen)));
        Assert.Contains("lost_mode_first", await (await WipeAsync(security, d, Stolen)).Content.ReadAsStringAsync());
        await SqlAsync("UPDATE lost_modes SET applied_at = now() - interval '73 hours' WHERE device_id = @d", ("d", stolen.Id));
        c = await QueuedAsync(security, d, Stolen);
        await Ok<CommandDto>(await RequestAsync(security, stolen.Id, "lost_mode_off"));
        Assert.Equal("cancelled", (await StateAsync(security, c.Id)).State);
        Assert.Equal(HttpStatusCode.Conflict, (await stolen.Agent.PostAsJsonAsync($"/v1/agents/commands/{c.Id}/receipt", Receipt(c.Id, stolen))).StatusCode);
    }

    [Fact]
    public async Task A_security_approver_can_allow_one_laptop_in_the_console_and_take_it_back()
    {
        await using var host = F.Factory.WithWebHostBuilder(w => { w.UseSetting("Wipe:AllowedSerials", ""); w.UseSetting("Wipe:ConsolePermits", "true"); });
        await using var strict = F.Factory.WithWebHostBuilder(w => w.UseSetting("Wipe:AllowedSerials", "")); // the default: the operator's list only
        async Task<HttpClient> As(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> on, params Role[] roles)
        {
            var sub = RdcFixture.NewSub();
            await F.SeedUserAsync(sub, roles);
            var c = on.CreateDefaultClient(new AutoIdempotencyKey());
            c.DefaultRequestHeaders.Authorization = new("Bearer", RdcFixture.Token(sub));
            return c;
        }
        var security = await As(host, Role.SecurityAdmin);
        var approver = await As(host, Role.SecurityApprover);
        var d = await DeviceAsync(security, (await EnrolledAsync()).Id);
        var other = await DeviceAsync(security, (await EnrolledAsync()).Id);
        Task<HttpResponseMessage> Put(HttpClient c, bool allowed, string? assetId) =>
            c.PutAsJsonAsync($"/v1/devices/{d.Id}/wipe-permit", new SetWipePermitRequest(allowed, assetId, "spare laptop in the test lab"), Json);
        async Task Refused(HttpClient c, DeviceDetailDto on) => Assert.Contains("wipe_not_enabled", await (await WipeAsync(c, on, Return)).Content.ReadAsStringAsync());

        await Refused(security, d);
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(security, true, d.RentfoxxyAssetId)).StatusCode); // the requester's role cannot allow it
        Assert.Equal("asset_id_mismatch", await Code(await Put(approver, true, other.RentfoxxyAssetId)));
        Assert.Equal("wipe_permits_disabled", await Code(await Put(await As(strict, Role.SecurityApprover), true, d.RentfoxxyAssetId)));

        var p = await Ok<WipePermitDto>(await Put(approver, true, d.RentfoxxyAssetId));
        Assert.True(p is { Allowed: true, ByOperator: false, CanChange: true });
        Assert.InRange(p.ExpiresAt!.Value, DateTimeOffset.UtcNow.AddDays(6.9), DateTimeOffset.UtcNow.AddDays(7.1));
        await Refused(security, other);                              // this laptop only
        await Refused(await As(strict, Role.SecurityAdmin), d);      // ignored where the operator has not turned the option on
        var c = await Ok<CommandDto>(await WipeAsync(security, d, Return));
        Assert.Equal("awaiting_approval", c.State);                  // allowing is not approving

        // Taken back while it waits: the last approval does not send it.
        Assert.False((await Ok<WipePermitDto>(await Put(approver, false, null))).Allowed);
        await Ok<CommandDto>(await ApproveAsync(approver, c.Id, d.RentfoxxyAssetId));
        await ApproveAsync(await As(host, Role.SecurityApprover), c.Id, d.RentfoxxyAssetId);
        Assert.Equal(("rejected", "wipe_not_enabled"), await StateAsync(security, c.Id));

        // It runs out by itself, and does not carry over to a new enrollment.
        Assert.True((await Ok<WipePermitDto>(await Put(approver, true, d.RentfoxxyAssetId))).Allowed);
        await SqlAsync("UPDATE wipe_permits SET enrollment_id = gen_random_uuid() WHERE device_id = @d", ("d", d.Id));
        await Refused(security, d);
        Assert.True((await Ok<WipePermitDto>(await Put(approver, true, d.RentfoxxyAssetId))).Allowed);
        await SqlAsync("UPDATE wipe_permits SET expires_at = now() WHERE device_id = @d", ("d", d.Id));
        await Refused(security, d);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM wipe_permits WHERE device_id = @d", ("d", d.Id)));
        Assert.Equal(3, await ScalarAsync("SELECT count(*) FROM audit_events WHERE action = 'wipe.allowed' AND target_id = @d", ("d", d.Id.ToString())));
    }

    private static async Task<(string State, string? Code)> StateAsync(HttpClient c, Guid id)
    {
        var x = (await Ok<CommandDetailDto>(await c.GetAsync($"/v1/commands/{id}"))).Command;
        return (x.State, x.ResultCode);
    }
}
