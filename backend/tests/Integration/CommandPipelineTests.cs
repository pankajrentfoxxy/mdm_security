using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rdc.Contracts;
using Rdc.Modules.Commands;
using Rdc.Platform.Crypto;

namespace Rdc.IntegrationTests;

/// <summary>RDC-005 / RDC-007: command pipeline, approvals, signing, delivery, receipts, results, expiry, policies.</summary>
public sealed class CommandPipelineTests(RdcFixture f)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private sealed record Device(Guid Id, X509Certificate2 Cert, ECDsa Key, IReadOnlyList<SigningKeyDto> SigningKeys, HttpClient Agent);

    private static async Task<T> Ok<T>(HttpResponseMessage r)
    {
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
        return (await r.Content.ReadFromJsonAsync<T>(Json))!;
    }

    private static async Task<string?> Code(HttpResponseMessage r) =>
        (await r.Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("code", out var c) ? c.GetString() : null;

    private async Task<HttpClient> UserAsync(params Role[] roles)
    {
        var sub = RdcFixture.NewSub();
        await f.SeedUserAsync(sub, roles);
        return f.Client(sub, autoIdempotency: true);
    }

    private async Task SqlAsync(string sql, params (string, object)[] p)
    {
        await using var c = new NpgsqlConnection(f.SuperCs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in p) cmd.Parameters.AddWithValue(n, v);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<long> ScalarAsync(string sql, params (string, object)[] p)
    {
        await using var c = new NpgsqlConnection(f.SuperCs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in p) cmd.Parameters.AddWithValue(n, v);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private async Task<Device> EnrolledAsync(bool businessCritical = false)
    {
        var op = await UserAsync(Role.Operations);
        var serial = "SN" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var d = await Ok<DeviceListItemDto>(await op.PostAsJsonAsync("/v1/devices",
            new RegisterDeviceRequest("RF-" + Guid.NewGuid().ToString("N")[..8], serial, "Dell Inc.", "Latitude 5420", businessCritical,
                businessCritical ? "customer runs payroll on it" : null), Json));
        var token = (await Ok<EnrollmentTokenDto>(await op.PostAsync($"/v1/devices/{d.Id}/enrollment-tokens", null))).Token;
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest("CN=rdc-agent", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();
        var e = await Ok<EnrollResponse>(await f.Client().PostAsJsonAsync("/v1/devices/enroll",
            new EnrollRequest(token, csr, serial, "Dell Inc.", "Latitude 5420", "tpm", "1.0.0"), Json));
        var cert = X509Certificate2.CreateFromPem(e.CertificatePem);
        return new Device(d.Id, cert, key, e.CommandSigningKeys, f.AgentClient(cert));
    }

    /// <summary>Enrolled + QC passed + dispatched on an active contract of a customer with the given lock flag.</summary>
    private async Task<Device> DispatchedAsync(bool lockAllowed = true, bool businessCritical = false)
    {
        var dev = await EnrolledAsync(businessCritical);
        await SqlAsync("UPDATE devices SET lifecycle_state = 'qc_passed' WHERE id = @id", ("id", dev.Id));
        var op = await UserAsync(Role.Operations);
        var cust = await Ok<CustomerDto>(await op.PostAsJsonAsync("/v1/customers",
            new CreateCustomerRequest("C-" + Guid.NewGuid().ToString("N")[..8], "Acme Pvt Ltd", "rdc_only", "it@acme.test", "pilot customer onboarding"), Json));
        Assert.False(cust.LockAllowed); // default deny (D4)
        if (lockAllowed)
        {
            var approver = await UserAsync(Role.SecurityApprover);
            await Ok<CustomerDto>(await approver.PutAsJsonAsync($"/v1/customers/{cust.Id}/flags",
                new CustomerFlagsRequest(true, true, true, "signed MSA clause 7.2 allows lock"), Json));
        }
        var contract = await Ok<ContractDto>(await op.PostAsJsonAsync($"/v1/customers/{cust.Id}/contracts",
            new CreateContractRequest("K-" + Guid.NewGuid().ToString("N")[..8], "active", null, null, null, null, "contract from CRM export"), Json));
        await Ok<AssignmentDto>(await op.PostAsJsonAsync($"/v1/devices/{dev.Id}/assignments",
            new AssignDeviceRequest(contract.Id, "dispatched to customer site"), Json));
        return dev;
    }

    private static JsonObject Sign(JsonObject o, ECDsa key)
    {
        var bytes = Encoding.UTF8.GetBytes(Jcs.Canonicalize(o.ToJsonString()));
        o["signature"] = Convert.ToBase64String(key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        return o;
    }

    private static JsonObject Receipt(Guid commandId, Device d) => Sign(new JsonObject
    {
        ["command_id"] = commandId.ToString(), ["device_id"] = d.Id.ToString(), ["kind"] = "receipt", ["at"] = DateTimeOffset.UtcNow.ToString("O"),
    }, d.Key);

    private static JsonObject Result(Guid commandId, Device d, string code = "ok") => Sign(new JsonObject
    {
        ["command_id"] = commandId.ToString(), ["device_id"] = d.Id.ToString(), ["kind"] = "result", ["outcome"] = code == "ok" ? "executed" : "failed",
        ["result_code"] = code, ["detail"] = null, ["at"] = DateTimeOffset.UtcNow.ToString("O"),
    }, d.Key);

    private static async Task<IReadOnlyList<JsonObject>> PollAsync(Device d, int wait = 0) =>
        (await Ok<AgentCommandsResponse>(await d.Agent.GetAsync($"/v1/agents/commands?wait={wait}"))).Commands;

    private static Task<HttpResponseMessage> RequestAsync(HttpClient c, Guid deviceId, string type, bool ack = false, int? expires = null) =>
        c.PostAsJsonAsync($"/v1/devices/{deviceId}/commands",
            new CreateCommandRequest(type, null, "customer reported device lost at airport", expires, ack), Json);

    [Fact]
    public async Task Lock_needs_an_independent_approver_and_succeeds_only_on_the_signed_result()
    {
        var dev = await DispatchedAsync();
        var requester = await UserAsync(Role.SecurityAdmin, Role.SecurityApprover); // holds approve too: SoD must still block self-approval
        var approver = await UserAsync(Role.SecurityApprover);

        var cmd = await Ok<CommandDto>(await RequestAsync(requester, dev.Id, "session_lock"));
        Assert.Equal("awaiting_approval", cmd.State);
        Assert.Equal(1, cmd.ApprovalsRequired);
        Assert.Empty(await PollAsync(dev)); // nothing leaves before approval

        var self = await requester.PostAsJsonAsync($"/v1/commands/{cmd.Id}/approvals", new ApprovalRequest("approved", null), Json);
        Assert.Equal(HttpStatusCode.Forbidden, self.StatusCode);
        Assert.Equal("self_approval", await Code(self));

        var approved = await Ok<CommandDto>(await approver.PostAsJsonAsync($"/v1/commands/{cmd.Id}/approvals", new ApprovalRequest("approved", "verified with customer"), Json));
        Assert.Equal("queued", approved.State);
        var again = await approver.PostAsJsonAsync($"/v1/commands/{cmd.Id}/approvals", new ApprovalRequest("approved", null), Json);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);

        // The envelope is signed by the command key the device pinned at enrollment, for this device and certificate only.
        var env = Assert.Single(await PollAsync(dev));
        Assert.Equal(cmd.Id.ToString(), env["command_id"]!.GetValue<string>());
        Assert.Equal(dev.Id.ToString(), env["device_id"]!.GetValue<string>());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(dev.Cert.RawData)), env["cert_thumbprint"]!.GetValue<string>(), ignoreCase: true);
        Assert.Equal(cmd.CorrelationId.ToString(), env["correlation_id"]!.GetValue<string>());
        var sig = Convert.FromBase64String(env["signature"]!.GetValue<string>());
        var unsigned = env.DeepClone().AsObject();
        unsigned.Remove("signature");
        var pinned = dev.SigningKeys.Single(k => k.KeyId == env["key_id"]!.GetValue<string>());
        using var pub = ECDsa.Create();
        pub.ImportSubjectPublicKeyInfo(Convert.FromBase64String(pinned.PublicKeySpki), out _);
        Assert.True(pub.VerifyData(Encoding.UTF8.GetBytes(Jcs.Canonicalize(unsigned.ToJsonString())), sig, HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence));

        // Receipt and execution are recorded separately.
        await Ok<JsonObject>(await dev.Agent.PostAsJsonAsync($"/v1/agents/commands/{cmd.Id}/receipt", Receipt(cmd.Id, dev)));
        var delivered = await Ok<CommandDetailDto>(await approver.GetAsync($"/v1/commands/{cmd.Id}"));
        Assert.Equal("delivered", delivered.Command.State);
        Assert.NotNull(delivered.Command.DeliveredAt);
        Assert.Null(delivered.Command.ExecutedAt);
        Assert.NotNull(delivered.Receipt);
        Assert.Empty(await PollAsync(dev)); // not redelivered

        await Ok<JsonObject>(await dev.Agent.PostAsJsonAsync($"/v1/agents/commands/{cmd.Id}/result", Result(cmd.Id, dev)));
        await Ok<JsonObject>(await dev.Agent.PostAsJsonAsync($"/v1/agents/commands/{cmd.Id}/result", Result(cmd.Id, dev))); // re-send is idempotent
        var done = await Ok<CommandDetailDto>(await approver.GetAsync($"/v1/commands/{cmd.Id}"));
        Assert.Equal("executed", done.Command.State);
        Assert.Equal("ok", done.Command.ResultCode);
        Assert.NotNull(done.Command.ExecutedAt);
        Assert.Equal(["requested", "policy_checked", "awaiting_approval", "approved", "queued", "delivered", "executed"],
            done.Transitions.Select(t => t.To).ToArray());
        Assert.Single(done.Approvals);

        // One correlation ID joins every audit event of the command.
        Assert.Equal(7, await ScalarAsync("SELECT count(*) FROM audit_events WHERE correlation_id = @c AND action LIKE 'command.%'", ("c", cmd.CorrelationId)));
        Assert.True(await ScalarAsync("SELECT count(*) FROM approvals WHERE command_id = @c", ("c", cmd.Id)) == 1);
    }

    [Fact]
    public async Task Policy_check_refuses_and_records_without_customer_consent_or_business_critical_ack()
    {
        var admin = await UserAsync(Role.SecurityAdmin);

        var noConsent = await DispatchedAsync(lockAllowed: false);
        var r = await RequestAsync(admin, noConsent.Id, "session_lock");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        Assert.Equal("policy_denied", await Code(r));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM commands WHERE device_id = @d AND state = 'rejected' AND result_code = 'lock_not_allowed'",
            ("d", noConsent.Id)));

        var critical = await DispatchedAsync(businessCritical: true);
        r = await RequestAsync(admin, critical.Id, "session_lock");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        Assert.Equal("awaiting_approval", (await Ok<CommandDto>(await RequestAsync(admin, critical.Id, "session_lock", ack: true))).State);

        var notOnRental = await EnrolledAsync();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await RequestAsync(admin, notOnRental.Id, "session_lock")).StatusCode);
    }

    [Fact]
    public async Task Catalogue_and_roles_gate_requests()
    {
        var dev = await DispatchedAsync();
        var itSupport = await UserAsync(Role.ItSupport);
        var ops = await UserAsync(Role.Operations);
        var admin = await UserAsync(Role.SecurityAdmin);

        Assert.Equal(HttpStatusCode.Forbidden, (await RequestAsync(itSupport, dev.Id, "session_lock")).StatusCode); // sensitive needs Security Admin
        Assert.Equal(HttpStatusCode.Forbidden, (await RequestAsync(ops, dev.Id, "refresh_inventory")).StatusCode); // Operations requests nothing
        var wipe = await RequestAsync(admin, dev.Id, "wipe_device");
        Assert.Equal(HttpStatusCode.NotImplemented, wipe.StatusCode);
        Assert.Equal("not_supported", await Code(wipe));
        Assert.Equal(HttpStatusCode.NotImplemented, (await RequestAsync(admin, dev.Id, "show_notice")).StatusCode);
        Assert.Equal("unknown_command_type", await Code(await RequestAsync(admin, dev.Id, "format_c")));
        var shortReason = await admin.PostAsJsonAsync($"/v1/devices/{dev.Id}/commands", new CreateCommandRequest("refresh_inventory", null, "because", null), Json);
        Assert.Equal("reason_required", await Code(shortReason));
        var unknownField = await admin.PostAsync($"/v1/devices/{dev.Id}/commands",
            new StringContent("""{"type":"refresh_inventory","reason":"inventory looks stale","run_as":"system"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, unknownField.StatusCode);

        var routine = await Ok<CommandDto>(await RequestAsync(itSupport, dev.Id, "refresh_inventory"));
        Assert.Equal("queued", routine.State); // standard: no approval
        Assert.Equal(0, routine.ApprovalsRequired);
    }

    [Fact]
    public async Task Offline_device_receives_a_queued_command_only_after_reconnect_and_only_before_expiry()
    {
        var dev = await DispatchedAsync();
        var it = await UserAsync(Role.ItSupport);
        var early = await Ok<CommandDto>(await RequestAsync(it, dev.Id, "collect_health"));
        var late = await Ok<CommandDto>(await RequestAsync(it, dev.Id, "refresh_inventory", expires: 300));

        // Device is offline: nothing is pushed; the heartbeat on reconnect hints that commands are waiting.
        var hb = await Ok<HeartbeatResponse>(await dev.Agent.PostAsJsonAsync("/v1/agents/heartbeat", new JsonObject
        {
            ["schema_version"] = 1, ["agent_version"] = "1.0.0", ["os_edition"] = "Windows 11 Pro", ["os_build"] = "10.0.22631.4460",
            ["uptime_s"] = 60, ["power_source"] = "ac", ["battery_percent"] = 88, ["network_type"] = "wifi", ["service_health"] = "healthy",
            ["policy_version_applied"] = null, ["agent_clock"] = DateTimeOffset.UtcNow.ToString("O"),
        }));
        Assert.True(hb.PendingCommands);

        // Time passes beyond the short command's expiry while the device stays offline.
        var job = f.Factory.Services.GetRequiredService<ExpiryJob>();
        Assert.True(await job.RunOnceAsync(DateTimeOffset.UtcNow.AddMinutes(10), CancellationToken.None) >= 1);

        var delivered = await PollAsync(dev);
        Assert.Equal([early.Id.ToString()], delivered.Select(e => e["command_id"]!.GetValue<string>()).ToArray());
        var tooLate = await dev.Agent.PostAsJsonAsync($"/v1/agents/commands/{late.Id}/receipt", Receipt(late.Id, dev));
        Assert.Equal(HttpStatusCode.Conflict, tooLate.StatusCode); // agent must not execute
        var expired = await Ok<CommandDetailDto>(await it.GetAsync($"/v1/commands/{late.Id}"));
        Assert.Equal("expired", expired.Command.State);
        Assert.Equal("not_delivered_before_expiry", expired.Command.ResultCode);
    }

    [Fact]
    public async Task Long_poll_wakes_when_a_command_is_dispatched()
    {
        var dev = await DispatchedAsync();
        var it = await UserAsync(Role.ItSupport);
        var sw = Stopwatch.StartNew();
        var poll = PollAsync(dev, wait: 20);
        await Task.Delay(500);
        var cmd = await Ok<CommandDto>(await RequestAsync(it, dev.Id, "refresh_policy"));
        var got = await poll;
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"poll took {sw.Elapsed}");
        Assert.Equal(cmd.Id.ToString(), Assert.Single(got)["command_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Forged_acks_are_refused_and_signed_agent_rejections_fail_the_command()
    {
        var dev = await DispatchedAsync();
        var other = await DispatchedAsync();
        var it = await UserAsync(Role.ItSupport);
        var cmd = await Ok<CommandDto>(await RequestAsync(it, dev.Id, "refresh_inventory"));

        var forged = Receipt(cmd.Id, dev);
        forged["at"] = DateTimeOffset.UtcNow.AddMinutes(1).ToString("O"); // tampered after signing
        var r = await dev.Agent.PostAsJsonAsync($"/v1/agents/commands/{cmd.Id}/receipt", forged);
        Assert.Equal("bad_signature", await Code(r));
        Assert.True(await ScalarAsync("SELECT count(*) FROM security_events WHERE device_id = @d AND type = 'signature_mismatch'", ("d", dev.Id)) >= 1);

        // Another device cannot acknowledge this device's command.
        var wrong = await other.Agent.PostAsJsonAsync($"/v1/agents/commands/{cmd.Id}/receipt", Receipt(cmd.Id, other));
        Assert.Equal(HttpStatusCode.NotFound, wrong.StatusCode);

        // The device refuses the command (e.g. replay) with a signed security event: the command fails instead of being redelivered.
        var ev = Sign(new JsonObject
        {
            ["event_id"] = Guid.NewGuid().ToString(), ["device_id"] = dev.Id.ToString(), ["type"] = "replay_rejected",
            ["occurred_at"] = DateTimeOffset.UtcNow.ToString("O"), ["command_id"] = cmd.Id.ToString(), ["key_id"] = null, ["reason"] = "nonce_seen",
        }, dev.Key);
        Assert.Equal(HttpStatusCode.Accepted, (await dev.Agent.PostAsJsonAsync("/v1/security-events", ev)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await dev.Agent.PostAsJsonAsync("/v1/security-events", ev)).StatusCode); // re-send
        var failed = await Ok<CommandDetailDto>(await it.GetAsync($"/v1/commands/{cmd.Id}"));
        Assert.Equal("failed", failed.Command.State);
        Assert.Equal("agent_rejected", failed.Command.ResultCode);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM security_events WHERE device_id = @d AND type = 'replay_rejected'", ("d", dev.Id)));
    }

    [Fact]
    public async Task Cancel_withdraws_before_delivery_only()
    {
        var dev = await DispatchedAsync();
        var it = await UserAsync(Role.ItSupport);
        var stranger = await UserAsync(Role.ItSupport);
        var a = await Ok<CommandDto>(await RequestAsync(it, dev.Id, "refresh_inventory"));
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.PostAsJsonAsync($"/v1/commands/{a.Id}/cancel", new CancelCommandRequest("not mine to cancel"), Json)).StatusCode);
        Assert.Equal("cancelled", (await Ok<CommandDto>(await it.PostAsJsonAsync($"/v1/commands/{a.Id}/cancel", new CancelCommandRequest("raised against wrong device"), Json))).State);
        Assert.Empty(await PollAsync(dev));

        var b = await Ok<CommandDto>(await RequestAsync(it, dev.Id, "refresh_inventory"));
        await Ok<JsonObject>(await dev.Agent.PostAsJsonAsync($"/v1/agents/commands/{b.Id}/receipt", Receipt(b.Id, dev)));
        var late = await it.PostAsJsonAsync($"/v1/commands/{b.Id}/cancel", new CancelCommandRequest("changed my mind later"), Json);
        Assert.Equal("already_delivered", await Code(late));
    }

    [Fact]
    public async Task Policies_need_a_second_person_to_publish_and_reach_devices_via_heartbeat()
    {
        var dev = await DispatchedAsync();
        var author = await UserAsync(Role.SecurityAdmin, Role.SecurityApprover);
        var publisher = await UserAsync(Role.SecurityApprover);
        var draft = await Ok<PolicyDto>(await author.PostAsJsonAsync("/v1/policies",
            new CreatePolicyRequest("pilot-heartbeat", "device", dev.Id, new PolicySettingsDto(420, null), "canary", "pilot devices report more often"), Json));
        Assert.Equal("draft", draft.Status);
        Assert.Equal("invalid_policy", await Code(await author.PostAsJsonAsync("/v1/policies",
            new CreatePolicyRequest("bad", "global", null, new PolicySettingsDto(60, null), "canary", "far too chatty heartbeat"), Json)));

        var self = await author.PostAsJsonAsync($"/v1/policies/{draft.Id}/publish", new PolicyActionRequest("publishing my own draft"), Json);
        Assert.Equal("self_publish", await Code(self));
        var pub = await Ok<PolicyDto>(await publisher.PostAsJsonAsync($"/v1/policies/{draft.Id}/publish", new PolicyActionRequest("reviewed and approved"), Json));
        Assert.Equal("published", pub.Status);
        Assert.True(pub.Version > 0);

        var hb = await Ok<HeartbeatResponse>(await dev.Agent.PostAsJsonAsync("/v1/agents/heartbeat", new JsonObject
        {
            ["schema_version"] = 1, ["agent_version"] = "1.0.0", ["os_edition"] = "Windows 11 Pro", ["os_build"] = "10.0.22631.4460",
            ["uptime_s"] = 60, ["power_source"] = "ac", ["battery_percent"] = 88, ["network_type"] = "wifi", ["service_health"] = "healthy",
            ["policy_version_applied"] = null, ["agent_clock"] = DateTimeOffset.UtcNow.ToString("O"),
        }));
        Assert.Equal(420, hb.NextIntervalSeconds);
        Assert.True(hb.PolicyVersion >= pub.Version);

        // Lock disabled by a published policy overrides the customer's consent.
        var lockOff = await Ok<PolicyDto>(await author.PostAsJsonAsync("/v1/policies",
            new CreatePolicyRequest("no-lock", "device", dev.Id, new PolicySettingsDto(null, false), "canary", "device under legal hold"), Json));
        await Ok<PolicyDto>(await publisher.PostAsJsonAsync($"/v1/policies/{lockOff.Id}/publish", new PolicyActionRequest("legal asked for it"), Json));
        var r = await RequestAsync(author, dev.Id, "session_lock");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);

        var fleet = await Ok<FleetSummaryDto>(await publisher.GetAsync("/v1/fleet/summary"));
        Assert.True(fleet.PolicyVersion >= 2);
        Assert.True(fleet.Total >= 1);
    }
}
