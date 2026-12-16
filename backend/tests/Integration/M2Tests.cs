using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Rdc.Contracts;
using System.Security.Cryptography.X509Certificates;
using Rdc.Platform.Crypto;
using Rdc.Platform.Db;

namespace Rdc.IntegrationTests;

/// <summary>M2: component baselines and posture alerts, alert workflow, lifecycle with verifier, signed updates, rate limits, mass action.</summary>
public sealed class M2Tests(RdcFixture f) : PipelineTestBase(f)
{
    internal static JsonObject InventoryV2(string serial, string ramSerial = "RAM-A1", string bitlocker = "on", string defender = "on") => new()
    {
        ["schema_version"] = 2, ["manufacturer"] = "Dell Inc.", ["model"] = "Latitude 5420", ["serial_number"] = serial,
        ["bios_vendor"] = "Dell Inc.", ["bios_version"] = "1.30.0", ["os_edition"] = "Windows 11 Pro", ["os_build"] = "10.0.22631.4460",
        ["tpm"] = new JsonObject { ["present"] = true, ["version"] = "2.0" }, ["secure_boot"] = "enabled",
        ["cpu"] = "Intel(R) Core(TM) i5-1145G7", ["ram_bytes"] = 17179869184L,
        ["disks"] = new JsonArray(new JsonObject { ["model"] = "PM991", ["size_bytes"] = 256060514304L }),
        ["bitlocker_volumes"] = new JsonArray(new JsonObject { ["mount_point"] = "C:", ["protection"] = bitlocker }),
        ["domain_joined"] = false, ["entra_joined"] = false, ["mdm_enrolled"] = false, ["user_logged_on"] = true,
        ["components"] = new JsonObject
        {
            ["disks"] = new JsonArray(new JsonObject
            {
                ["serial"] = "DISK-1", ["model"] = "PM991", ["size_bytes"] = 256060514304L, ["bus"] = "nvme", ["health"] = "healthy",
            }),
            ["memory"] = new JsonArray(new JsonObject
            {
                ["serial"] = ramSerial, ["slot"] = "DIMM 1", ["capacity_bytes"] = 17179869184L, ["manufacturer"] = "Samsung", ["part_number"] = "M471A2K43",
            }),
            ["batteries"] = new JsonArray(),
            ["baseboard"] = new JsonObject { ["manufacturer"] = "Dell Inc.", ["product"] = "0XYZ", ["serial"] = "BB-1" },
            ["nic_ids"] = new JsonArray(new string('a', 64)),
        },
        ["posture"] = new JsonObject
        {
            ["defender_realtime"] = defender, ["firewall"] = "on", ["last_update_installed_at"] = null, ["local_admin_signed_in"] = false,
            ["last_boot_at"] = null, ["safe_mode"] = false,
        },
    };

    private async Task<(Device Dev, string Serial)> EnrolledWithSerialAsync()
    {
        var dev = await EnrolledAsync();
        var serial = (await Ok<DeviceDetailDto>(await (await UserAsync(Role.Operations)).GetAsync($"/v1/devices/{dev.Id}"))).SerialNumber;
        return (dev, serial);
    }

    private Task<long> EventsAsync(Guid deviceId, string type) =>
        ScalarAsync("SELECT count(*) FROM security_events WHERE device_id = @d AND type = @t", ("d", deviceId), ("t", type));

    [Fact]
    public async Task Swapped_ram_raises_one_component_alert_until_the_baseline_is_accepted()
    {
        var (dev, serial) = await EnrolledWithSerialAsync();
        var first = await dev.Agent.PostAsJsonAsync("/v1/agents/inventory", InventoryV2(serial));
        Assert.True(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());
        var op = await UserAsync(Role.Operations);
        var c = await Ok<DeviceComponentsDto>(await op.GetAsync($"/v1/devices/{dev.Id}/components"));
        Assert.Equal("first_inventory", c.Baseline!.Source);
        Assert.Empty(c.Changes);

        // RAM module swapped: one alert, not repeated while the same difference persists.
        Assert.True((await dev.Agent.PostAsJsonAsync("/v1/agents/inventory", InventoryV2(serial, "RAM-ZZ"))).IsSuccessStatusCode);
        Assert.Equal(1, await EventsAsync(dev.Id, "component_changed"));
        var bumped = InventoryV2(serial, "RAM-ZZ");
        bumped["bios_version"] = "1.31.0";
        Assert.True((await dev.Agent.PostAsJsonAsync("/v1/agents/inventory", bumped)).IsSuccessStatusCode);
        Assert.Equal(1, await EventsAsync(dev.Id, "component_changed"));
        c = await Ok<DeviceComponentsDto>(await op.GetAsync($"/v1/devices/{dev.Id}/components"));
        Assert.Contains(c.Changes, x => x.Class == "memory" && x.Change == "added");
        Assert.Contains(c.Changes, x => x.Class == "memory" && x.Change == "removed");

        Assert.Equal("reason_required", await Code(await op.PostAsJsonAsync($"/v1/devices/{dev.Id}/components/baseline", new AcceptBaselineRequest("ok"), Json)));
        await Ok<DeviceComponentsDto>(await op.PostAsJsonAsync($"/v1/devices/{dev.Id}/components/baseline",
            new AcceptBaselineRequest("RAM upgraded under work order WO-1182"), Json));
        c = await Ok<DeviceComponentsDto>(await op.GetAsync($"/v1/devices/{dev.Id}/components"));
        Assert.Equal("accepted", c.Baseline!.Source);
        Assert.Empty(c.Changes);
    }

    [Fact]
    public async Task Posture_regressions_raise_alerts_that_can_be_acknowledged_and_resolved()
    {
        var (dev, serial) = await EnrolledWithSerialAsync();
        await dev.Agent.PostAsJsonAsync("/v1/agents/inventory", InventoryV2(serial));
        await dev.Agent.PostAsJsonAsync("/v1/agents/inventory", InventoryV2(serial, bitlocker: "off", defender: "off"));
        Assert.Equal(1, await EventsAsync(dev.Id, "bitlocker_off"));
        Assert.Equal(1, await EventsAsync(dev.Id, "defender_off"));

        var sec = await UserAsync(Role.SecurityAdmin);
        var list = await Ok<Page<SecurityEventDto>>(await sec.GetAsync($"/v1/security-events?device_id={dev.Id}&status=open&severity=high"));
        var alert = Assert.Single(list.Items, e => e.Type == "bitlocker_off");
        var acked = await Ok<SecurityEventDto>(await sec.PostAsJsonAsync($"/v1/security-events/{alert.Id}/acknowledge", new AlertActionRequest(null), Json));
        Assert.Equal("acknowledged", acked.Status);
        Assert.Equal("note_required", await Code(await sec.PostAsJsonAsync($"/v1/security-events/{alert.Id}/resolve", new AlertActionRequest("x"), Json)));
        var done = await Ok<SecurityEventDto>(await sec.PostAsJsonAsync($"/v1/security-events/{alert.Id}/resolve",
            new AlertActionRequest("BitLocker re-enabled on site by technician"), Json));
        Assert.Equal("resolved", done.Status);
        Assert.Equal(HttpStatusCode.Conflict, (await sec.PostAsJsonAsync($"/v1/security-events/{alert.Id}/acknowledge", new AlertActionRequest(null), Json)).StatusCode);
    }

    [Fact]
    public async Task Return_reimage_revokes_the_certificate_and_allows_re_enrollment()
    {
        var dev = await DispatchedAsync();
        var op = await UserAsync(Role.Operations);
        Assert.Equal("reason_required", await Code(await op.PostAsJsonAsync($"/v1/devices/{dev.Id}/reimage", new LifecycleActionRequest("short"), Json)));
        Assert.Equal("not_in_warehouse", await Code(await op.PostAsJsonAsync($"/v1/devices/{dev.Id}/reimage",
            new LifecycleActionRequest("customer returned the laptop"), Json)));
        Assert.Equal("returned", (await Ok<DeviceDetailRef>(await op.PostAsJsonAsync($"/v1/devices/{dev.Id}/return",
            new LifecycleActionRequest("customer returned the laptop"), Json))).LifecycleState);
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM assignments WHERE device_id = @d AND status = 'active'", ("d", dev.Id)));
        Assert.Equal("reimaging", (await Ok<DeviceDetailRef>(await op.PostAsJsonAsync($"/v1/devices/{dev.Id}/reimage",
            new LifecycleActionRequest("wipe and reinstall before next rental"), Json))).LifecycleState);

        var hb = await dev.Agent.PostAsJsonAsync("/v1/agents/heartbeat", new JsonObject { ["schema_version"] = 1 });
        Assert.Equal(HttpStatusCode.Unauthorized, hb.StatusCode);
        // A new token works while reimaging (re-enroll).
        Assert.True((await op.PostAsync($"/v1/devices/{dev.Id}/enrollment-tokens", null)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task Decommission_needs_a_second_person_and_its_certificate_is_refused_afterwards()
    {
        var dev = await EnrolledAsync();
        var tech = await UserAsync(Role.Operations);
        Assert.Equal("invalid_sanitisation_method", await Code(await tech.PostAsJsonAsync($"/v1/devices/{dev.Id}/decommission",
            new RequestDecommissionRequest("end of life after 4 years", "format", null), Json)));
        var req = await Ok<DecommissionDto>(await tech.PostAsJsonAsync($"/v1/devices/{dev.Id}/decommission",
            new RequestDecommissionRequest("end of life after 4 years", "nist_purge", "WIPE-REPORT-881"), Json));
        Assert.Equal("pending", req.Status);
        Assert.Equal("decommission_pending", await Code(await tech.PostAsJsonAsync($"/v1/devices/{dev.Id}/decommission",
            new RequestDecommissionRequest("end of life after 4 years", "nist_purge", null), Json)));

        // Only a Security Approver verifies (decision M2-Q3); someone holding both roles still cannot verify their own request.
        Assert.Equal(HttpStatusCode.Forbidden, (await (await UserAsync(Role.Operations)).PostAsJsonAsync($"/v1/devices/{dev.Id}/decommission/verify",
            new VerifyDecommissionRequest(true, "checked the wipe report"), Json)).StatusCode);
        var both = await UserAsync(Role.Operations, Role.SecurityApprover);
        var dev2 = await EnrolledAsync();
        await Ok<DecommissionDto>(await both.PostAsJsonAsync($"/v1/devices/{dev2.Id}/decommission",
            new RequestDecommissionRequest("end of life after 4 years", "nist_purge", "WIPE-REPORT-882"), Json));
        Assert.Equal("same_person", await Code(await both.PostAsJsonAsync($"/v1/devices/{dev2.Id}/decommission/verify",
            new VerifyDecommissionRequest(true, "checked the wipe report"), Json)));
        Assert.Equal("no_completed_decommission", await Code(await tech.GetAsync($"/v1/devices/{dev.Id}/decommission/certificate")));
        var verifier = await UserAsync(Role.SecurityApprover);
        var done = await Ok<DecommissionDto>(await verifier.PostAsJsonAsync($"/v1/devices/{dev.Id}/decommission/verify",
            new VerifyDecommissionRequest(true, "wipe report WIPE-REPORT-881 matches serial"), Json));
        Assert.Equal("completed", done.Status);
        Assert.NotNull(done.CertificateRevokedAt);

        Assert.Equal(HttpStatusCode.Unauthorized, (await dev.Agent.GetAsync("/v1/agents/commands?wait=0")).StatusCode);
        Assert.Equal("device_not_enrollable", await Code(await tech.PostAsync($"/v1/devices/{dev.Id}/enrollment-tokens", null)));

        // The Devisafe wipe certificate verifies with the public certificate keys and carries the serial and both people.
        var cert = (await Ok<WipeCertificateDto>(await tech.GetAsync($"/v1/devices/{dev.Id}/decommission/certificate"))).Certificate;
        Assert.Equal("devisafe.wipe_certificate.v1", cert["type"]!.GetValue<string>());
        Assert.Equal("WIPE-REPORT-881", cert["evidence_ref"]!.GetValue<string>());
        var keys = await Ok<List<SigningKeyDto>>(await F.Factory.CreateClient().GetAsync("/v1/certificate-keys"));
        Assert.True(Verifies(cert, keys));
        cert["device"]!["serial_number"] = "TAMPERED";
        Assert.False(Verifies(cert, keys));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM erp_event_outbox WHERE type = 'device.decommissioned' AND device_id = @d", ("d", dev.Id)));
    }

    private static byte[] FakeMsi(string tag) =>
        [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, .. Encoding.ASCII.GetBytes(tag.PadRight(1024, '.'))];

    private static bool Verifies(JsonObject manifest, IReadOnlyList<SigningKeyDto> keys)
    {
        var sig = Convert.FromBase64String(manifest["signature"]!.GetValue<string>());
        var unsigned = manifest.DeepClone().AsObject();
        unsigned.Remove("signature");
        var key = keys.Single(k => k.KeyId == manifest["key_id"]!.GetValue<string>());
        using var ec = ECDsa.Create();
        ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(key.PublicKeySpki), out _);
        return ec.VerifyData(Encoding.UTF8.GetBytes(Jcs.Canonicalize(unsigned.ToJsonString())), sig, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    }

    private async Task<AgentReleaseDto> UploadAsync(HttpClient owner, string version)
    {
        var body = new ByteArrayContent(FakeMsi(version));
        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return await Ok<AgentReleaseDto>(await owner.PostAsync($"/v1/platform/agent-releases?version={version}", body));
    }

    [Fact]
    public async Task Signed_updates_follow_rings_pause_on_failures_and_roll_back_when_killed()
    {
        var (owner, _) = await F.BuiltInClientAsync(TenantContext.PlatformTenantId, Role.PlatformOwner);
        var bad = new ByteArrayContent("hello"u8.ToArray());
        Assert.Equal("not_an_msi", await Code(await owner.PostAsync("/v1/platform/agent-releases?version=9.0.0", bad)));
        var major = RandomNumberGenerator.GetInt32(100, 60000);
        var good = await UploadAsync(owner, $"{major}.0.0");
        foreach (var ring in new[] { "pilot", "broad" })
            await Ok<AgentReleaseDto>(await owner.PostAsJsonAsync($"/v1/platform/agent-releases/{good.Id}/promote", new PromoteReleaseRequest(ring), Json));
        var next = await UploadAsync(owner, $"{major}.1.0");
        Assert.Equal("canary", next.Ring);

        var op = await UserAsync(Role.Operations);
        var devs = new List<Device>();
        for (var i = 0; i < 3; i++) devs.Add(await EnrolledAsync());
        var current = $"{major}.0.0";
        // Broad devices get nothing newer than the broad release; canary devices get the canary build.
        Assert.Equal(HttpStatusCode.NoContent, (await devs[0].Agent.GetAsync($"/v1/agents/update?current_version={current}")).StatusCode);
        foreach (var d in devs)
            await Ok<DeviceUpdateSettingsDto>(await op.PutAsJsonAsync($"/v1/devices/{d.Id}/update-settings", new DeviceUpdateSettingsRequest("canary", null), Json));
        var offer = await Ok<UpdateOfferDto>(await devs[0].Agent.GetAsync($"/v1/agents/update?current_version={current}"));
        Assert.Equal($"{major}.1.0", offer.Manifest["version"]!.GetValue<string>());
        // The keys an agent pins at enrollment (read through a renewal of a spare device, whose old cert is superseded).
        var spare = await EnrolledAsync();
        var keys = (await Ok<EnrollResponse>(await spare.Agent.PostAsJsonAsync("/v1/agents/cert/renew",
            new RenewCertificateRequest(new CertificateRequest("CN=rdc-agent", spare.Key, HashAlgorithmName.SHA256).CreateSigningRequestPem(), "tpm"), Json)))
            .UpdateSigningKeys!;
        Assert.True(Verifies(offer.Manifest, keys));
        var pkg = await devs[0].Agent.GetByteArrayAsync("/" + offer.PackagePath);
        Assert.Equal(offer.Manifest["sha256"]!.GetValue<string>(), Convert.ToHexStringLower(SHA256.HashData(pkg)));

        // Three devices roll back: one alert each, and the release pauses itself.
        foreach (var d in devs)
        {
            var r = await d.Agent.PostAsJsonAsync("/v1/agents/update/report", new UpdateReportRequest(next.Id, "rolled_back", current, "service unhealthy after 10 min"), Json);
            Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);
            await d.Agent.PostAsJsonAsync("/v1/agents/update/report", new UpdateReportRequest(next.Id, "rolled_back", current, "again"), Json);
            Assert.Equal(1, await EventsAsync(d.Id, "update_rolled_back"));
        }
        var releases = await Ok<List<AgentReleaseDto>>(await owner.GetAsync("/v1/platform/agent-releases"));
        Assert.Equal("paused", releases.Single(r => r.Id == next.Id).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await devs[1].Agent.GetAsync($"/v1/agents/update?current_version={current}")).StatusCode);

        // Killed: a device already on it is offered a signed rollback to the previous broad release.
        var killed = await Ok<AgentReleaseDto>(await owner.PostAsJsonAsync($"/v1/platform/agent-releases/{next.Id}/kill",
            new ReleaseActionRequest("service crash loop on canary devices"), Json));
        Assert.True(killed.HasRollback);
        var back = await Ok<UpdateOfferDto>(await devs[2].Agent.GetAsync($"/v1/agents/update?current_version={major}.1.0"));
        Assert.Equal("rollback", back.Manifest["kind"]!.GetValue<string>());
        Assert.Equal(current, back.Manifest["version"]!.GetValue<string>());
        Assert.Equal($"{major}.1.0", back.Manifest["downgrade_from"]!.GetValue<string>());
        Assert.True(Verifies(back.Manifest, keys));

        // Tenants never manage releases.
        var admin = await UserAsync(Role.TenantAdmin);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/v1/platform/agent-releases")).StatusCode);
        Assert.Equal("unknown_version", await Code(await op.PutAsJsonAsync($"/v1/devices/{devs[0].Id}/update-settings",
            new DeviceUpdateSettingsRequest("broad", $"{major}.1.0"), Json)));
    }

    [Fact]
    public async Task Ten_sensitive_requests_in_an_hour_raise_a_mass_action_alert()
    {
        var dev = await DispatchedAsync();
        var (admin, userId) = await F.BuiltInClientAsync(TenantContext.RentFoxxyTenantId, Role.SecurityAdmin);
        for (var i = 0; i < 11; i++) await RequestAsync(admin, dev.Id, "session_lock");
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM security_events WHERE type = 'mass_action' AND details->>'actor_id' = @u",
            ("u", userId.ToString())));
    }

    [Fact]
    public async Task Command_requests_are_rate_limited_per_tenant()
    {
        await using var limited = F.Factory.WithWebHostBuilder(w => w.UseSetting("RateLimits:TenantCommandRequestsPerMinute", "2"));
        var sub = RdcFixture.NewSub();
        await F.SeedUserAsync(sub, Role.SecurityAdmin);
        var c = limited.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", RdcFixture.Token(sub));
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            using var msg = new HttpRequestMessage(HttpMethod.Post, $"/v1/devices/{Guid.NewGuid()}/commands")
            {
                Content = JsonContent.Create(new CreateCommandRequest("session_lock", null, "customer reported device lost", null, false), options: Json),
            };
            msg.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            var r = await c.SendAsync(msg);
            codes.Add(r.StatusCode);
            if (r.StatusCode == HttpStatusCode.TooManyRequests)
            {
                Assert.Equal("rate_limited", await Code(r));
                Assert.NotNull(r.Headers.RetryAfter);
            }
        }
        Assert.Equal([HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests], codes);
    }
}
