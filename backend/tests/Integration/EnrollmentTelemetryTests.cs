using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rdc.Contracts;
using Rdc.Modules.Devices;

namespace Rdc.IntegrationTests;

/// <summary>RDC-001..004: register → token → enroll (CSR) → mTLS heartbeat/inventory → QC sign-off, plus the failure paths.</summary>
public sealed class EnrollmentTelemetryTests(RdcFixture f)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private sealed record Enrolled(Guid DeviceId, string Serial, X509Certificate2 Cert, ECDsa Key);

    private static string NewSerial() => "SN" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();

    private static string Csr(out ECDsa key)
    {
        key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new CertificateRequest("CN=rdc-agent", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();
    }

    private async Task<HttpClient> OperatorAsync()
    {
        var sub = RdcFixture.NewSub();
        await f.SeedUserAsync(sub, Role.Operations);
        return f.Client(sub, autoIdempotency: true);
    }

    private static async Task<string?> Code(HttpResponseMessage r) =>
        (await r.Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("code", out var c) ? c.GetString() : null;

    private static async Task<T> Ok<T>(HttpResponseMessage r)
    {
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
        return (await r.Content.ReadFromJsonAsync<T>(Json))!;
    }

    private static async Task<DeviceListItemDto> RegisterAsync(HttpClient op, string serial) =>
        await Ok<DeviceListItemDto>(await op.PostAsJsonAsync("/v1/devices",
            new RegisterDeviceRequest("RF-" + Guid.NewGuid().ToString("N")[..8], serial, "Dell Inc.", "Latitude 5420", false, null), Json));

    private static async Task<string> TokenAsync(HttpClient op, Guid deviceId) =>
        (await Ok<EnrollmentTokenDto>(await op.PostAsync($"/v1/devices/{deviceId}/enrollment-tokens", null))).Token;

    private Task<HttpResponseMessage> EnrollRaw(string token, string serial, string? csr = null) =>
        f.Client().PostAsJsonAsync("/v1/devices/enroll",
            new EnrollRequest(token, csr ?? Csr(out _), serial, "Dell Inc.", "Latitude 5420", "tpm", "1.0.0"), Json);

    private static JsonObject Signed(JsonObject o, ECDsa key)
    {
        o["signature"] = Convert.ToBase64String(key.SignData(System.Text.Encoding.UTF8.GetBytes(Rdc.Platform.Crypto.Jcs.Canonicalize(o.ToJsonString())),
            HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        return o;
    }

    private async Task<Enrolled> EnrollAsync(HttpClient op)
    {
        var serial = NewSerial();
        var d = await RegisterAsync(op, serial);
        var resp = await Ok<EnrollResponse>(await EnrollRaw(await TokenAsync(op, d.Id), serial, Csr(out var key)));
        return new Enrolled(d.Id, serial, X509Certificate2.CreateFromPem(resp.CertificatePem), key);
    }

    private static JsonObject Heartbeat() => new()
    {
        ["schema_version"] = 1, ["agent_version"] = "1.0.0", ["os_edition"] = "Windows 11 Pro", ["os_build"] = "10.0.22631.4460",
        ["uptime_s"] = 3600, ["power_source"] = "ac", ["battery_percent"] = 88, ["network_type"] = "wifi",
        ["service_health"] = "healthy", ["policy_version_applied"] = null, ["agent_clock"] = DateTimeOffset.UtcNow.ToString("O"),
    };

    private static JsonObject Inventory(string serial) => new()
    {
        ["schema_version"] = 1, ["manufacturer"] = "Dell Inc.", ["model"] = "Latitude 5420", ["serial_number"] = serial,
        ["bios_vendor"] = "Dell Inc.", ["bios_version"] = "1.30.0", ["os_edition"] = "Windows 11 Pro", ["os_build"] = "10.0.22631.4460",
        ["tpm"] = new JsonObject { ["present"] = true, ["version"] = "2.0" }, ["secure_boot"] = "enabled",
        ["cpu"] = "Intel(R) Core(TM) i5-1145G7", ["ram_bytes"] = 17179869184L,
        ["disks"] = new JsonArray(new JsonObject { ["model"] = "PM991", ["size_bytes"] = 256060514304L }),
        ["bitlocker_volumes"] = new JsonArray(new JsonObject { ["mount_point"] = "C:", ["protection"] = "on" }),
        ["domain_joined"] = false, ["entra_joined"] = false, ["mdm_enrolled"] = false, ["user_logged_on"] = true,
    };

    private async Task<long> SecurityEventCountAsync(string type, string thumbprintOrDevice)
    {
        await using var c = new NpgsqlConnection(f.SuperCs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM security_events WHERE type = @t AND (details::text LIKE @x OR device_id::text = @x)", c);
        cmd.Parameters.AddWithValue("t", type);
        cmd.Parameters.AddWithValue("x", thumbprintOrDevice.Contains('-') ? thumbprintOrDevice : $"%{thumbprintOrDevice}%");
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task SqlAsync(string sql, params (string, object)[] p)
    {
        await using var c = new NpgsqlConnection(f.SuperCs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in p) cmd.Parameters.AddWithValue(n, v);
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Full_provisioning_flow_reaches_qc_passed()
    {
        var op = await OperatorAsync();
        var e = await EnrollAsync(op);
        // ADR-0016: the certificate names its tenant and chains through that tenant's intermediate.
        Assert.Equal($"CN={e.DeviceId}, OU=RDC Device, O=tenant:{RdcFixture.RentFoxxy}", e.Cert.Subject);

        // QC cannot pass before a heartbeat.
        var early = await op.PostAsJsonAsync($"/v1/devices/{e.DeviceId}/qc-signoff", new QcSignOffRequest("Checked keyboard and screen."), Json);
        Assert.Equal("qc_heartbeat_missing", await Code(early));

        var agent = f.AgentClient(e.Cert);
        var hb = await Ok<HeartbeatResponse>(await agent.PostAsJsonAsync("/v1/agents/heartbeat", Heartbeat()));
        Assert.Equal(600, hb.NextIntervalSeconds);
        Assert.False(hb.PendingCommands);
        var inv = await agent.PostAsJsonAsync("/v1/agents/inventory", Inventory(e.Serial));
        Assert.Equal(HttpStatusCode.Accepted, inv.StatusCode);

        var detail = await Ok<DeviceDetailDto>(await op.GetAsync($"/v1/devices/{e.DeviceId}"));
        Assert.Equal("online", detail.Presence);
        Assert.Equal("provisioning", detail.LifecycleState);
        Assert.Equal("tpm", detail.Enrollment!.KeyProtection);
        Assert.True(detail.LatestHeartbeat!.OsSupported);
        Assert.Equal("2.0", detail.HardwareRevision!.TpmVersion);
        Assert.Equal("Latitude 5420", detail.LatestInventory!["model"]!.GetValue<string>());
        Assert.True(detail.Qc.CertificateOk && detail.Qc.HeartbeatOk);

        // QC needs the test notice too: certificate OK, heartbeat OK, test notice OK (signed ack).
        Assert.Equal("not_sent", detail.Qc.TestNotice);
        var noNotice = await op.PostAsJsonAsync($"/v1/devices/{e.DeviceId}/qc-signoff", new QcSignOffRequest("Checked keyboard and screen."), Json);
        Assert.Equal("qc_test_notice_missing", await Code(noNotice));
        var notice = await Ok<CommandDto>(await op.PostAsync($"/v1/devices/{e.DeviceId}/qc/test-notice", null));
        var polled = await Ok<AgentCommandsResponse>(await agent.GetAsync("/v1/agents/commands?wait=0"));
        var env = Assert.Single(polled.Commands);
        Assert.Equal("qc_test", env["payload"]!["category"]!.GetValue<string>());
        var at = DateTimeOffset.UtcNow.ToString("O");
        await Ok<JsonObject>(await agent.PostAsJsonAsync($"/v1/agents/commands/{notice.Id}/receipt", Signed(new JsonObject
        {
            ["command_id"] = notice.Id.ToString(), ["device_id"] = e.DeviceId.ToString(), ["kind"] = "receipt", ["at"] = at,
        }, e.Key)));
        Assert.Equal("pending", (await Ok<DeviceDetailDto>(await op.GetAsync($"/v1/devices/{e.DeviceId}"))).Qc.TestNotice);
        await Ok<JsonObject>(await agent.PostAsJsonAsync($"/v1/agents/commands/{notice.Id}/result", Signed(new JsonObject
        {
            ["command_id"] = notice.Id.ToString(), ["device_id"] = e.DeviceId.ToString(), ["kind"] = "result", ["outcome"] = "executed",
            ["result_code"] = "ok", ["detail"] = null, ["shown_at"] = at, ["at"] = at,
        }, e.Key)));

        var qc = await Ok<QcStatusDto>(await op.PostAsJsonAsync($"/v1/devices/{e.DeviceId}/qc-signoff", new QcSignOffRequest("Checked keyboard and screen."), Json));
        Assert.NotNull(qc.SignedOffAt);
        Assert.Equal("ok", qc.TestNotice);
        Assert.Equal("qc_passed", (await Ok<DeviceDetailDto>(await op.GetAsync($"/v1/devices/{e.DeviceId}"))).LifecycleState);

        var timeline = await Ok<List<HeartbeatBucketDto>>(await op.GetAsync($"/v1/devices/{e.DeviceId}/heartbeats?hours=24"));
        Assert.Equal(24, timeline.Count);
        Assert.Equal(1, timeline[^1].Received);
        Assert.Equal(6, timeline[^1].Expected);

        // Enrollment is audited as the agent, not the technician.
        var audit = await Ok<Page<AuditEventDto>>(await f.Client(await AuditorAsync()).GetAsync($"/v1/audit-events?target_id={e.DeviceId}&limit=50"));
        var enrolled = Assert.Single(audit.Items, a => a.Action == "device.enrolled");
        Assert.Equal("agent", enrolled.ActorType);
        Assert.Contains(audit.Items, a => a.Action == "device.qc_passed");
    }

    private async Task<string> AuditorAsync()
    {
        var sub = RdcFixture.NewSub();
        await f.SeedUserAsync(sub, Role.Auditor);
        return sub;
    }

    [Fact]
    public async Task Token_is_single_use_and_older_tokens_are_invalidated()
    {
        var op = await OperatorAsync();
        var serial = NewSerial();
        var d = await RegisterAsync(op, serial);
        var first = await TokenAsync(op, d.Id);
        var second = await TokenAsync(op, d.Id);

        Assert.Equal("enrollment_token_expired", await Code(await EnrollRaw(first, serial)));
        Assert.Equal(HttpStatusCode.Created, (await EnrollRaw(second, serial)).StatusCode);
        Assert.Equal("enrollment_token_used", await Code(await EnrollRaw(second, serial)));
        Assert.Equal("enrollment_token_invalid", await Code(await EnrollRaw("not-a-token", serial)));
    }

    [Fact]
    public async Task Expired_token_is_rejected()
    {
        var op = await OperatorAsync();
        var serial = NewSerial();
        var d = await RegisterAsync(op, serial);
        var token = await TokenAsync(op, d.Id);
        await SqlAsync("UPDATE enrollment_tokens SET expires_at = now() - interval '1 minute' WHERE device_id = @d", ("d", d.Id));
        Assert.Equal("enrollment_token_expired", await Code(await EnrollRaw(token, serial)));
    }

    [Fact]
    public async Task Serial_and_asset_conflicts_are_rejected()
    {
        var op = await OperatorAsync();
        var serial = NewSerial();
        var d = await RegisterAsync(op, serial);

        var dupSerial = await op.PostAsJsonAsync("/v1/devices", new RegisterDeviceRequest("RF-OTHER-" + serial, serial.ToLowerInvariant(), "Dell", "X", false, null), Json);
        Assert.Equal("serial_conflict", await Code(dupSerial));
        var dupAsset = await op.PostAsJsonAsync("/v1/devices", new RegisterDeviceRequest(d.RentfoxxyAssetId, NewSerial(), "Dell", "X", false, null), Json);
        Assert.Equal("asset_conflict", await Code(dupAsset));

        // BIOS serial differs from the registered serial: refused, and the token stays usable for the right machine.
        var token = await TokenAsync(op, d.Id);
        Assert.Equal("serial_conflict", await Code(await EnrollRaw(token, NewSerial())));
        Assert.Equal(HttpStatusCode.Created, (await EnrollRaw(token, serial)).StatusCode);

        // Second enrollment of the same asset needs the re-enroll flow.
        var again = await EnrollRaw(await TokenAsync(op, d.Id), serial);
        Assert.Equal("asset_conflict", await Code(again));
    }

    [Fact]
    public async Task Weak_or_malformed_csr_is_rejected()
    {
        var op = await OperatorAsync();
        var serial = NewSerial();
        var d = await RegisterAsync(op, serial);
        var token = await TokenAsync(op, d.Id);
        using var rsa = RSA.Create(1024);
        var weak = new CertificateRequest("CN=x", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSigningRequestPem();
        Assert.Equal("csr_rejected", await Code(await EnrollRaw(token, serial, weak)));
        Assert.Equal("csr_rejected", await Code(await EnrollRaw(token, serial, "-----BEGIN CERTIFICATE REQUEST-----\nAAAA\n-----END CERTIFICATE REQUEST-----")));
    }

    [Fact]
    public async Task Unknown_telemetry_fields_are_rejected_and_not_stored()
    {
        var op = await OperatorAsync();
        var e = await EnrollAsync(op);
        var agent = f.AgentClient(e.Cert);

        var hb = Heartbeat();
        hb["wifi_ssid"] = "HomeNetwork";
        var r = await agent.PostAsJsonAsync("/v1/agents/heartbeat", hb);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal("unknown_field", await Code(r));
        Assert.DoesNotContain("HomeNetwork", await r.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var inv = Inventory(e.Serial);
        ((JsonObject)inv["tpm"]!)["ek_public"] = "abc";
        Assert.Equal("unknown_field", await Code(await agent.PostAsJsonAsync("/v1/agents/inventory", inv)));

        var bad = Heartbeat();
        bad["power_source"] = "solar";
        Assert.Equal("invalid_telemetry", await Code(await agent.PostAsJsonAsync("/v1/agents/heartbeat", bad)));

        var detail = await Ok<DeviceDetailDto>(await op.GetAsync($"/v1/devices/{e.DeviceId}"));
        Assert.Null(detail.LatestHeartbeat);
        Assert.Null(detail.LatestInventory);
    }

    [Fact]
    public async Task Inventory_is_stored_only_when_changed_and_serial_mismatch_raises_an_alert()
    {
        var op = await OperatorAsync();
        var e = await EnrollAsync(op);
        var agent = f.AgentClient(e.Cert);

        Assert.True((await Ok<JsonElement>(await agent.PostAsJsonAsync("/v1/agents/inventory", Inventory(e.Serial)))).GetProperty("changed").GetBoolean());
        Assert.False((await Ok<JsonElement>(await agent.PostAsJsonAsync("/v1/agents/inventory", Inventory(e.Serial)))).GetProperty("changed").GetBoolean());

        var copied = await agent.PostAsJsonAsync("/v1/agents/inventory", Inventory("OTHERSERIAL1"));
        Assert.Equal("serial_mismatch", await Code(copied));
        Assert.Equal(1, await SecurityEventCountAsync("cert_invalid", e.DeviceId.ToString()));
    }

    [Fact]
    public async Task Unknown_revoked_or_missing_certificates_get_401_and_a_security_event()
    {
        // Not issued by the RDC CA.
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var foreign = new CertificateRequest("CN=imposter", key, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var r = await f.AgentClient(foreign).PostAsJsonAsync("/v1/agents/heartbeat", Heartbeat());
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("cert_invalid", await Code(r));
        Assert.Equal(1, await SecurityEventCountAsync("cert_invalid", foreign.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant()));

        // Issued by RDC, then revoked.
        var op = await OperatorAsync();
        var e = await EnrollAsync(op);
        await SqlAsync("UPDATE enrollments SET status = 'revoked' WHERE device_id = @d", ("d", e.DeviceId));
        var revoked = await f.AgentClient(e.Cert).PostAsJsonAsync("/v1/agents/heartbeat", Heartbeat());
        Assert.Equal("cert_invalid", await Code(revoked));
        Assert.Equal(1, await SecurityEventCountAsync("unenrolled_telemetry", e.Cert.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant()));

        // No certificate at all, or a forged gateway header without the gateway secret.
        Assert.Equal("cert_required", await Code(await f.Client().PostAsJsonAsync("/v1/agents/heartbeat", Heartbeat())));
        var forged = f.Factory.CreateClient();
        forged.DefaultRequestHeaders.Add(RdcFixture.CertHeader, Convert.ToBase64String(e.Cert.RawData));
        Assert.Equal("cert_required", await Code(await forged.PostAsJsonAsync("/v1/agents/heartbeat", Heartbeat())));

        // An admin bearer token is not a device identity.
        var sub = RdcFixture.NewSub();
        await f.SeedUserAsync(sub, Role.TenantAdmin);
        Assert.Equal("cert_required", await Code(await f.Client(sub).PostAsJsonAsync("/v1/agents/heartbeat", Heartbeat())));
    }

    [Fact]
    public async Task Presence_comes_only_from_missed_heartbeats()
    {
        var op = await OperatorAsync();
        var e = await EnrollAsync(op);
        await Ok<HeartbeatResponse>(await f.AgentClient(e.Cert).PostAsJsonAsync("/v1/agents/heartbeat", Heartbeat()));
        var job = f.Factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<PresenceJob>().Single();

        async Task<string> PresenceAfter(TimeSpan ago)
        {
            await SqlAsync("UPDATE devices SET last_seen_at = now() - @ago WHERE id = @d", ("ago", ago), ("d", e.DeviceId));
            await job.RunOnceAsync(DateTimeOffset.UtcNow, CancellationToken.None);
            return (await Ok<DeviceDetailDto>(await op.GetAsync($"/v1/devices/{e.DeviceId}"))).Presence;
        }

        Assert.Equal("online", await PresenceAfter(TimeSpan.FromMinutes(25)));   // < 3 missed intervals
        Assert.Equal("stale", await PresenceAfter(TimeSpan.FromMinutes(31)));
        Assert.Equal("offline", await PresenceAfter(TimeSpan.FromHours(25)));

        // A heartbeat brings it straight back.
        await Ok<HeartbeatResponse>(await f.AgentClient(e.Cert).PostAsJsonAsync("/v1/agents/heartbeat", Heartbeat()));
        Assert.Equal("online", (await Ok<DeviceDetailDto>(await op.GetAsync($"/v1/devices/{e.DeviceId}"))).Presence);
    }

    [Fact]
    public async Task Certificate_renewal_supersedes_the_old_certificate()
    {
        var op = await OperatorAsync();
        var e = await EnrollAsync(op);
        var renewed = await Ok<EnrollResponse>(await f.AgentClient(e.Cert).PostAsJsonAsync("/v1/agents/cert/renew",
            new RenewCertificateRequest(Csr(out _), "software_dpapi"), Json));
        var newCert = X509Certificate2.CreateFromPem(renewed.CertificatePem);

        Assert.Equal("cert_invalid", await Code(await f.AgentClient(e.Cert).PostAsJsonAsync("/v1/agents/heartbeat", Heartbeat())));
        await Ok<HeartbeatResponse>(await f.AgentClient(newCert).PostAsJsonAsync("/v1/agents/heartbeat", Heartbeat()));
        Assert.Equal("software_dpapi", (await Ok<DeviceDetailDto>(await op.GetAsync($"/v1/devices/{e.DeviceId}"))).Enrollment!.KeyProtection);
    }

    [Fact]
    public async Task Queued_heartbeats_fill_the_timeline_but_never_change_presence()
    {
        var op = await OperatorAsync();
        var e = await EnrollAsync(op);
        JsonObject At(DateTimeOffset t) { var h = Heartbeat(); h["agent_clock"] = t.ToString("O"); return h; }
        var now = DateTimeOffset.UtcNow;
        var backlog = new JsonArray(At(now.AddHours(-3)), At(now.AddHours(-2)), At(now.AddHours(-2)), At(now.AddDays(-5)));
        var r = await Ok<JsonElement>(await f.AgentClient(e.Cert).PostAsJsonAsync("/v1/agents/heartbeat/backlog", backlog));
        Assert.Equal(3, r.GetProperty("accepted").GetInt32()); // duplicate dropped; 5-day-old one clamped to 24 h ago

        var detail = await Ok<DeviceDetailDto>(await op.GetAsync($"/v1/devices/{e.DeviceId}"));
        Assert.Null(detail.LastSeenAt);
        Assert.Equal("never_seen", detail.Presence);
        var timeline = await Ok<List<HeartbeatBucketDto>>(await op.GetAsync($"/v1/devices/{e.DeviceId}/heartbeats?hours=48"));
        Assert.Equal(3, timeline.Sum(b => b.Received));

        var bad = new JsonArray(At(now)); ((JsonObject)bad[0]!)["ip_address"] = "10.0.0.1";
        Assert.Equal("unknown_field", await Code(await f.AgentClient(e.Cert).PostAsJsonAsync("/v1/agents/heartbeat/backlog", bad)));
    }

    [Fact]
    public async Task Agent_endpoints_reject_unknown_enroll_fields()
    {
        var body = new JsonObject
        {
            ["enrollment_token"] = "x", ["csr_pem"] = "x", ["serial_number"] = "x", ["manufacturer"] = "x", ["model"] = "x",
            ["key_protection"] = "tpm", ["agent_version"] = "1", ["user_name"] = "someone",
        };
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Client().PostAsJsonAsync("/v1/devices/enroll", body)).StatusCode);
    }
}
