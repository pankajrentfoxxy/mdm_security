using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Rdc.Contracts;
using Rdc.Platform.Security;

namespace Rdc.IntegrationTests;

/// <summary>RDC-006 notices, RDC-010 role matrix / separation of duties / break-glass / audit export, recovery cases.</summary>
public sealed class NoticeAndAccessTests(RdcFixture fixture) : PipelineTestBase(fixture)
{
    private async Task<NoticeTemplateDto> PublishedAsync(string category, string body)
    {
        var author = await UserAsync(Role.SecurityAdmin);
        var draft = await Ok<NoticeTemplateDto>(await author.PostAsJsonAsync("/v1/notice-templates",
            new CreateNoticeTemplateRequest("tpl-" + Guid.NewGuid().ToString("N")[..6], category, body, "pilot notice wording v1"), Json));
        var approver = await UserAsync(Role.SecurityApprover);
        return await Ok<NoticeTemplateDto>(await approver.PostAsJsonAsync($"/v1/notice-templates/{draft.Id}/publish",
            new PolicyActionRequest("reviewed wording with legal"), Json));
    }

    private static Task<HttpResponseMessage> NoticeAsync(HttpClient c, Guid deviceId, JsonObject payload) =>
        c.PostAsJsonAsync($"/v1/devices/{deviceId}/commands", new CreateCommandRequest("show_notice", payload, "remind customer about the return date", null), Json);

    [Fact]
    public async Task Templates_need_a_different_publisher_and_known_placeholders()
    {
        var author = await UserAsync(Role.SecurityAdmin, Role.SecurityApprover); // holds both roles: still not allowed to approve their own
        var bad = await author.PostAsJsonAsync("/v1/notice-templates",
            new CreateNoticeTemplateRequest("bad", "administrative", "Pay now {amount_due}", "testing placeholders"), Json);
        Assert.Equal("invalid_template", await Code(bad));
        var draft = await Ok<NoticeTemplateDto>(await author.PostAsJsonAsync("/v1/notice-templates",
            new CreateNoticeTemplateRequest("return-reminder", "administrative", "Device {asset_id} is due back. Call {support_contact}.", "pilot wording"), Json));
        var self = await author.PostAsJsonAsync($"/v1/notice-templates/{draft.Id}/publish", new PolicyActionRequest("publishing my own draft"), Json);
        Assert.Equal(HttpStatusCode.Forbidden, self.StatusCode);
        Assert.Equal("self_publish", await Code(self));
        var stale = F.Client(RdcFixture.NewSub(), authAge: TimeSpan.FromMinutes(30)); // no role, stale auth: permission check comes first
        Assert.Equal(HttpStatusCode.Forbidden, (await stale.PostAsJsonAsync($"/v1/notice-templates/{draft.Id}/publish", new PolicyActionRequest("x"), Json)).StatusCode);
    }

    [Fact]
    public async Task Notices_show_only_approved_text_and_payment_notices_need_an_independent_approver()
    {
        var dev = await DispatchedAsync(lockAllowed: true); // flags: notices allowed
        var admin = await UserAsync(Role.SecurityAdmin);
        var adminTpl = await PublishedAsync("administrative", "Device {asset_id} under contract {contract_id}. Questions: {support_contact}.");

        // The requester picks a template; they can never send their own text.
        Assert.Equal("invalid_payload", await Code(await NoticeAsync(admin, dev.Id, new JsonObject
        {
            ["template_id"] = adminTpl.Id.ToString(), ["text"] = "Pay immediately or else",
        })));
        var cmd = await Ok<CommandDto>(await NoticeAsync(admin, dev.Id, new JsonObject { ["template_id"] = adminTpl.Id.ToString() }));
        Assert.Equal(("queued", "standard", 0), (cmd.State, cmd.Sensitivity, cmd.ApprovalsRequired));
        var env = Assert.Single(await PollAsync(dev));
        var text = env["payload"]!["text"]!.GetValue<string>();
        Assert.StartsWith("Device RF-", text, StringComparison.Ordinal);
        Assert.Contains("under contract K-", text, StringComparison.Ordinal);
        Assert.Contains("it@acme.test", text, StringComparison.Ordinal); // support contact from the customer record
        Assert.DoesNotContain("{", text, StringComparison.Ordinal);
        Assert.Equal(adminTpl.Version, env["payload"]!["template_version"]!.GetValue<int>());
        Assert.False(string.IsNullOrEmpty(env["payload"]!["vendor_name"]?.GetValue<string>())); // the device shows who manages it (ADR-0023)

        // Shown and dismissed times come back signed by the device.
        await Ok<JsonObject>(await dev.Agent.PostAsJsonAsync($"/v1/agents/commands/{cmd.Id}/receipt", Receipt(cmd.Id, dev)));
        var result = Result(cmd.Id, dev);
        result.Remove("signature");
        result["shown_at"] = DateTimeOffset.UtcNow.ToString("O");
        await Ok<JsonObject>(await dev.Agent.PostAsJsonAsync($"/v1/agents/commands/{cmd.Id}/result", Sign(result, dev.Key)));
        var dismissed = Sign(new JsonObject
        {
            ["command_id"] = cmd.Id.ToString(), ["device_id"] = dev.Id.ToString(), ["kind"] = "notice_dismissed", ["at"] = DateTimeOffset.UtcNow.ToString("O"),
        }, dev.Key);
        await Ok<JsonObject>(await dev.Agent.PostAsJsonAsync($"/v1/agents/commands/{cmd.Id}/notice-dismissed", dismissed));
        var detail = await Ok<CommandDetailDto>(await admin.GetAsync($"/v1/commands/{cmd.Id}"));
        Assert.Equal(text, detail.Notice!.RenderedText);
        Assert.NotNull(detail.Notice.ShownAt);
        Assert.NotNull(detail.Notice.DismissedAt);

        // Payment notices are sensitive: one approver who is not the requester.
        var payTpl = await PublishedAsync("payment", "Your RentFoxxy invoice for {asset_id} is pending. Contact {support_contact}.");
        var pay = await Ok<CommandDto>(await NoticeAsync(admin, dev.Id, new JsonObject { ["template_id"] = payTpl.Id.ToString() }));
        Assert.Equal(("awaiting_approval", "sensitive", 1), (pay.State, pay.Sensitivity, pay.ApprovalsRequired));
        var both = await UserAsync(Role.SecurityAdmin, Role.SecurityApprover);
        var own = await Ok<CommandDto>(await NoticeAsync(both, dev.Id, new JsonObject { ["template_id"] = payTpl.Id.ToString() }));
        var selfApprove = await both.PostAsJsonAsync($"/v1/commands/{own.Id}/approvals", new ApprovalRequest("approved", null), Json);
        Assert.Equal("self_approval", await Code(selfApprove));
        var approver = await UserAsync(Role.SecurityApprover);
        Assert.Equal("queued", (await Ok<CommandDto>(await approver.PostAsJsonAsync($"/v1/commands/{pay.Id}/approvals",
            new ApprovalRequest("approved", "invoice 60 days late, customer informed by phone"), Json))).State);
    }

    [Fact]
    public async Task Notices_need_a_published_template_and_customer_consent()
    {
        var admin = await UserAsync(Role.SecurityAdmin);
        var noConsent = await DispatchedAsync(lockAllowed: false); // all flags default deny
        var tpl = await PublishedAsync("administrative", "Hello from RentFoxxy about {asset_id}.");
        var denied = await NoticeAsync(admin, noConsent.Id, new JsonObject { ["template_id"] = tpl.Id.ToString() });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, denied.StatusCode);
        Assert.Contains("notices_not_allowed", await denied.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var draft = await Ok<NoticeTemplateDto>(await admin.PostAsJsonAsync("/v1/notice-templates",
            new CreateNoticeTemplateRequest("draft-only", "administrative", "Not yet approved", "drafting wording"), Json));
        var dev = await DispatchedAsync(lockAllowed: true);
        var unpublished = await NoticeAsync(admin, dev.Id, new JsonObject { ["template_id"] = draft.Id.ToString() });
        Assert.Contains("template_not_published", await unpublished.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        // IT Support may not request notices at all.
        var it = await UserAsync(Role.Technician);
        Assert.Equal(HttpStatusCode.Forbidden, (await NoticeAsync(it, dev.Id, new JsonObject { ["template_id"] = tpl.Id.ToString() })).StatusCode);
    }

    /// <summary>Every denied cell of the role matrix: each role, on every admin endpoint its role does not grant, gets 403.</summary>
    [Fact]
    public async Task Every_denied_cell_in_the_role_matrix_returns_403()
    {
        var endpoints = F.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Select(e => (Perm: e.Metadata.GetMetadata<RequirePermissionMetadata>(), Route: e.RoutePattern,
                Method: e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()?.HttpMethods.Single() ?? "GET"))
            .Where(x => x.Perm is not null).ToList();
        Assert.True(endpoints.Count > 40);
        var checkedCells = 0;
        foreach (var role in Enum.GetValues<Role>())
        {
            // Platform roles exist only in the platform tenant (ADR-0017); tenant roles are probed in RentFoxxy.
            var client = Rbac.PlatformRoles.Contains(role) ? (await F.BuiltInClientAsync(Rdc.Platform.Db.TenantContext.PlatformTenantId, role)).Client
                : await UserAsync(role);
            foreach (var (perm, route, method) in endpoints.Where(x => !Rbac.Allows([role], x.Perm!.Permission)))
            {
                var path = "/" + string.Join('/', route.PathSegments.Select(s => s.IsSimple && s.Parts[0] is Microsoft.AspNetCore.Routing.Patterns.RoutePatternLiteralPart l
                    ? l.Content : Guid.NewGuid().ToString()));
                using var req = new HttpRequestMessage(new HttpMethod(method), path);
                if (method != "GET") req.Content = JsonContent.Create(new { reason = "role matrix probe" });
                var res = await client.SendAsync(req);
                Assert.True(res.StatusCode == HttpStatusCode.Forbidden, $"{role} {method} {path} ({perm!.Permission}) -> {(int)res.StatusCode}");
                Assert.Equal("forbidden", await Code(res));
                checkedCells++;
            }
        }
        Assert.True(checkedCells > 150, $"only {checkedCells} denied cells probed");
    }

    [Fact]
    public async Task Audit_export_needs_step_up_and_is_itself_audited()
    {
        var sub = RdcFixture.NewSub();
        await F.SeedUserAsync(sub, Role.Auditor);
        var url = "/v1/audit-events/export?format=csv&action=customer.created&reason=quarterly%20access%20review";
        var stale = F.Client(sub, authAge: TimeSpan.FromMinutes(20));
        Assert.Equal(HttpStatusCode.Unauthorized, (await stale.GetAsync(url)).StatusCode); // step-up: re-authenticate
        Assert.Equal(HttpStatusCode.Forbidden, (await (await UserAsync(Role.SecurityAdmin)).GetAsync(url)).StatusCode); // reads audit, cannot export

        await DispatchedAsync(); // ensures at least one customer.created row
        var auditor = F.Client(sub);
        var res = await auditor.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var bytes = await res.Content.ReadAsByteArrayAsync();
        Assert.StartsWith("seq,occurred_at", System.Text.Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        var logged = await Ok<Page<AuditEventDto>>(await auditor.GetAsync("/v1/audit-events?action=audit.exported&limit=1"));
        var e = Assert.Single(logged.Items);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), e.After!["sha256"]!.GetValue<string>());
        Assert.Equal("customer.created", e.After["filters"]!["action"]!.GetValue<string>());
        Assert.Equal("quarterly access review", e.Reason);
        var json = await auditor.GetAsync(url.Replace("format=csv", "format=json", StringComparison.Ordinal));
        Assert.Equal("application/json", json.Content.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task Break_glass_needs_two_admins_alerts_approvers_and_expires()
    {
        var sealedSub = "bg-" + Guid.NewGuid().ToString("N")[..8];
        var bgId = await F.SeedUserAsync(sealedSub);
        await SqlAsync("UPDATE users SET is_break_glass = true, status = 'disabled' WHERE id = @id", ("id", bgId));
        var bg = F.Client(sealedSub, autoIdempotency: true);
        Assert.Equal(HttpStatusCode.Forbidden, (await bg.GetAsync("/v1/me")).StatusCode); // sealed

        var a = await UserAsync(Role.TenantAdmin);
        var b = await UserAsync(Role.TenantAdmin);
        var directGrant = await a.PostAsJsonAsync($"/v1/users/{bgId}/role-assignments", new GrantRoleRequest(Role.SecurityApprover, "emergency access now", null), Json);
        Assert.Equal("break_glass_account", await Code(directGrant));
        var req = await Ok<BreakGlassActivationDto>(await a.PostAsJsonAsync($"/v1/break-glass/{bgId}/requests",
            new BreakGlassRequest([Role.SecurityApprover], "IdP outage, approver needed for incident INC-77"), Json));
        Assert.Equal("pending", req.Status);
        var same = await a.PostAsJsonAsync($"/v1/break-glass/requests/{req.Id}/approve", new BreakGlassDecisionRequest("approving my own request"), Json);
        Assert.Equal("same_admin", await Code(same));
        var on = await Ok<BreakGlassActivationDto>(await b.PostAsJsonAsync($"/v1/break-glass/requests/{req.Id}/approve",
            new BreakGlassDecisionRequest("confirmed incident INC-77 by phone"), Json));
        Assert.Equal("active", on.Status);
        Assert.InRange((on.ExpiresAt!.Value - on.ApprovedAt!.Value).TotalHours, 3.99, 4.01);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM security_events WHERE type = 'break_glass_enabled' AND details->>'user_id' = @u",
            ("u", bgId.ToString())));

        var me = await Ok<MeDto>(await bg.GetAsync("/v1/me"));
        Assert.Contains(Role.SecurityApprover, me.Roles);
        // An action under the account is flagged in audit.
        var draft = await Ok<NoticeTemplateDto>(await (await UserAsync(Role.SecurityAdmin)).PostAsJsonAsync("/v1/notice-templates",
            new CreateNoticeTemplateRequest("bg-" + Guid.NewGuid().ToString("N")[..6], "administrative", "Service notice for {asset_id}.", "incident wording"), Json));
        await Ok<NoticeTemplateDto>(await bg.PostAsJsonAsync($"/v1/notice-templates/{draft.Id}/publish", new PolicyActionRequest("incident INC-77 notice"), Json));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM audit_events WHERE actor_id = @u AND action = 'notice_template.published' AND break_glass",
            ("u", bgId.ToString())));

        await SqlAsync("UPDATE break_glass_activations SET expires_at = now() - interval '1 minute' WHERE id = @id", ("id", req.Id));
        Assert.Equal(HttpStatusCode.Forbidden, (await bg.GetAsync("/v1/me")).StatusCode); // expired after 4 h
    }

    [Fact]
    public async Task Recovery_cases_are_human_records_with_append_only_notes()
    {
        var dev = await DispatchedAsync();
        var finance = await UserAsync(Role.Finance);
        var before = await ScalarAsync("SELECT count(*) FROM commands WHERE device_id = @d", ("d", dev.Id));
        var c = await Ok<RecoveryCaseDto>(await finance.PostAsJsonAsync("/v1/recovery-cases",
            new CreateRecoveryCaseRequest(dev.Id, null, "FIN-OD-0042", "customer unreachable for 30 days"), Json));
        Assert.NotNull(c.ContractId); // defaults to the active contract
        await Ok<RecoveryNoteDto>(await finance.PostAsJsonAsync($"/v1/recovery-cases/{c.Id}/notes", new RecoveryNoteRequest("Called customer, no answer."), Json));
        var noDisposition = await finance.PostAsJsonAsync($"/v1/recovery-cases/{c.Id}/status", new RecoveryStatusRequest("closed", null, "customer paid in full"), Json);
        Assert.Equal("disposition_required", await Code(noDisposition));
        var closed = await Ok<RecoveryCaseDto>(await finance.PostAsJsonAsync($"/v1/recovery-cases/{c.Id}/status",
            new RecoveryStatusRequest("closed", "resolved_with_customer", "customer paid in full"), Json));
        Assert.Equal("closed", closed.Status);
        var detail = await Ok<RecoveryCaseDto>(await (await UserAsync(Role.Auditor)).GetAsync($"/v1/recovery-cases/{c.Id}"));
        Assert.Equal(2, detail.Notes!.Count);
        Assert.Equal(before, await ScalarAsync("SELECT count(*) FROM commands WHERE device_id = @d", ("d", dev.Id)));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => SqlAsync("UPDATE recovery_case_notes SET body = 'edited' WHERE case_id = @c", ("c", c.Id)));
    }
}
