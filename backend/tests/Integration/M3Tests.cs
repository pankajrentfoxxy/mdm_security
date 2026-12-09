using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Rdc.Contracts;
using Rdc.Platform.Crypto;
using Rdc.Platform.Db;

namespace Rdc.IntegrationTests;

/// <summary>M3 (ADR-0022): Vendor Lock request and approval, unlock and recovery codes, kill switch, check-in deadline, escrow.</summary>
public sealed class M3Tests(RdcFixture f) : PipelineTestBase(f)
{
    private const string LockReason = "customer has not paid for three months";

    private static Task<HttpResponseMessage> LockAsync(HttpClient c, Guid deviceId, string category, string reason = LockReason, string? evidence = null) =>
        c.PostAsJsonAsync($"/v1/devices/{deviceId}/commands", new CreateCommandRequest("vendor_lock",
            evidence is null ? new JsonObject { ["reason_category"] = category } : new JsonObject { ["reason_category"] = category, ["evidence_ref"] = evidence },
            reason, null), Json);

    private static JsonObject Event(Device d, string type, Guid? commandId, string? reason) => Sign(new JsonObject
    {
        ["event_id"] = Guid.NewGuid().ToString(), ["device_id"] = d.Id.ToString(), ["type"] = type, ["occurred_at"] = DateTimeOffset.UtcNow.ToString("O"),
        ["command_id"] = commandId?.ToString(), ["key_id"] = null, ["reason"] = reason,
    }, d.Key);

    /// <summary>Approve (Security Approver), then deliver and execute on the "device".</summary>
    private async Task<CommandDto> ApproveAndApplyAsync(CommandDto c, Device dev)
    {
        var approver = await UserAsync(Role.SecurityApprover);
        var approved = await Ok<CommandDto>(await approver.PostAsJsonAsync($"/v1/commands/{c.Id}/approvals", new ApprovalRequest("approved", "checked overdue ledger"), Json));
        Assert.Equal("queued", approved.State);
        await Ok<JsonObject>(await dev.Agent.PostAsJsonAsync($"/v1/agents/commands/{c.Id}/receipt", Receipt(c.Id, dev)));
        await Ok<JsonObject>(await dev.Agent.PostAsJsonAsync($"/v1/agents/commands/{c.Id}/result", Result(c.Id, dev)));
        return approved;
    }

    [Fact]
    public async Task Vendor_lock_needs_a_reason_a_notice_and_a_second_person_and_codes_verify_offline()
    {
        var dev = await DispatchedAsync();
        var finance = await UserAsync(Role.Finance);
        Assert.Equal("reason_required", await Code(await LockAsync(finance, dev.Id, "non_payment", "not paid yet")));
        Assert.Equal("invalid_payload", await Code(await LockAsync(finance, dev.Id, "angry")));
        var denied = await LockAsync(finance, dev.Id, "non_payment");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, denied.StatusCode);
        Assert.Contains("notice_period_not_met", await denied.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await LockAsync(await UserAsync(Role.Technician), dev.Id, "lost")).StatusCode);

        // Lost devices need no notice period. One open lock per device.
        var c = await Ok<CommandDto>(await LockAsync(finance, dev.Id, "lost", evidence: "FIR-2026-118"));
        Assert.Equal("awaiting_approval", c.State);
        Assert.Contains("lock_already_open", await (await LockAsync(finance, dev.Id, "stolen")).Content.ReadAsStringAsync());
        await ApproveAndApplyAsync(c, dev);

        var locks = await Ok<List<VendorLockDto>>(await finance.GetAsync($"/v1/devices/{dev.Id}/locks"));
        var l = Assert.Single(locks);
        Assert.Equal(c.Id, l.Id);
        Assert.Equal("active", l.State);
        Assert.Equal("FIR-2026-118", l.EvidenceRef);
        var signed = await ScalarTextAsync("SELECT envelope::text FROM commands WHERE id = @id", c.Id);
        Assert.DoesNotContain("FIR-2026-118", signed); // evidence stays in RDC; the device gets only the display text
        Assert.Contains("\"lock_id\":\"" + c.Id, signed.Replace(" ", ""));

        // Codes: shown once, verified offline by the agent's copy of K_dev, single use by counter.
        var key = Convert.FromBase64String(dev.UnlockKey!);
        var perm = await Ok<UnlockCodeIssuedDto>(await finance.PostAsJsonAsync($"/v1/devices/{dev.Id}/locks/{c.Id}/unlock-codes",
            new IssueUnlockCodeRequest("permanent", null, "customer paid in full today"), Json));
        var temp = await Ok<UnlockCodeIssuedDto>(await finance.PostAsJsonAsync($"/v1/devices/{dev.Id}/locks/{c.Id}/unlock-codes",
            new IssueUnlockCodeRequest("temporary", 4, "customer needs it for an exam today"), Json));
        Assert.Equal("invalid_valid_hours", await Code(await finance.PostAsJsonAsync($"/v1/devices/{dev.Id}/locks/{c.Id}/unlock-codes",
            new IssueUnlockCodeRequest("temporary", 73, "customer needs it for an exam today"), Json)));
        Assert.Equal(new UnlockCodes.Match(UnlockCodes.Kind.Permanent, 1, 0), UnlockCodes.Verify(key, UnlockCodes.Normalise(perm.Code)!, c.Id, 0, 0));
        Assert.Equal(new UnlockCodes.Match(UnlockCodes.Kind.Temporary, 2, 4), UnlockCodes.Verify(key, UnlockCodes.Normalise(temp.Code)!, c.Id, 0, 0));
        Assert.Null(UnlockCodes.Verify(key, UnlockCodes.Normalise(perm.Code)!, Guid.NewGuid(), 0, 0)); // another lock
        Assert.Null(UnlockCodes.Verify(key, UnlockCodes.Normalise(perm.Code)!, c.Id, 1, 0)); // already used
        Assert.Null(UnlockCodes.Verify(RandomNumberGenerator.GetBytes(32), UnlockCodes.Normalise(perm.Code)!, c.Id, 0, 0)); // another device
        Assert.DoesNotContain(perm.Code.Replace(" ", ""), await ScalarTextAsync("SELECT coalesce(string_agg(row_to_json(u)::text, ''), '') FROM unlock_codes u WHERE device_id = @id", dev.Id));

        // Recovery codes: Security Approver only, device-bound.
        Assert.Equal(HttpStatusCode.Forbidden, (await finance.PostAsJsonAsync($"/v1/devices/{dev.Id}/recovery-codes",
            new IssueRecoveryCodeRequest("technician on site at warehouse"), Json)).StatusCode);
        var rec = await Ok<UnlockCodeIssuedDto>(await (await UserAsync(Role.SecurityApprover)).PostAsJsonAsync($"/v1/devices/{dev.Id}/recovery-codes",
            new IssueRecoveryCodeRequest("technician on site at warehouse"), Json));
        Assert.Equal(UnlockCodes.Kind.Recovery, UnlockCodes.Verify(key, UnlockCodes.Normalise(rec.Code)!, null, 0, 0)!.Kind);

        // The agent's signed report that the permanent code was used ends the lock.
        Assert.Equal(HttpStatusCode.Accepted, (await dev.Agent.PostAsJsonAsync("/v1/security-events", Event(dev, "unlock_code_used", c.Id, "kind:permanent;counter:1"))).StatusCode);
        l = Assert.Single(await Ok<List<VendorLockDto>>(await finance.GetAsync($"/v1/devices/{dev.Id}/locks")));
        Assert.Equal("unlocked", l.State);
        Assert.Equal("permanent_code", l.EndedBy);
        Assert.NotNull(l.Codes.Single(x => x.Counter == 1).UsedAt);
        Assert.Null(l.Codes.Single(x => x.Counter == 2).UsedAt);
        Assert.Equal("lock_already_ended", await Code(await finance.PostAsJsonAsync($"/v1/devices/{dev.Id}/locks/{c.Id}/unlock-codes",
            new IssueUnlockCodeRequest("permanent", null, "customer paid in full today"), Json)));

        // A second lock, ended online with vendor_unlock.
        var c2 = await Ok<CommandDto>(await LockAsync(finance, dev.Id, "stolen"));
        await ApproveAndApplyAsync(c2, dev);
        var unlock = await Ok<CommandDto>(await finance.PostAsJsonAsync($"/v1/devices/{dev.Id}/commands",
            new CreateCommandRequest("vendor_unlock", new JsonObject { ["lock_id"] = c2.Id.ToString() }, "device recovered by the police", null), Json));
        Assert.Equal("queued", unlock.State);
        await Ok<JsonObject>(await dev.Agent.PostAsJsonAsync($"/v1/agents/commands/{unlock.Id}/receipt", Receipt(unlock.Id, dev)));
        await Ok<JsonObject>(await dev.Agent.PostAsJsonAsync($"/v1/agents/commands/{unlock.Id}/result", Result(unlock.Id, dev)));
        var second = (await Ok<List<VendorLockDto>>(await finance.GetAsync($"/v1/devices/{dev.Id}/locks"))).Single(x => x.Id == c2.Id);
        Assert.Equal("online_unlock", second.EndedBy);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM audit_events WHERE action = 'vendor_lock.unlock_code_issued' AND target_id = @d AND after::jsonb->>'counter' = '2'",
            ("d", dev.Id.ToString())));
    }

    [Fact]
    public async Task A_notice_shown_72_hours_earlier_allows_a_non_payment_lock()
    {
        var enrolled = await EnrolledAsync();
        await QcNoticeAsync(enrolled, await UserAsync(Role.Operations));
        // Stand-in for a payment notice shown 73 hours ago (template publishing is covered by the notice tests).
        await SqlAsync("""
            SET session_replication_role = replica; -- terminal commands are immutable; this test back-dates one
            UPDATE commands SET payload = jsonb_set(payload, '{category}', '"payment"'), executed_at = now() - interval '73 hours'
            WHERE device_id = @d AND type = 'show_notice';
            SET session_replication_role = origin;
            """, ("d", enrolled.Id));
        var dev = await DispatchedAsync(enrolled: enrolled);
        Assert.Equal("awaiting_approval", (await Ok<CommandDto>(await LockAsync(await UserAsync(Role.Finance), dev.Id, "non_payment"))).State);
    }

    [Fact]
    public async Task Track_plan_tenants_cannot_lock()
    {
        Tenant = await F.CreateTenantAsync(plan: "track");
        var dev = await DispatchedAsync();
        var r = await LockAsync(await UserAsync(Role.Finance), dev.Id, "lost");
        Assert.Contains("plan_does_not_include_protect", await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Kill_switch_is_platform_signed_and_reaches_agents_in_the_heartbeat()
    {
        var dev = await DispatchedAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await (await UserAsync(Role.SecurityApprover)).PostAsJsonAsync("/v1/platform/lock-kill-switch",
            new SetLockKillSwitchRequest(true, "credential provider crash on pilot model"), Json)).StatusCode);
        var (owner, _) = await F.BuiltInClientAsync(TenantContext.PlatformTenantId, Role.PlatformOwner);
        var on = await Ok<LockKillSwitchDto>(await owner.PostAsJsonAsync("/v1/platform/lock-kill-switch",
            new SetLockKillSwitchRequest(true, "credential provider crash on pilot model"), Json));
        Assert.True(on.Active);

        var hb = await Ok<HeartbeatResponse>(await dev.Agent.PostAsJsonAsync("/v1/agents/heartbeat", Heartbeat()));
        Assert.True(hb.WatchdogRestore); // rdc_only customer: the watchdog restores the agent
        var statement = hb.LockControl!;
        Assert.Equal("lock_kill_switch", statement["kind"]!.GetValue<string>());
        Assert.True(statement["active"]!.GetValue<bool>());
        Assert.Equal(on.Seq, statement["seq"]!.GetValue<int>());
        Assert.True(Verifies(statement, dev.UpdateKeys!));

        await Ok<LockKillSwitchDto>(await owner.PostAsJsonAsync("/v1/platform/lock-kill-switch", new SetLockKillSwitchRequest(false, "fixed build 1.4.2 rolled out"), Json));
        hb = await Ok<HeartbeatResponse>(await dev.Agent.PostAsJsonAsync("/v1/agents/heartbeat", Heartbeat()));
        Assert.False(hb.LockControl!["active"]!.GetValue<bool>());
        Assert.Equal(on.Seq + 1, hb.LockControl!["seq"]!.GetValue<int>());
    }

    [Fact]
    public async Task Co_managed_devices_get_an_alert_only_watchdog_and_check_in_deadlines_need_disclosure()
    {
        var dev = await DispatchedAsync(managementModel: "co_managed");
        Assert.False((await Ok<HeartbeatResponse>(await dev.Agent.PostAsJsonAsync("/v1/agents/heartbeat", Heartbeat()))).WatchdogRestore);

        var finance = await UserAsync(Role.Finance);
        Task<HttpResponseMessage> Deadline(JsonNode? days) => finance.PostAsJsonAsync($"/v1/devices/{dev.Id}/commands",
            new CreateCommandRequest("set_checkin_deadline", new JsonObject { ["checkin_deadline_days"] = days }, "contract clause 9 offline protection", null), Json);
        Assert.Equal("invalid_payload", await Code(await Deadline(5)));
        Assert.Equal("queued", (await Ok<CommandDto>(await Deadline(14))).State);
        Assert.Equal("queued", (await Ok<CommandDto>(await Deadline(null))).State);

        var undisclosed = await DispatchedAsync(lockAllowed: false);
        var r = await finance.PostAsJsonAsync($"/v1/devices/{undisclosed.Id}/commands",
            new CreateCommandRequest("set_checkin_deadline", new JsonObject { ["checkin_deadline_days"] = 14 }, "contract clause 9 offline protection", null), Json);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
    }

    [Fact]
    public async Task BitLocker_keys_and_BIOS_passwords_are_escrowed_and_revealed_only_with_a_reason()
    {
        var dev = await EnrolledAsync();
        const string password = "111111-222222-333333-444444-555555-666666-777777-888888";
        var protector = "{" + Guid.NewGuid().ToString().ToUpperInvariant() + "}";
        Assert.Equal("invalid_escrow", await Code(await dev.Agent.PostAsJsonAsync("/v1/agents/escrow/bitlocker",
            new BitLockerEscrowRequest("C:", protector, "1234"), Json)));
        Assert.Equal(HttpStatusCode.NoContent, (await dev.Agent.PostAsJsonAsync("/v1/agents/escrow/bitlocker", new BitLockerEscrowRequest("C:", protector, password), Json)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await dev.Agent.PostAsJsonAsync("/v1/agents/escrow/bitlocker", new BitLockerEscrowRequest("C:", protector, password), Json)).StatusCode);

        var op = await UserAsync(Role.Operations);
        var listed = Assert.Single(await Ok<List<EscrowedSecretDto>>(await op.GetAsync($"/v1/devices/{dev.Id}/escrow")));
        Assert.Equal("bitlocker_recovery", listed.Kind);
        Assert.DoesNotContain("111111", await (await op.GetAsync($"/v1/devices/{dev.Id}/escrow")).Content.ReadAsStringAsync());
        Assert.DoesNotContain("111111", await ScalarTextAsync("SELECT encode(wrapped, 'escape') FROM escrowed_secrets WHERE device_id = @id", dev.Id));
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync($"/v1/devices/{dev.Id}/escrow/{listed.Id}/reveal",
            new RevealSecretRequest("customer locked out at boot"), Json)).StatusCode);

        var approver = await UserAsync(Role.SecurityApprover);
        Assert.Equal("reason_required", await Code(await approver.PostAsJsonAsync($"/v1/devices/{dev.Id}/escrow/{listed.Id}/reveal", new RevealSecretRequest("x"), Json)));
        var revealed = await Ok<RevealedSecretDto>(await approver.PostAsJsonAsync($"/v1/devices/{dev.Id}/escrow/{listed.Id}/reveal",
            new RevealSecretRequest("customer locked out at boot"), Json));
        Assert.Equal(password, revealed.Value);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM audit_events WHERE action = 'escrow.revealed' AND target_id = @d", ("d", dev.Id.ToString())));

        var bios1 = await Ok<RevealedSecretDto>(await approver.PostAsJsonAsync($"/v1/devices/{dev.Id}/escrow/bios-password",
            new NewBiosPasswordRequest("dell", "provisioning: set supervisor password"), Json));
        Assert.Equal(16, bios1.Value.Length);
        Assert.Equal("invalid_oem", await Code(await approver.PostAsJsonAsync($"/v1/devices/{dev.Id}/escrow/bios-password",
            new NewBiosPasswordRequest("acer", "provisioning: set supervisor password"), Json)));
        var bios2 = await Ok<RevealedSecretDto>(await approver.PostAsJsonAsync($"/v1/devices/{dev.Id}/escrow/bios-password",
            new NewBiosPasswordRequest("dell", "rotated after technician left"), Json));
        Assert.NotEqual(bios1.Value, bios2.Value);
        var all = await Ok<List<EscrowedSecretDto>>(await op.GetAsync($"/v1/devices/{dev.Id}/escrow"));
        Assert.NotNull(all.Single(s => s.Id == bios1.Secret.Id).SupersededAt);
        Assert.Null(all.Single(s => s.Id == bios2.Secret.Id).SupersededAt);
    }

    private static JsonObject Heartbeat() => new()
    {
        ["schema_version"] = 1, ["agent_version"] = "1.0.0", ["os_edition"] = "Windows 11 Pro", ["os_build"] = "10.0.22631.4460", ["uptime_s"] = 3600,
        ["power_source"] = "ac", ["battery_percent"] = 80, ["network_type"] = "wifi", ["service_health"] = "healthy",
        ["policy_version_applied"] = null, ["agent_clock"] = DateTimeOffset.UtcNow.ToString("O"),
    };

    private async Task<string> ScalarTextAsync(string sql, Guid id)
    {
        await using var c = new Npgsql.NpgsqlConnection(F.SuperCs);
        await c.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("id", id);
        return (await cmd.ExecuteScalarAsync())?.ToString() ?? "";
    }

    private static bool Verifies(JsonObject statement, IReadOnlyList<SigningKeyDto> keys)
    {
        var sig = Convert.FromBase64String(statement["signature"]!.GetValue<string>());
        var unsigned = statement.DeepClone().AsObject();
        unsigned.Remove("signature");
        var key = keys.Single(k => k.KeyId == statement["key_id"]!.GetValue<string>());
        using var ec = ECDsa.Create();
        ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(key.PublicKeySpki), out _);
        return ec.VerifyData(Encoding.UTF8.GetBytes(Jcs.Canonicalize(unsigned.ToJsonString())), sig, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    }
}
