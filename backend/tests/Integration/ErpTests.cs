using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Rdc.Contracts;
using Rdc.Modules.Erp;
using Rdc.Platform.Security;

namespace Rdc.IntegrationTests;

/// <summary>RDC-008: signed CRM webhooks, inbox dedupe, mapping to assignments, overdue = reference only, outbox, reconciliation.</summary>
public sealed class ErpTests(RdcFixture fixture) : PipelineTestBase(fixture)
{
    private static string Id(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8];

    private static JsonObject Event(string type, JsonObject data, DateTimeOffset? at = null, Guid? id = null) => new()
    {
        ["message_id"] = (id ?? Guid.NewGuid()).ToString(), ["type"] = type, ["occurred_at"] = (at ?? DateTimeOffset.UtcNow).ToString("O"),
        ["source"] = "crm", ["data"] = data,
    };

    private Task<HttpResponseMessage> PostSigned(JsonObject body, string secret = RdcFixture.ErpInboundSecret, long? ts = null)
    {
        var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        var t = ts ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/erp/events") { Content = new ByteArrayContent(bytes) };
        req.Content.Headers.ContentType = new("application/json");
        req.Headers.Add(ErpSignature.TimestampHeader, t.ToString(System.Globalization.CultureInfo.InvariantCulture));
        req.Headers.Add(ErpSignature.SignatureHeader, ErpSignature.Sign(secret, t, "POST", "/v1/erp/events", bytes));
        return F.Client().SendAsync(req);
    }

    private async Task<ErpEventAckDto> SendAsync(string type, JsonObject data, DateTimeOffset? at = null) =>
        await Ok<ErpEventAckDto>(await PostSigned(Event(type, data, at)));

    private async Task<(string Customer, string Contract)> CustomerAndContractAsync(string status = "active")
    {
        var (cust, contract) = (Id("CRM-C"), Id("SO"));
        Assert.Equal("processed", (await SendAsync("customer.upserted", new JsonObject { ["erp_customer_id"] = cust, ["name"] = "Globex Ltd" })).Status);
        Assert.Equal("processed", (await SendAsync("contract.upserted",
            new JsonObject { ["erp_contract_id"] = contract, ["erp_customer_id"] = cust, ["status"] = status, ["start_date"] = "2026-12-01" })).Status);
        return (cust, contract);
    }

    private async Task<string> AssetIdAsync(Guid deviceId)
    {
        await using var c = new Npgsql.NpgsqlConnection(F.SuperCs);
        await c.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand("SELECT rentfoxxy_asset_id FROM devices WHERE id = @id", c);
        cmd.Parameters.AddWithValue("id", deviceId);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    private ErpWorker Worker => F.Factory.Services.GetRequiredService<ErpWorker>();

    [Fact]
    public async Task Events_without_a_valid_signature_are_refused()
    {
        var e = Event("customer.upserted", new JsonObject { ["erp_customer_id"] = Id("C"), ["name"] = "X" });
        Assert.Equal(HttpStatusCode.Unauthorized, (await F.Client().PostAsJsonAsync("/v1/erp/events", e)).StatusCode); // no headers
        Assert.Equal("invalid_signature", await Code(await PostSigned(e, "wrong-secret-wrong-secret-wrong-secret!")));
        Assert.Equal("invalid_signature", await Code(await PostSigned(e, ts: DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds())));
        // A user's bearer token is not an ERP credential, even a Platform Admin's.
        var admin = await UserAsync(Role.PlatformAdmin);
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.PostAsJsonAsync("/v1/erp/events", e)).StatusCode);
        // And the ERP credential opens nothing but the ERP endpoints.
        var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var probe = new HttpRequestMessage(HttpMethod.Get, "/v1/devices");
        probe.Headers.Add(ErpSignature.TimestampHeader, t.ToString(System.Globalization.CultureInfo.InvariantCulture));
        probe.Headers.Add(ErpSignature.SignatureHeader, ErpSignature.Sign(RdcFixture.ErpInboundSecret, t, "GET", "/v1/devices", []));
        Assert.Equal(HttpStatusCode.Unauthorized, (await F.Client().SendAsync(probe)).StatusCode);
    }

    [Fact]
    public async Task Unknown_fields_and_crm_consent_flags_are_rejected()
    {
        var extra = Event("customer.upserted", new JsonObject { ["erp_customer_id"] = Id("C"), ["name"] = "X", ["lock_allowed"] = true });
        Assert.Equal(HttpStatusCode.BadRequest, (await PostSigned(extra)).StatusCode);
        var top = Event("device.returned", new JsonObject { ["asset_id"] = "A1", ["returned_at"] = DateTimeOffset.UtcNow.ToString("O") });
        top["command"] = "session_lock";
        Assert.Equal(HttpStatusCode.BadRequest, (await PostSigned(top)).StatusCode);
    }

    [Fact]
    public async Task Dispatch_and_return_update_assignments_in_both_directions()
    {
        var (cust, contract) = await CustomerAndContractAsync();
        var asset = Id("TTSPL");
        var serial = Id("SN").ToUpperInvariant();
        Assert.Equal("processed", (await SendAsync("asset.registered",
            new JsonObject { ["asset_id"] = asset, ["serial_number"] = serial, ["manufacturer"] = "HP", ["model"] = "EliteBook 840 G6" })).Status);
        var op = await UserAsync(Role.Operations);
        var device = Assert.Single((await Ok<Page<DeviceListItemDto>>(await op.GetAsync($"/v1/devices?q={asset}"))).Items);
        Assert.Equal("in_stock", device.LifecycleState);

        var sent = await SendAsync("device.dispatched", new JsonObject
        {
            ["asset_id"] = asset, ["erp_contract_id"] = contract, ["dispatched_at"] = DateTimeOffset.UtcNow.ToString("O"),
        });
        Assert.Equal(("processed", "applied"), (sent.Status, sent.Outcome));
        var detail = await Ok<DeviceDetailDto>(await op.GetAsync($"/v1/devices/{device.Id}"));
        Assert.Equal("dispatched", detail.LifecycleState);
        Assert.Equal(contract, detail.Assignment!.ErpContractId);
        Assert.False(detail.Assignment.LockAllowed); // flags never come from the CRM: default deny

        Assert.Equal("processed", (await SendAsync("device.returned",
            new JsonObject { ["asset_id"] = asset, ["returned_at"] = DateTimeOffset.UtcNow.ToString("O") })).Status);
        detail = await Ok<DeviceDetailDto>(await op.GetAsync($"/v1/devices/{device.Id}"));
        Assert.Equal("returned", detail.LifecycleState);
        Assert.Null(detail.Assignment);

        // A dispatch older than the return (late delivery) does not re-open the assignment.
        var late = await SendAsync("device.dispatched", new JsonObject
        {
            ["asset_id"] = asset, ["erp_contract_id"] = contract, ["dispatched_at"] = DateTimeOffset.UtcNow.AddHours(-1).ToString("O"),
        });
        Assert.Equal(("processed", "stale"), (late.Status, late.Outcome));
        Assert.Equal("returned", (await Ok<DeviceDetailDto>(await op.GetAsync($"/v1/devices/{device.Id}"))).LifecycleState);

        // RDC → CRM: enrollment is queued in the same transaction and delivered signed.
        var dev = await EnrolledAsync();
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM erp_event_outbox WHERE device_id = @d AND type = 'device.enrolled'", ("d", dev.Id)));
        F.Crm.Received.Clear();
        await Worker.DeliverOutboxAsync(TestContext.Current.CancellationToken);
        var delivered = F.Crm.Received.Single(r => Encoding.UTF8.GetString(r.Body).Contains(dev.Id.ToString(), StringComparison.Ordinal)
                                                   && Encoding.UTF8.GetString(r.Body).Contains("device.enrolled", StringComparison.Ordinal));
        Assert.Equal(RdcFixture.CrmBaseUrl + "/events", delivered.Request.RequestUri!.ToString());
        Assert.True(ErpSignature.Verify([RdcFixture.ErpOutboundSecret], delivered.Request.Headers.GetValues(ErpSignature.TimestampHeader).Single(),
            delivered.Request.Headers.GetValues(ErpSignature.SignatureHeader).Single(), "POST", "/api/rdc/events", delivered.Body, DateTimeOffset.UtcNow));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM erp_event_outbox WHERE device_id = @d AND status = 'delivered'", ("d", dev.Id)));
    }

    [Fact]
    public async Task Duplicate_message_ids_are_applied_once()
    {
        var e = Event("customer.upserted", new JsonObject { ["erp_customer_id"] = Id("C"), ["name"] = "Initech" });
        var first = await PostSigned(e);
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        var again = await Ok<ErpEventAckDto>(await PostSigned(e));
        Assert.True(again.Duplicate);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM audit_events WHERE action = 'customer.synced' AND correlation_id = @m",
            ("m", Guid.Parse(e["message_id"]!.GetValue<string>()))));
    }

    [Fact]
    public async Task Out_of_order_events_retry_until_their_dependencies_arrive()
    {
        var cust = Id("CRM-C");
        var contract = Id("SO");
        var early = await SendAsync("contract.upserted", new JsonObject { ["erp_contract_id"] = contract, ["erp_customer_id"] = cust, ["status"] = "active" });
        Assert.Equal(("failed", "customer_not_found"), (early.Status, early.Error));
        await SendAsync("customer.upserted", new JsonObject { ["erp_customer_id"] = cust, ["name"] = "Hooli" });
        await SqlAsync("UPDATE erp_event_inbox SET next_attempt_at = now() - interval '1 second' WHERE message_id = @m", ("m", early.MessageId));
        await Worker.RetryInboxAsync(TestContext.Current.CancellationToken);
        var after = await Ok<ErpEventAckDto>(await SignedGet($"/v1/erp/events/{early.MessageId}"));
        Assert.Equal(("processed", "applied"), (after.Status, after.Outcome));
    }

    private Task<HttpResponseMessage> SignedGet(string path)
    {
        var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Add(ErpSignature.TimestampHeader, t.ToString(System.Globalization.CultureInfo.InvariantCulture));
        req.Headers.Add(ErpSignature.SignatureHeader, ErpSignature.Sign(RdcFixture.ErpInboundSecret, t, "GET", path, []));
        return F.Client().SendAsync(req);
    }

    /// <summary>The spec's explicit test: an overdue event produces zero commands and zero notices.</summary>
    [Fact]
    public async Task Overdue_event_produces_zero_commands_and_zero_notices()
    {
        // Worst case: a dispatched, enrolled device whose customer allows both lock and notices.
        var dev = await DispatchedAsync(lockAllowed: true);
        var contract = (await Ok<DeviceDetailDto>(await (await UserAsync(Role.Operations)).GetAsync($"/v1/devices/{dev.Id}"))).Assignment!.ErpContractId;
        await SqlAsync("UPDATE rental_contracts SET status = 'active' WHERE erp_contract_id = @k", ("k", contract));
        const string counts = "SELECT (SELECT count(*) FROM commands) * 1000000 + (SELECT count(*) FROM notices) * 1000 + (SELECT count(*) FROM recovery_cases)";
        var before = await ScalarAsync(counts);

        foreach (var type in new[] { "contract.overdue_case_opened", "contract.overdue_case_updated" })
            Assert.Equal("processed", (await SendAsync(type, new JsonObject { ["erp_contract_id"] = contract, ["case_ref"] = "FIN-OD-0042" })).Status);
        await Worker.RetryInboxAsync(TestContext.Current.CancellationToken);

        Assert.Equal(before, await ScalarAsync(counts));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM commands WHERE device_id = @d", ("d", dev.Id)));
        Assert.False((await PollAsync(dev)).Any());
        // It is stored as a reference for humans and shows on the Recovery tile.
        var finance = await UserAsync(Role.Finance);
        var refs = await Ok<List<ContractDto>>(await finance.GetAsync("/v1/contracts/overdue-cases"));
        Assert.Contains(refs, k => k.ErpContractId == contract && k.ErpOverdueCaseRef == "FIN-OD-0042" && k.OverdueCaseStatus == "open");
        Assert.True((await Ok<FleetSummaryDto>(await finance.GetAsync("/v1/fleet/summary"))).OpenOverdueCaseRefs >= 1);

        await SendAsync("contract.overdue_case_closed", new JsonObject { ["erp_contract_id"] = contract, ["case_ref"] = "FIN-OD-0042" });
        Assert.Equal(before, await ScalarAsync(counts));
        refs = await Ok<List<ContractDto>>(await finance.GetAsync("/v1/contracts/overdue-cases"));
        Assert.Equal("closed", refs.Single(k => k.ErpContractId == contract).OverdueCaseStatus);
    }

    [Fact]
    public async Task Dead_letters_are_listed_and_replayed_by_operations()
    {
        var dev = await EnrolledAsync();
        var asset = await AssetIdAsync(dev.Id);
        // The CRM tries to re-point an enrolled asset at another machine's serial: permanent error, straight to dead letters.
        var bad = await SendAsync("asset.updated", new JsonObject { ["asset_id"] = asset, ["serial_number"] = "OTHER-SERIAL-1", ["manufacturer"] = "Dell Inc.",
            ["model"] = "Latitude 5420" });
        Assert.Equal(("dead_lettered", "serial_conflict"), (bad.Status, bad.Error));

        var ops = await UserAsync(Role.Operations);
        var dead = await Ok<List<ErpMessageDto>>(await ops.GetAsync("/v1/erp/sync/messages?direction=inbox&status=dead_lettered"));
        Assert.Contains(dead, m => m.MessageId == bad.MessageId);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await (await UserAsync(Role.Finance)).PostAsJsonAsync($"/v1/erp/sync/inbox/{bad.MessageId}/replay", new PolicyActionRequest("try again please"), Json)).StatusCode);
        var replay = await Ok<ErpMessageDto>(await ops.PostAsJsonAsync($"/v1/erp/sync/inbox/{bad.MessageId}/replay",
            new PolicyActionRequest("checked with CRM team, replaying"), Json));
        Assert.Equal("dead_lettered", replay.Status); // still conflicting: a human must fix the data first
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM audit_events WHERE action = 'erp.inbox_replayed' AND target_id = @m",
            ("m", bad.MessageId.ToString())));
        var status = await Ok<ErpSyncStatusDto>(await ops.GetAsync("/v1/erp/sync/status"));
        Assert.True(status.Inbox.GetValueOrDefault("dead_lettered") >= 1);
    }

    [Fact]
    public async Task Reconciliation_records_mismatches_for_review_and_resolves_them()
    {
        var (_, contract) = await CustomerAndContractAsync();
        var asset = Id("TTSPL");
        var serial = Id("SN").ToUpperInvariant();
        await SendAsync("asset.registered", new JsonObject { ["asset_id"] = asset, ["serial_number"] = serial, ["manufacturer"] = "HP", ["model"] = "840 G6" });
        var missing = Id("TTSPL");
        F.Crm.ReconcileItems =
        [
            new JsonObject { ["asset_id"] = asset, ["serial_number"] = serial, ["on_rental"] = true, ["erp_contract_id"] = contract },
            new JsonObject { ["asset_id"] = missing, ["serial_number"] = "SN-X", ["on_rental"] = false, ["erp_contract_id"] = null },
        ];
        var run = await Worker.ReconcileAsync(TestContext.Current.CancellationToken);
        Assert.Null(run.Error);
        Assert.Equal(2, run.Checked);
        var ops = await UserAsync(Role.Operations);
        var open = await Ok<List<MismatchDto>>(await ops.GetAsync("/v1/erp/sync/mismatches?status=open"));
        Assert.Contains(open, m => m.AssetId == asset && m.Kind == "rental_state_differs");
        var gone = Assert.Single(open, m => m.AssetId == missing);
        Assert.Equal("missing_in_rdc", gone.Kind);
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM assignments a JOIN devices d ON d.id = a.device_id WHERE d.rentfoxxy_asset_id = @a",
            ("a", asset))); // nothing auto-corrected

        var reviewed = await Ok<MismatchDto>(await ops.PostAsJsonAsync($"/v1/erp/sync/mismatches/{gone.Id}/review",
            new PolicyActionRequest("asset sold before RDC pilot, not ours"), Json));
        Assert.Equal("reviewed", reviewed.Status);

        // The CRM's dispatch event arrives: the next run finds the two sides agree and resolves the mismatch.
        await SendAsync("device.dispatched", new JsonObject { ["asset_id"] = asset, ["erp_contract_id"] = contract, ["dispatched_at"] = DateTimeOffset.UtcNow.ToString("O") });
        await Worker.ReconcileAsync(TestContext.Current.CancellationToken);
        var all = await Ok<List<MismatchDto>>(await ops.GetAsync("/v1/erp/sync/mismatches"));
        Assert.Equal("resolved", all.Single(m => m.AssetId == asset && m.Kind == "rental_state_differs").Status);
    }
}
