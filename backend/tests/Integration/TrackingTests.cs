using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Rdc.Contracts;
using Rdc.Modules.Commands;
using Rdc.Modules.Security;
using Rdc.Platform.Security;

namespace Rdc.IntegrationTests;

/// <summary>ADR-0025: Lost mode and location, software inventory, alert delivery, bulk import, compliance and export.</summary>
public sealed class TrackingTests(RdcFixture f) : PipelineTestBase(f)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Position(Guid mode, string status = "ok")
    {
        var o = new JsonObject { ["schema_version"] = 1, ["lost_mode_id"] = mode.ToString(), ["status"] = status, ["captured_at"] = DateTimeOffset.UtcNow.ToString("O") };
        if (status == "ok") { o["latitude"] = 12.971599; o["longitude"] = 77.594566; o["accuracy_m"] = 35; }
        return o;
    }

    private static Task<HttpResponseMessage> CommandAsync(HttpClient c, Guid device, string type, JsonObject? payload = null) =>
        c.PostAsJsonAsync($"/v1/devices/{device}/commands", new CreateCommandRequest(type, payload, "customer reported the laptop missing", null), Json);

    private static JsonObject Lost => new() { ["category"] = "lost" };

    private static Task<HttpResponseMessage> ReportAsync(Device d, JsonObject body) => d.Agent.PostAsJsonAsync("/v1/agents/location", body);

    private async Task SettingsAsync(bool? location = null, bool? software = null) =>
        await Ok<TenantDto>(await (await UserAsync(Role.TenantAdmin)).PutAsJsonAsync("/v1/tenant",
            new UpdateTenantSettingsRequest("Vendor", "support@vendor.test", "contract templates updated with disclosure", null, location, software), Json));

    private async Task<Guid> LostModeOnAsync(Device dev, HttpClient security)
    {
        var c = await Ok<CommandDto>(await CommandAsync(security, dev.Id, "lost_mode_on", Lost));
        Assert.Equal("awaiting_approval", c.State);
        await Ok<CommandDto>(await (await UserAsync(Role.SecurityApprover)).PostAsJsonAsync($"/v1/commands/{c.Id}/approvals",
            new ApprovalRequest("approved", "spoke to the customer"), Json));
        var envelope = (await PollAsync(dev)).Single(x => x["type"]!.GetValue<string>() == "lost_mode_on");
        Assert.Contains("Location is being shared with Vendor because this laptop was reported lost.", envelope["payload"]!["banner"]!.GetValue<string>());
        await Ok<JsonObject>(await dev.Agent.PostAsJsonAsync($"/v1/agents/commands/{c.Id}/receipt", Receipt(c.Id, dev)));
        await Ok<JsonObject>(await dev.Agent.PostAsJsonAsync($"/v1/agents/commands/{c.Id}/result", Result(c.Id, dev)));
        return c.Id;
    }

    [Fact]
    public async Task Location_is_accepted_only_in_an_approved_lost_mode_and_every_view_is_audited()
    {
        Tenant = await F.CreateTenantAsync();
        var dev = await DispatchedAsync();
        var security = await UserAsync(Role.SecurityAdmin);

        // Off by default, for the whole organisation.
        Assert.Contains("location_not_enabled", await (await CommandAsync(security, dev.Id, "lost_mode_on", Lost)).Content.ReadAsStringAsync());
        await SettingsAsync(location: true);
        Assert.Equal("invalid_payload", await Code(await CommandAsync(security, dev.Id, "lost_mode_on", new JsonObject { ["category"] = "overdue" })));
        Assert.Contains("lost_mode_not_active", await (await CommandAsync(security, dev.Id, "locate_now")).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await CommandAsync(await UserAsync(Role.Operations, Role.Finance), dev.Id, "lost_mode_on", Lost)).StatusCode);
        Assert.Equal("lost_mode_not_active", await Code(await ReportAsync(dev, Position(Guid.NewGuid()))));

        var mode = await LostModeOnAsync(dev, security);
        Assert.Contains("lost_mode_already_open", await (await CommandAsync(security, dev.Id, "lost_mode_on", Lost)).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Accepted, (await ReportAsync(dev, Position(mode))).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await ReportAsync(dev, Position(mode, "no_fix"))).StatusCode);
        var extra = Position(mode);
        extra["ssid"] = "Home WiFi";
        Assert.Equal(HttpStatusCode.BadRequest, (await ReportAsync(dev, extra)).StatusCode);
        var fake = Position(mode, "no_fix");
        fake["latitude"] = 1.0;
        Assert.Equal(HttpStatusCode.BadRequest, (await ReportAsync(dev, fake)).StatusCode);
        // Another device cannot report into this Lost mode.
        Assert.Equal(HttpStatusCode.Conflict, (await ReportAsync(await DispatchedAsync(), Position(mode))).StatusCode);
        Assert.Equal("queued", (await Ok<CommandDto>(await CommandAsync(security, dev.Id, "locate_now"))).State);

        // Positions: Security roles only, audited, and never in the audit row itself.
        Assert.Equal(HttpStatusCode.Forbidden, (await (await UserAsync(Role.TenantAdmin, Role.Operations, Role.Finance, Role.Auditor))
            .GetAsync($"/v1/devices/{dev.Id}/locations")).StatusCode);
        var p = Assert.Single(await Ok<List<LocationSampleDto>>(await security.GetAsync($"/v1/devices/{dev.Id}/locations")));
        Assert.Equal((12.971599, 77.594566, 35), (p.Latitude, p.Longitude, p.AccuracyM));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM audit_events WHERE action = 'device.location_viewed' AND target_id = @d", ("d", dev.Id.ToString())));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM audit_events a WHERE row_to_json(a)::text LIKE '%12.9715%'"));
        var m = Assert.Single(await Ok<List<LostModeDto>>(await security.GetAsync($"/v1/devices/{dev.Id}/lost-modes")));
        Assert.Equal(("active", "no_fix"), (m.State, m.LocationStatus));

        // Off needs no second person, and the server stops accepting at once, before the device has even heard of it.
        Assert.Equal("queued", (await Ok<CommandDto>(await CommandAsync(security, dev.Id, "lost_mode_off"))).State);
        Assert.Equal("lost_mode_not_active", await Code(await ReportAsync(dev, Position(mode))));
        Assert.Equal("ended", Assert.Single(await Ok<List<LostModeDto>>(await security.GetAsync($"/v1/devices/{dev.Id}/lost-modes"))).State);

        // 90 days later the position is gone.
        await SqlAsync("UPDATE location_samples SET received_at = now() - interval '91 days' WHERE device_id = @d", ("d", dev.Id));
        await F.Factory.Services.GetRequiredService<LocationRetentionJob>().RunOnceAsync(DateTimeOffset.UtcNow, Ct);
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM location_samples WHERE device_id = @d", ("d", dev.Id)));
    }

    [Fact]
    public async Task Lost_mode_needs_the_disclosure_and_ends_when_it_stops_being_permitted_or_the_device_comes_back()
    {
        Tenant = await F.CreateTenantAsync();
        await SettingsAsync(location: true);
        var security = await UserAsync(Role.SecurityAdmin);
        var undisclosed = await DispatchedAsync(lockAllowed: false);
        Assert.Contains("not_disclosed", await (await CommandAsync(security, undisclosed.Id, "lost_mode_on", Lost)).Content.ReadAsStringAsync());

        var dev = await DispatchedAsync();
        var mode = await LostModeOnAsync(dev, security);
        await SettingsAsync(location: false);
        Assert.Equal(HttpStatusCode.Conflict, (await ReportAsync(dev, Position(mode))).StatusCode);
        await SettingsAsync(location: true); // switching it on again does not bring the old Lost mode back
        Assert.Equal(HttpStatusCode.Conflict, (await ReportAsync(dev, Position(mode))).StatusCode);

        var second = await DispatchedAsync();
        mode = await LostModeOnAsync(second, security);
        await SqlAsync("UPDATE assignments SET status = 'closed' WHERE device_id = @d; UPDATE devices SET lifecycle_state = 'in_stock' WHERE id = @d", ("d", second.Id));
        Assert.Equal(HttpStatusCode.Conflict, (await ReportAsync(second, Position(mode))).StatusCode);

        // Turned off while it still waits for approval: withdrawn, so it never reaches the device.
        var third = await DispatchedAsync();
        var pending = await Ok<CommandDto>(await CommandAsync(security, third.Id, "lost_mode_on", Lost));
        await Ok<CommandDto>(await CommandAsync(security, third.Id, "lost_mode_off"));
        Assert.Contains("\"state\":\"cancelled\"", await (await security.GetAsync($"/v1/commands/{pending.Id}")).Content.ReadAsStringAsync());
    }

    private static JsonObject Software(params (string Name, string? Version)[] items) => new()
    {
        ["schema_version"] = 1,
        ["items"] = new JsonArray([.. items.Select(i => (JsonNode)new JsonObject { ["name"] = i.Name, ["version"] = i.Version, ["publisher"] = "Mozilla" })]),
    };

    private static async Task<bool> AskedForSoftwareAsync(Device d) => (await Ok<HeartbeatResponse>(await d.Agent.PostAsJsonAsync("/v1/agents/heartbeat", new JsonObject
    {
        ["schema_version"] = 1, ["agent_version"] = "1.0.0", ["os_edition"] = "Windows 11 Pro", ["os_build"] = "10.0.22631.4460", ["uptime_s"] = 60,
        ["power_source"] = "ac", ["battery_percent"] = 88, ["network_type"] = "wifi", ["service_health"] = "healthy", ["policy_version_applied"] = null,
        ["agent_clock"] = DateTimeOffset.UtcNow.ToString("O"),
    }))).SoftwareInventory;

    [Fact]
    public async Task Software_is_opt_in_replaced_on_each_report_and_deleted_when_switched_off()
    {
        Tenant = await F.CreateTenantAsync();
        var dev = await DispatchedAsync();
        Task<HttpResponseMessage> Send(Device d, JsonObject body) => d.Agent.PostAsJsonAsync("/v1/agents/software", body);

        Assert.Equal("software_inventory_disabled", await Code(await Send(dev, Software(("Firefox", "140")))));
        Assert.False(await AskedForSoftwareAsync(dev));
        await SettingsAsync(software: true);
        Assert.True(await AskedForSoftwareAsync(dev));
        // A contract without the disclosure is not asked, whatever the organisation switched on.
        var undisclosed = await DispatchedAsync(lockAllowed: false);
        Assert.False(await AskedForSoftwareAsync(undisclosed));
        Assert.Equal(HttpStatusCode.Conflict, (await Send(undisclosed, Software(("Firefox", "140")))).StatusCode);

        Assert.Equal(HttpStatusCode.Accepted, (await Send(dev, Software(("Firefox", "139"), ("7-Zip", null)))).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await Send(dev, Software(("Firefox", "140")))).StatusCode);
        var withUser = Software(("Firefox", "140"));
        withUser["items"]![0]!["user"] = "asha";
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(dev, withUser)).StatusCode);

        var op = await UserAsync(Role.Operations);
        Assert.Equal("140", Assert.Single((await Ok<DeviceSoftwareDto>(await op.GetAsync($"/v1/devices/{dev.Id}/software"))).Items).Version);
        Assert.Equal(1, Assert.Single(await Ok<List<SoftwareSummaryDto>>(await op.GetAsync("/v1/software?q=fire"))).Devices);
        Assert.Equal(dev.Id, Assert.Single(await Ok<List<SoftwareDeviceDto>>(await op.GetAsync("/v1/software/devices?name=Firefox"))).DeviceId);
        await SettingsAsync(software: false);
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM installed_software WHERE device_id = @d", ("d", dev.Id)));
    }

    /// <summary>Runs the worker until every delivery of this tenant was tried (the hosted copy of the worker may be holding some).</summary>
    private async Task DrainAsync()
    {
        var worker = F.Factory.Services.GetRequiredService<AlertDeliveryWorker>();
        for (var i = 0; i < 40; i++)
        {
            await worker.RunOnceAsync(Ct);
            if (await ScalarAsync("SELECT count(*) FROM alert_deliveries WHERE tenant_id = @t AND status = 'pending' AND last_error IS NULL", ("t", Tenant!.Value)) == 0) return;
            await Task.Delay(250, Ct);
        }
        Assert.Fail("alert deliveries were not attempted");
    }

    [Fact]
    public async Task Alerts_reach_email_and_signed_webhooks_once_and_failures_are_shown()
    {
        Tenant = await F.CreateTenantAsync();
        var admin = await UserAsync(Role.TenantAdmin);
        Task<HttpResponseMessage> Add(string kind, string target, string min) => admin.PostAsJsonAsync("/v1/alert-channels",
            new CreateAlertChannelRequest(kind, "Security desk", target, min, "alerts for the security desk"), Json);
        Assert.Equal("invalid_target", await Code(await Add("webhook", "https://169.254.169.254/latest/meta-data", "low")));
        Assert.Equal("invalid_target", await Code(await Add("webhook", "http://hooks.example.com/a", "low")));
        Assert.Equal("invalid_target", await Code(await Add("email", "a@x.test, b@x.test", "low")));
        Assert.Equal(HttpStatusCode.Forbidden, (await (await UserAsync(Role.SecurityAdmin)).GetAsync("/v1/alert-channels")).StatusCode);

        var path = "/hook/" + Guid.NewGuid().ToString("N");
        var hook = await Ok<AlertChannelCreatedDto>(await Add("webhook", "https://hooks.example.com" + path, "low"));
        Assert.Equal("https://hooks.example.com/…", hook.Channel.Target); // the path may itself be a credential
        Assert.DoesNotContain(path, await (await admin.GetAsync("/v1/alert-channels")).Content.ReadAsStringAsync());
        var address = Guid.NewGuid().ToString("N") + "@desk.test";
        await Ok<AlertChannelCreatedDto>(await Add("email", address, "critical"));

        var dev = await EnrolledAsync();
        for (var i = 0; i < 3; i++) // a burst of the same alert is one message
            Assert.Equal(HttpStatusCode.Accepted, (await dev.Agent.PostAsJsonAsync("/v1/security-events", Sign(new JsonObject
            {
                ["event_id"] = Guid.NewGuid().ToString(), ["device_id"] = dev.Id.ToString(), ["type"] = "replay_rejected",
                ["occurred_at"] = DateTimeOffset.UtcNow.ToString("O"), ["command_id"] = null, ["key_id"] = null, ["reason"] = "nonce_seen",
            }, dev.Key))).StatusCode);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM alert_deliveries WHERE channel_id = @c", ("c", hook.Channel.Id)));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM commands WHERE device_id = @d", ("d", dev.Id))); // alerts never queue commands

        await DrainAsync();
        var (req, body) = Assert.Single(F.Alerts.Received, r => r.Request.RequestUri!.AbsolutePath == path);
        var ts = long.Parse(req.Headers.GetValues(ErpSignature.TimestampHeader).Single(), CultureInfo.InvariantCulture);
        Assert.Equal(ErpSignature.Sign(hook.SigningSecret!, ts, "POST", path, body), req.Headers.GetValues(ErpSignature.SignatureHeader).Single());
        Assert.Equal("replay_rejected", JsonNode.Parse(body)!["alert"]!["type"]!.GetValue<string>());
        Assert.DoesNotContain("nonce_seen", Encoding.UTF8.GetString(body)); // details stay in the console

        // The alert was below the email channel's minimum: only its test message arrives.
        var mail = (await Ok<List<AlertChannelDto>>(await admin.GetAsync("/v1/alert-channels"))).Single(c => c.Kind == "email");
        Assert.Null(mail.LastDeliveredAt);
        Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsync($"/v1/alert-channels/{mail.Id}/test", null)).StatusCode);
        F.Alerts.Status = HttpStatusCode.InternalServerError;
        try
        {
            Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsync($"/v1/alert-channels/{hook.Channel.Id}/test", null)).StatusCode);
            await DrainAsync();
        }
        finally { F.Alerts.Status = HttpStatusCode.OK; }
        var channels = await Ok<List<AlertChannelDto>>(await admin.GetAsync("/v1/alert-channels"));
        Assert.NotNull(channels.Single(c => c.Kind == "email").LastDeliveredAt);
        Assert.Single(Directory.GetFiles(F.MailDirectory, "*.eml"), file => File.ReadAllText(file).Contains(address, StringComparison.Ordinal));
        var failing = channels.Single(c => c.Kind == "webhook");
        Assert.Equal((1, "http_500"), (failing.Pending, failing.LastError));

        Assert.False((await Ok<AlertChannelDto>(await admin.PostAsJsonAsync($"/v1/alert-channels/{hook.Channel.Id}/disable",
            new AlertChannelActionRequest("moved to a new tool"), Json))).Enabled);
        Assert.Equal("alert_channel_disabled", await Code(await admin.PostAsync($"/v1/alert-channels/{hook.Channel.Id}/test", null)));
    }

    [Fact]
    public async Task Bulk_import_is_checked_first_all_or_nothing_and_repeatable_and_the_fleet_exports()
    {
        Tenant = await F.CreateTenantAsync();
        var op = await UserAsync(Role.Operations);
        async Task<ImportDevicesResult> Import(string csv, bool dry) => await Ok<ImportDevicesResult>(await op.PostAsJsonAsync("/v1/devices/import",
            new ImportDevicesRequest(csv, dry, "stock received in December"), Json));
        async Task<int> Count() => (await Ok<Page<DeviceListItemDto>>(await op.GetAsync("/v1/devices"))).Items.Count;
        const string Head = "asset_id,serial_number,manufacturer,model,business_critical\n";
        const string Csv = Head + "=1+1,bx1,Dell Inc.,Latitude 5420,yes\nB-2,bx2,HP,EliteBook 840,\n";

        var dry = await Import(Csv, true);
        Assert.Equal((false, 2, 2), (dry.Applied, dry.Rows, dry.New));
        Assert.Equal(0, await Count());
        var first = await Import(Csv, false);
        Assert.Equal((true, 2, 0), (first.Applied, first.New, first.Unchanged));
        var again = await Import(Csv, false);
        Assert.Equal((true, 0, 2), (again.Applied, again.New, again.Unchanged));
        var bad = await Import(Head + "B-3,bx3,HP,840,\nB-2,other,HP,840,\nB-4,BX1,HP,840,\n", false);
        Assert.False(bad.Applied);
        Assert.Equal([(3, "asset_conflict"), (4, "serial_conflict")], bad.Errors.Select(e => (e.Line, e.Code)));
        Assert.Equal(2, await Count()); // B-3 alone was fine, but nothing is imported from a file with errors
        Assert.Equal(HttpStatusCode.Forbidden, (await (await UserAsync(Role.Auditor)).PostAsJsonAsync("/v1/devices/import",
            new ImportDevicesRequest(Csv, true, "just having a look"), Json)).StatusCode);

        var dev = await DispatchedAsync();
        var serial = (await Ok<DeviceDetailDto>(await op.GetAsync($"/v1/devices/{dev.Id}"))).SerialNumber;
        Assert.True((await dev.Agent.PostAsJsonAsync("/v1/agents/inventory", M2Tests.InventoryV2(serial, bitlocker: "off"))).IsSuccessStatusCode);
        var compliance = await Ok<ComplianceDto>(await op.GetAsync("/v1/fleet/compliance"));
        Assert.Equal((1, 0, 1), (compliance.Devices, compliance.Compliant, compliance.NeedsAttention));
        Assert.Equal(1, compliance.Checks.Single(c => c.Check == "disk_encryption").Failing);
        Assert.Equal(1, compliance.Checks.Single(c => c.Check == "recent_update").Unknown);

        Assert.Equal("reason_required", await Code(await op.GetAsync("/v1/fleet/export")));
        var file = await (await op.GetAsync("/v1/fleet/export?reason=monthly+asset+audit")).Content.ReadAsStringAsync();
        Assert.Equal(5, file.Split('\n').Length); // header, three devices, trailing newline
        Assert.Contains("\"'=1+1\"", file);
        Assert.Contains("\"Acme Pvt Ltd\"", file);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM audit_events WHERE tenant_id = @t AND action = 'fleet.exported'", ("t", Tenant!.Value)));
    }

    [Theory]
    [InlineData("invalid_payload"), InlineData("unlock_key_missing"), InlineData("lost_mode_not_active"), InlineData("location_unavailable")]
    public async Task Every_failure_code_the_agent_can_send_ends_the_command(string code)
    {
        // Regression: the first two were missing from the schema, so the result was refused and the command looked undelivered until it expired.
        var dev = await DispatchedAsync();
        var op = await UserAsync(Role.SecurityAdmin);
        var c = await Ok<CommandDto>(await RequestAsync(op, dev.Id, "refresh_inventory"));
        await Ok<JsonObject>(await dev.Agent.PostAsJsonAsync($"/v1/agents/commands/{c.Id}/receipt", Receipt(c.Id, dev)));
        await Ok<JsonObject>(await dev.Agent.PostAsJsonAsync($"/v1/agents/commands/{c.Id}/result", Result(c.Id, dev, code)));
        Assert.Contains("\"state\":\"failed\"", await (await op.GetAsync($"/v1/commands/{c.Id}")).Content.ReadAsStringAsync());
    }
}
