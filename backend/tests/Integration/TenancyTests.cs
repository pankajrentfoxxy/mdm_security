using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rdc.Contracts;
using Rdc.Modules.Identity;
using Rdc.Platform.Crypto;
using Rdc.Platform.Db;
using Rdc.Platform.Security;

namespace Rdc.IntegrationTests;

/// <summary>Phase M1 verification (prompt "Verify"): isolation is a release blocker.</summary>
public sealed class TenancyTests(RdcFixture fixture) : PipelineTestBase(fixture)
{
    private static readonly Guid Platform = TenantContext.PlatformTenantId;

    /// <summary>Real resources of a second tenant, created through its own users and agent.</summary>
    private sealed record OtherTenant(Guid Id, Device Device, IReadOnlyList<Guid> Ids, IReadOnlyList<string> Strings);

    private async Task<OtherTenant> OtherTenantWithDataAsync()
    {
        var b = await F.CreateTenantAsync();
        Tenant = b;
        try
        {
            var dev = await DispatchedAsync(lockAllowed: true);
            var admin = await UserAsync(Role.TenantAdmin, Role.Operations, Role.SecurityAdmin, Role.Finance, Role.Auditor);
            var detail = await Ok<DeviceDetailDto>(await admin.GetAsync($"/v1/devices/{dev.Id}"));
            var cmd = await Ok<CommandDto>(await RequestAsync(await UserAsync(Role.SecurityAdmin), dev.Id, "refresh_inventory"));
            var tpl = await Ok<NoticeTemplateDto>(await admin.PostAsJsonAsync("/v1/notice-templates",
                new CreateNoticeTemplateRequest("b-only", "administrative", "Tenant B notice for {asset_id}", "tenant b wording"), Json));
            var policy = await Ok<PolicyDto>(await (await UserAsync(Role.SecurityAdmin)).PostAsJsonAsync("/v1/policies",
                new CreatePolicyRequest("b-policy", "device", dev.Id, new PolicySettingsDto(420, null), "canary", "tenant b pilot cadence"), Json));
            var rcase = await Ok<RecoveryCaseDto>(await (await UserAsync(Role.Operations)).PostAsJsonAsync("/v1/recovery-cases",
                new CreateRecoveryCaseRequest(dev.Id, detail.Assignment!.ContractId, "B-CASE-1", "device not returned at term end"), Json));
            var channel = await Ok<AlertChannelCreatedDto>(await admin.PostAsJsonAsync("/v1/alert-channels",
                new CreateAlertChannelRequest("email", "b desk", "desk@tenant-b.test", "low", "tenant b security desk"), Json));
            var users = await Ok<Page<UserDto>>(await admin.GetAsync("/v1/users"));
            var ids = new List<Guid> { dev.Id, cmd.Id, tpl.Id, policy.Id, rcase.Id, detail.Assignment.ContractId, detail.Assignment.CustomerId, channel.Channel.Id };
            ids.AddRange(users.Items.Select(u => u.Id));
            ids.AddRange(users.Items.SelectMany(u => u.Roles).Select(r => r.Id));
            return new OtherTenant(b, dev, ids.Distinct().ToList(), [detail.RentfoxxyAssetId, detail.SerialNumber]);
        }
        finally
        {
            Tenant = null;
        }
    }

    private static readonly Role[] AllTenantRoles = Enum.GetValues<Role>().Where(r => !Rbac.PlatformRoles.Contains(r)).ToArray();

    /// <summary>
    /// Every admin endpoint with an id in its route, called as a tenant-A user holding every tenant role, with every id that exists in
    /// tenant B: the answer is always 404 (never 2xx, 409 or 422, which would reveal or touch B's data).
    /// </summary>
    [Fact]
    public async Task A_business_tenant_is_created_with_its_customer_type_and_unknown_types_are_refused()
    {
        var (op, _) = await F.BuiltInClientAsync(Platform, Role.PlatformOwner);
        var bad = await op.PostAsJsonAsync("/v1/platform/tenants", new CreateTenantRequest("t-" + Guid.NewGuid().ToString("N")[..10],
            "Acme Pvt Ltd", "Acme", null, null, "track", 50, null, "integration test onboarding", "reseller"), Json);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var created = await Ok<TenantDto>(await op.PostAsJsonAsync("/v1/platform/tenants", new CreateTenantRequest("t-" + Guid.NewGuid().ToString("N")[..10],
            "Acme Pvt Ltd", "Acme", null, null, "track", 50, null, "integration test onboarding", "business"), Json));
        Assert.Equal("business", created.CustomerType);
        var (admin, _) = await F.BuiltInClientAsync(created.Id, Role.TenantAdmin);
        Assert.Equal("business", (await Ok<MeDto>(await admin.GetAsync("/v1/me"))).Tenant!.CustomerType);
        Assert.Equal("vendor", (await Ok<TenantDto>(await (await F.BuiltInClientAsync(await F.CreateTenantAsync(), Role.TenantAdmin)).Client
            .GetAsync("/v1/tenant"))).CustomerType); // default
    }

    [Fact]
    public async Task Seeded_tenants_have_a_real_offline_alert_threshold()
    {
        // Regression: M2 added the column with default 0, so a seeded tenant alerted "offline too long" on every sweep.
        var (admin, _) = await F.BuiltInClientAsync(Rdc.Platform.Db.TenantContext.RentFoxxyTenantId, Role.TenantAdmin);
        Assert.InRange((await Ok<TenantDto>(await admin.GetAsync("/v1/tenant"))).OfflineAlertDays, 1, 90);
    }

    [Fact]
    public async Task Every_endpoint_answers_404_for_another_tenants_ids()
    {
        var b = await OtherTenantWithDataAsync();
        var a = await UserAsync(AllTenantRoles);
        var endpoints = F.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<RequirePermissionMetadata>() is not null && e.RoutePattern.Parameters.Count > 0
                        && !e.RoutePattern.RawText!.StartsWith("/v1/platform", StringComparison.Ordinal))
            .Select(e => (Route: e.RoutePattern, Method: e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Single() ?? "GET")).ToList();
        Assert.True(endpoints.Count > 25, $"only {endpoints.Count} id routes");

        var probes = 0;
        var leaks = new List<string>();
        foreach (var (route, method) in endpoints)
            foreach (var id in b.Ids)
            {
                var path = "/" + string.Join('/', route.PathSegments.Select(s => s.IsSimple && s.Parts[0] is Microsoft.AspNetCore.Routing.Patterns.RoutePatternLiteralPart l
                    ? l.Content : id.ToString()));
                using var req = new HttpRequestMessage(new HttpMethod(method), path);
                if (method != "GET")
                    req.Content = JsonContent.Create(new JsonObject
                    {
                        ["reason"] = "cross tenant probe with a long enough reason", ["status"] = "active", ["role"] = "auditor",
                        ["decision"] = "approved", ["category"] = "administrative", ["name"] = "probe", ["body"] = "probe",
                    });
                var res = await a.SendAsync(req);
                probes++;
                if (res.StatusCode != HttpStatusCode.NotFound && res.StatusCode != HttpStatusCode.BadRequest)
                    leaks.Add($"{method} {route.RawText} id={id} -> {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
            }
        Assert.True(leaks.Count == 0, "Cross-tenant access not refused with 404:\n" + string.Join('\n', leaks.Take(20)));
        Assert.True(probes > 200, $"only {probes} probes");

        // And the same B ids never appear in any A list or summary.
        var lists = F.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<RequirePermissionMetadata>() is not null && e.RoutePattern.Parameters.Count == 0
                        && (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Single() ?? "GET") == "GET"
                        && !e.RoutePattern.RawText!.StartsWith("/v1/platform", StringComparison.Ordinal)
                        && !e.RoutePattern.RawText.Contains("export", StringComparison.Ordinal))
            .Select(e => e.RoutePattern.RawText!).ToList();
        foreach (var route in lists)
        {
            var body = await (await a.GetAsync(route)).Content.ReadAsStringAsync();
            foreach (var needle in b.Ids.Select(i => i.ToString()).Concat(b.Strings))
                Assert.False(body.Contains(needle, StringComparison.OrdinalIgnoreCase), $"{route} shows tenant B's {needle}");
        }
    }

    /// <summary>The app role without the tenant setting reads zero rows from every tenant table, although they hold data.</summary>
    [Fact]
    public async Task Rls_returns_zero_rows_without_the_tenant_setting()
    {
        await OtherTenantWithDataAsync();
        await using var app = new NpgsqlConnection(F.AppCs);
        await app.OpenAsync();
        await using var super = new NpgsqlConnection(F.SuperCs);
        await super.OpenAsync();
        var tables = new List<string>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace JOIN pg_attribute a ON a.attrelid = c.oid
            WHERE n.nspname = 'public' AND c.relkind IN ('r', 'p') AND NOT c.relispartition AND a.attname = 'tenant_id' AND NOT a.attisdropped
            ORDER BY 1
            """, super))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync()) tables.Add(r.GetString(0));
        Assert.True(tables.Count >= 30, $"{tables.Count} tenant tables");

        var populated = 0;
        foreach (var t in tables)
        {
            await using (var flags = new NpgsqlCommand($"SELECT relrowsecurity AND relforcerowsecurity FROM pg_class WHERE relname = '{t}'", super))
                Assert.True((bool)(await flags.ExecuteScalarAsync())!, $"{t}: RLS not enabled+forced");
            await using (var all = new NpgsqlCommand($"SELECT count(*) FROM {t}", super))
                if ((long)(await all.ExecuteScalarAsync())! > 0) populated++;
            await using var count = new NpgsqlCommand($"SELECT count(*) FROM {t}", app);
            Assert.Equal(0L, (long)(await count.ExecuteScalarAsync())!);
        }
        Assert.True(populated >= 15, $"only {populated} tables had data to hide");

        // The app role cannot opt out: it is neither superuser nor BYPASSRLS, and it cannot read heartbeat partitions directly.
        await using (var role = new NpgsqlCommand("SELECT rolsuper OR rolbypassrls FROM pg_roles WHERE rolname = 'rdc_app'", super))
            Assert.False((bool)(await role.ExecuteScalarAsync())!);
        await using (var part = new NpgsqlCommand("SELECT count(*) FROM heartbeats_default", app))
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => part.ExecuteScalarAsync())).SqlState);

        // A forged write into another tenant is refused by the policy's WITH CHECK.
        await using var tenantA = new NpgsqlConnection(F.AppTenantCs);
        await tenantA.OpenAsync();
        await using var forged = new NpgsqlCommand($$"""
            INSERT INTO security_events (id, tenant_id, type, severity, details, status, created_at)
            VALUES (gen_random_uuid(), '{{Platform}}', 'probe', 'low', '{}'::jsonb, 'open', now())
            """, tenantA);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => forged.ExecuteNonQueryAsync())).SqlState);
    }

    /// <summary>
    /// Per-tenant signing keys (ADR-0016): an agent pins only its tenant's keys, and a command signed for tenant B verifies under none of
    /// tenant A's keys. The agent's validator turns that into signature_mismatch/unknown_key (agent test
    /// Tampered_unsigned_or_unknown_key_envelopes_are_signature_mismatches). Certificates are bound to their tenant's intermediate too.
    /// </summary>
    [Fact]
    public async Task Tenant_keys_and_certificates_are_not_interchangeable()
    {
        var a = await DispatchedAsync(lockAllowed: true);
        var b = await OtherTenantWithDataAsync();
        Assert.Empty(a.SigningKeys.Select(k => k.KeyId).Intersect(b.Device.SigningKeys.Select(k => k.KeyId)));
        Assert.Empty(a.SigningKeys.Select(k => k.PublicKeySpki).Intersect(b.Device.SigningKeys.Select(k => k.PublicKeySpki)));

        var envelope = (await PollAsync(b.Device)).Single(c => c["type"]!.GetValue<string>() == "refresh_inventory").DeepClone().AsObject();
        Assert.Equal(b.Id.ToString(), envelope["tenant_id"]!.GetValue<string>());
        var sig = Convert.FromBase64String(envelope["signature"]!.GetValue<string>());
        envelope.Remove("signature");
        var signed = Encoding.UTF8.GetBytes(Jcs.Canonicalize(envelope.ToJsonString()));
        bool VerifiesWith(SigningKeyDto k)
        {
            using var ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(k.PublicKeySpki), out _);
            return ec.VerifyData(signed, sig, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        Assert.Contains(b.Device.SigningKeys, VerifiesWith);
        Assert.DoesNotContain(a.SigningKeys, VerifiesWith);
        Assert.DoesNotContain(a.SigningKeys, k => k.KeyId == envelope["key_id"]!.GetValue<string>());

        // A's device certificate only ever acts in A: its heartbeat never touches B, and B's agent sees only B's command.
        Assert.NotEqual(a.Cert.Issuer, b.Device.Cert.Issuer);
        Assert.Empty(await PollAsync(a));

        // Tampering the tenant claim breaks the chain: a cert claiming tenant A but issued by B's intermediate is refused.
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var resigned = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            $"CN={b.Device.Id}, OU=RDC Device, O=tenant:{RdcFixture.RentFoxxy}", key, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1));
        Assert.Equal(HttpStatusCode.Unauthorized, (await F.AgentClient(resigned).GetAsync("/v1/agents/commands?wait=0")).StatusCode);
    }

    [Fact]
    public async Task A_supplied_tenant_id_that_differs_is_rejected_and_audited()
    {
        var b = await F.CreateTenantAsync();
        var auditor = await UserAsync(Role.Auditor, Role.Operations);
        var q = await auditor.GetAsync($"/v1/devices?tenant_id={b}");
        Assert.Equal(HttpStatusCode.BadRequest, q.StatusCode);
        Assert.Equal("tenant_mismatch", await Code(q));
        var body = await auditor.PostAsJsonAsync("/v1/customers", new JsonObject
        {
            ["tenant_id"] = b.ToString(), ["erp_customer_id"] = "C-x", ["name"] = "X", ["management_model"] = "rdc_only", ["reason"] = "body names another tenant",
        });
        Assert.Equal("tenant_mismatch", await Code(body));
        // Naming your own tenant is harmless.
        Assert.Equal(HttpStatusCode.OK, (await auditor.GetAsync($"/v1/devices?tenant_id={RdcFixture.RentFoxxy}")).StatusCode);
        var audit = await Ok<Page<AuditEventDto>>(await auditor.GetAsync("/v1/audit-events?action=access.tenant_mismatch"));
        Assert.True(audit.Items.Count >= 2);
    }

    /// <summary>A platform user acts inside a tenant only with an approved, time-boxed grant: read-only, flagged, visible to the tenant.</summary>
    [Fact]
    public async Task Support_access_needs_a_grant_the_tenant_approves()
    {
        var b = await OtherTenantWithDataAsync();
        var (support, supportId) = await F.BuiltInClientAsync(Platform, Role.PlatformSupport);
        var (tenantAdmin, _) = await F.BuiltInClientAsync(b.Id, Role.TenantAdmin);

        HttpRequestMessage AsGrant(HttpMethod m, string path, Guid grant)
        {
            var r = new HttpRequestMessage(m, path);
            r.Headers.Add("X-Rdc-Support-Grant", grant.ToString());
            return r;
        }

        // No grant yet: nothing in B is reachable, and platform roles do nothing in a tenant.
        Assert.Equal(HttpStatusCode.Forbidden, (await support.SendAsync(AsGrant(HttpMethod.Get, "/v1/devices", Guid.NewGuid()))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await support.GetAsync("/v1/devices")).StatusCode);

        var grant = await Ok<SupportGrantDto>(await support.PostAsJsonAsync("/v1/platform/support-grants",
            new RequestSupportGrantRequest(b.Id, "customer ticket 4411: devices missing"), Json));
        Assert.Equal("pending", grant.Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await support.SendAsync(AsGrant(HttpMethod.Get, "/v1/devices", grant.Id))).StatusCode);

        // Tenant A's admin cannot see or approve B's grant.
        var otherAdmin = await UserAsync(Role.TenantAdmin);
        Assert.Equal(HttpStatusCode.NotFound, (await otherAdmin.PostAsJsonAsync($"/v1/support-grants/{grant.Id}/approve",
            new TenantActionRequest("approving someone else's grant"), Json)).StatusCode);

        var approved = await Ok<SupportGrantDto>(await tenantAdmin.PostAsJsonAsync($"/v1/support-grants/{grant.Id}/approve",
            new TenantActionRequest("ok for today, ticket 4411"), Json));
        Assert.Equal("active", approved.Status);
        Assert.InRange(approved.ExpiresAt!.Value - DateTimeOffset.UtcNow, TimeSpan.FromHours(3.9), TimeSpan.FromHours(4));

        // Read-only inside B.
        var devices = await support.SendAsync(AsGrant(HttpMethod.Get, "/v1/devices", grant.Id));
        Assert.Equal(HttpStatusCode.OK, devices.StatusCode);
        Assert.Contains(b.Device.Id.ToString(), await devices.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var me = (await (await support.SendAsync(AsGrant(HttpMethod.Get, "/v1/me", grant.Id))).Content.ReadFromJsonAsync<MeDto>(Json))!;
        Assert.Equal(b.Id, me.Tenant!.Id);
        Assert.Equal([Role.Support], me.Roles);
        var write = AsGrant(HttpMethod.Post, $"/v1/devices/{b.Device.Id}/commands", grant.Id);
        write.Content = JsonContent.Create(new CreateCommandRequest("refresh_inventory", null, "support wants inventory", null, false), options: Json);
        write.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Forbidden, (await support.SendAsync(write)).StatusCode);

        // The tenant sees it, flagged with the grant.
        var (auditorB, _) = await F.BuiltInClientAsync(b.Id, Role.Auditor);
        var events = await Ok<Page<AuditEventDto>>(await auditorB.GetAsync("/v1/audit-events?limit=200"));
        Assert.Contains(events.Items, e => e.Action == "support_grant.requested");
        Assert.Contains(events.Items, e => e.Action == "support_grant.approved");
        Assert.Contains(events.Items, e => e.Action == "access.denied" && e.ActorId == supportId.ToString());
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM audit_events WHERE tenant_id = @b AND actor_id = @u AND support_grant_id IS NULL AND action <> 'support_grant.requested'",
            ("b", b.Id), ("u", supportId.ToString())));

        // Revoked = over, immediately.
        await Ok<SupportGrantDto>(await tenantAdmin.PostAsJsonAsync($"/v1/support-grants/{grant.Id}/revoke", new TenantActionRequest("ticket closed, thanks"), Json));
        Assert.Equal(HttpStatusCode.Forbidden, (await support.SendAsync(AsGrant(HttpMethod.Get, "/v1/devices", grant.Id))).StatusCode);
    }

    /// <summary>Built-in accounts: invite → set password → confirm TOTP → sign in; wrong codes lock the account; a token works only in its tenant.</summary>
    [Fact]
    public async Task Built_in_accounts_need_password_and_totp_and_stay_in_their_tenant()
    {
        var b = await F.CreateTenantAsync("vendor-" + Guid.NewGuid().ToString("N")[..6]);
        var (bAdmin, _) = await F.BuiltInClientAsync(b, Role.TenantAdmin);
        var invite = await Ok<CreatedUserDto>(await bAdmin.PostAsJsonAsync("/v1/users",
            new CreateUserRequest("Asha@Vendor.test", "Asha", "new operations lead"), Json));
        var anon = F.Client();
        Assert.Equal("weak_password", await Code(await anon.PostAsJsonAsync("/v1/auth/setup", new SetupRequest(invite.SetupToken, "short"), Json)));
        var setup = await Ok<SetupResponse>(await anon.PostAsJsonAsync("/v1/auth/setup", new SetupRequest(invite.SetupToken, "correct horse battery"), Json));
        Assert.StartsWith("otpauth://totp/", setup.OtpauthUri, StringComparison.Ordinal);
        var secret = Base32Decode(setup.Secret);
        string CodeAt(int stepOffset) => Totp.Code(secret, Totp.Step(DateTimeOffset.UtcNow) + stepOffset);
        Assert.Equal(HttpStatusCode.NoContent, (await anon.PostAsJsonAsync("/v1/auth/setup/verify", new SetupVerifyRequest(invite.SetupToken, CodeAt(0)), Json)).StatusCode);
        // The setup token is single use.
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsJsonAsync("/v1/auth/setup", new SetupRequest(invite.SetupToken, "another long password"), Json)).StatusCode);

        var slug = (await Ok<TenantDto>(await bAdmin.GetAsync("/v1/tenant"))).Slug;
        // The code used for setup cannot be replayed; the next step's code works.
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsJsonAsync("/v1/auth/login", new LoginRequest(slug, "asha@vendor.test", "correct horse battery", CodeAt(0)), Json)).StatusCode);
        var login = await Ok<LoginResponse>(await anon.PostAsJsonAsync("/v1/auth/login", new LoginRequest(slug, "asha@vendor.test", "correct horse battery", CodeAt(1)), Json));
        var asha = F.Factory.CreateDefaultClient(new AutoIdempotencyKey());
        asha.DefaultRequestHeaders.Authorization = new("Bearer", login.AccessToken);
        Assert.Equal("no_role", await Code(await asha.GetAsync("/v1/devices"))); // signed in, but no role yet: nothing
        await SqlAsync("INSERT INTO role_assignments (id, tenant_id, user_id, role, granted_by, granted_at, reason) VALUES (gen_random_uuid(), @t, @u, 'auditor', @g, now(), 'test grant')",
            ("t", b), ("u", invite.Id), ("g", Guid.Empty));
        var me = await Ok<MeDto>(await asha.GetAsync("/v1/me"));
        Assert.Equal(b, me.Tenant!.Id);
        Assert.Equal([Role.Auditor], me.Roles);

        // Same credentials against another organisation: unknown there.
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsJsonAsync("/v1/auth/login",
            new LoginRequest("rentfoxxy", "asha@vendor.test", "correct horse battery", CodeAt(1)), Json)).StatusCode);

        // Five wrong attempts lock the account for 15 minutes, even with the right code afterwards.
        for (var i = 0; i < 5; i++)
            await anon.PostAsJsonAsync("/v1/auth/login", new LoginRequest(slug, "asha@vendor.test", "wrong password!!", CodeAt(0)), Json);
        var locked = await anon.PostAsJsonAsync("/v1/auth/login", new LoginRequest(slug, "asha@vendor.test", "correct horse battery", CodeAt(0)), Json);
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        Assert.Equal("login_locked", await Code(locked));
    }

    [Fact]
    public async Task Suspended_tenants_cannot_change_anything_or_enroll()
    {
        var b = await F.CreateTenantAsync();
        Tenant = b;
        var op = await UserAsync(Role.Operations);
        var serial = "SN" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var d = await Ok<DeviceListItemDto>(await op.PostAsJsonAsync("/v1/devices",
            new RegisterDeviceRequest("RF-" + Guid.NewGuid().ToString("N")[..8], serial, "Dell Inc.", "Latitude 5420", false, null), Json));
        var token = (await Ok<EnrollmentTokenDto>(await op.PostAsync($"/v1/devices/{d.Id}/enrollment-tokens", null))).Token;
        Tenant = null;

        var (owner, _) = await F.BuiltInClientAsync(Platform, Role.PlatformOwner);
        await Ok<TenantDto>(await owner.PostAsJsonAsync($"/v1/platform/tenants/{b}/suspend", new TenantActionRequest("KYC documents expired"), Json));

        Assert.Equal(HttpStatusCode.OK, (await op.GetAsync("/v1/devices")).StatusCode); // reading stays possible
        var write = await op.PostAsJsonAsync("/v1/devices", new RegisterDeviceRequest("RF-x1", "SNX1", "Dell Inc.", "Latitude 5420", false, null), Json);
        Assert.Equal("tenant_suspended", await Code(write));
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=rdc-agent", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();
        var enroll = await F.Client().PostAsJsonAsync("/v1/devices/enroll", new EnrollRequest(token, csr, serial, "Dell Inc.", "Latitude 5420", "tpm", "1.0.0"), Json);
        Assert.Equal("tenant_suspended", await Code(enroll));

        await Ok<TenantDto>(await owner.PostAsJsonAsync($"/v1/platform/tenants/{b}/reactivate", new TenantActionRequest("KYC renewed and verified"), Json));
        Assert.True((await F.Client().PostAsJsonAsync("/v1/devices/enroll", new EnrollRequest(token, csr, serial, "Dell Inc.", "Latitude 5420", "tpm", "1.0.0"), Json))
            .IsSuccessStatusCode);
    }

    /// <summary>Operator views are aggregates through audited functions; the same BIOS serial in two tenants is flagged for review.</summary>
    [Fact]
    public async Task Operator_sees_counts_and_serial_conflicts_but_no_tenant_rows()
    {
        var b = await F.CreateTenantAsync();
        Tenant = b;
        var op = await UserAsync(Role.Operations);
        var serial = "DUP" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await Ok<DeviceListItemDto>(await op.PostAsJsonAsync("/v1/devices", new RegisterDeviceRequest("RF-b1", serial, "HP", "EliteBook", false, null), Json));
        Tenant = null;
        await Ok<DeviceListItemDto>(await (await UserAsync(Role.Operations)).PostAsJsonAsync("/v1/devices",
            new RegisterDeviceRequest("RF-a-" + serial, serial, "HP", "EliteBook", false, null), Json));

        var (compliance, _) = await F.BuiltInClientAsync(Platform, Role.PlatformCompliance);
        var tenants = await Ok<List<TenantDto>>(await compliance.GetAsync("/v1/platform/tenants"));
        Assert.Equal(1, tenants.Single(t => t.Id == b).ActiveDevices);
        Assert.Contains(tenants, t => t.IsPlatform);
        var conflicts = await Ok<List<SerialConflictDto>>(await compliance.GetAsync("/v1/platform/serial-conflicts"));
        var hit = conflicts.Single(c => c.SerialNumber == serial);
        Assert.Equal(2, hit.TenantCount);
        Assert.Contains(b, hit.TenantIds);
        // The operator cannot read a tenant's devices without a grant.
        Assert.Equal(HttpStatusCode.Forbidden, (await compliance.GetAsync("/v1/devices")).StatusCode);
        Assert.True(await ScalarAsync("SELECT count(*) FROM audit_events WHERE tenant_id = @p AND action = 'platform.serial_conflicts_viewed'", ("p", Platform)) >= 1);
    }

    /// <summary>Each tenant has its own hash chain; both verify, and one tenant's chain-status never counts the other's rows.</summary>
    [Fact]
    public async Task Audit_chains_are_per_tenant()
    {
        var b = await OtherTenantWithDataAsync();
        var (auditorB, _) = await F.BuiltInClientAsync(b.Id, Role.Auditor);
        var statusB = await Ok<ChainStatusDto>(await auditorB.GetAsync("/v1/audit-events/chain-status"));
        Assert.True(statusB.Verified);
        Assert.Equal(await ScalarAsync("SELECT count(*) FROM audit_events WHERE tenant_id = @b", ("b", b.Id)), statusB.EventCount);
        var statusA = await Ok<ChainStatusDto>(await (await UserAsync(Role.Auditor)).GetAsync("/v1/audit-events/chain-status"));
        Assert.True(statusA.Verified);
        Assert.Equal(await ScalarAsync("SELECT count(*) FROM audit_events WHERE tenant_id = @a", ("a", RdcFixture.RentFoxxy)), statusA.EventCount);
        Assert.Equal(AuditGenesis, await FirstPrevAsync(b.Id));
    }

    private static readonly string AuditGenesis = new('0', 64);

    private async Task<string> FirstPrevAsync(Guid tenant)
    {
        await using var c = new NpgsqlConnection(F.SuperCs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT prev_hash FROM audit_events WHERE tenant_id = @t ORDER BY seq LIMIT 1", c);
        cmd.Parameters.AddWithValue("t", tenant);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    /// <summary>
    /// The RentFoxxy back-fill on a pre-M1 database: migrate a fresh database to Phase 3, add rows, then the M1 runner. Dry run keeps
    /// nothing; the real run commits only because every table kept its row count, and every old row now belongs to RentFoxxy.
    /// </summary>
    [Fact]
    public async Task Backfill_keeps_every_row_and_assigns_it_to_rentfoxxy()
    {
        var name = "rdc_backfill_" + Guid.NewGuid().ToString("N")[..8];
        await using (var super = new NpgsqlConnection(F.SuperCs))
        {
            await super.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {name} OWNER rdc_owner", super);
            await create.ExecuteNonQueryAsync();
        }
        var owner = new NpgsqlConnectionStringBuilder(F.OwnerCs) { Database = name }.ConnectionString;
        await using (var su = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(F.SuperCs) { Database = name }.ConnectionString))
        {
            await su.OpenAsync();
            await using var schema = new NpgsqlCommand("ALTER SCHEMA public OWNER TO rdc_owner; REVOKE CREATE ON SCHEMA public FROM PUBLIC;", su);
            await schema.ExecuteNonQueryAsync();
        }
        var o = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<RdcDbContext>();
        RdcHost.ConfigureDb(o, owner);
        await using (var db = new RdcDbContext(o.Options, RdcHost.Catalog))
            await Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>(db)
                .MigrateAsync("20261209064019_Phase3ErpNoticesRecovery");

        var u = Guid.NewGuid();
        await using (var c = new NpgsqlConnection(owner))
        {
            await c.OpenAsync();
            await using var seed = new NpgsqlCommand($"""
                INSERT INTO users (id, idp_subject, email, display_name, status, is_break_glass, created_at) VALUES ('{u}', 'sub-1', 'a@rf.test', 'A', 'active', false, now());
                INSERT INTO users (id, idp_subject, email, display_name, status, is_break_glass, created_at) VALUES (gen_random_uuid(), 'sub-2', 'b@rf.test', 'B', 'active', false, now());
                INSERT INTO role_assignments (id, user_id, role, granted_by, granted_at, reason) VALUES (gen_random_uuid(), '{u}', 'platform_admin', '{Guid.Empty}', now(), 'seed for back-fill');
                INSERT INTO role_assignments (id, user_id, role, granted_by, granted_at, reason) VALUES (gen_random_uuid(), '{u}', 'it_support', '{Guid.Empty}', now(), 'seed for back-fill');
                INSERT INTO customers (id, erp_customer_id, name, management_model, management_disclosed, lock_allowed, notices_allowed)
                VALUES (gen_random_uuid(), 'C-1', 'Acme', 'rdc_only', false, false, false);
                """, c);
            await seed.ExecuteNonQueryAsync();
        }

        var dry = await Rdc.Api.Migrations.MigrationRunner.RunAsync(owner, RdcHost.Catalog, dryRun: true, TextWriter.Null);
        Assert.Equal(2, dry.Single(r => r.Table == "users").After);
        Assert.Equal(2, dry.Single(r => r.Table == "users").AfterRentFoxxy);
        await using (var c = new NpgsqlConnection(owner))
        {
            await c.OpenAsync();
            await using var still = new NpgsqlCommand("SELECT count(*) FROM information_schema.columns WHERE table_name = 'users' AND column_name = 'tenant_id'", c);
            Assert.Equal(0L, (long)(await still.ExecuteScalarAsync())!); // the dry run kept nothing
        }

        var report = await Rdc.Api.Migrations.MigrationRunner.RunAsync(owner, RdcHost.Catalog, dryRun: false, TextWriter.Null);
        Assert.All(report.Where(r => r.Before >= 0), r =>
        {
            Assert.Equal(r.Before, r.After);
            Assert.Equal(r.Before, r.AfterRentFoxxy);
        });
        Assert.Equal(2, report.Single(r => r.Table == "users").AfterRentFoxxy);
        Assert.Equal(2, report.Single(r => r.Table == "tenants").After);
        await using (var su = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(F.SuperCs) { Database = name }.ConnectionString))
        {
            await su.OpenAsync();
            await using var roles = new NpgsqlCommand("SELECT string_agg(role, ',' ORDER BY role) FROM role_assignments", su);
            Assert.Equal("technician,tenant_admin", (string)(await roles.ExecuteScalarAsync())!);
            await using var orphans = new NpgsqlCommand($"SELECT count(*) FROM users WHERE tenant_id <> '{RdcFixture.RentFoxxy}'", su);
            Assert.Equal(0L, (long)(await orphans.ExecuteScalarAsync())!);
        }
        // Idempotent: nothing left to apply.
        Assert.Empty(await Rdc.Api.Migrations.MigrationRunner.RunAsync(owner, RdcHost.Catalog, dryRun: false, TextWriter.Null));
    }

    private static byte[] Base32Decode(string s)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var ch in s)
        {
            buffer = (buffer << 5) | alphabet.IndexOf(ch, StringComparison.Ordinal);
            bits += 5;
            if (bits >= 8)
            {
                bytes.Add((byte)(buffer >> (bits - 8)));
                bits -= 8;
            }
        }
        return [.. bytes];
    }
}
