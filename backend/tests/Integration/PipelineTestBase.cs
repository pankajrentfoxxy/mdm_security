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

/// <summary>Shared setup for tests that drive devices through enrollment, dispatch and the command pipeline.</summary>
public abstract class PipelineTestBase(RdcFixture f)
{
    protected RdcFixture F => f;

    protected static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    protected sealed record Device(Guid Id, X509Certificate2 Cert, ECDsa Key, IReadOnlyList<SigningKeyDto> SigningKeys, HttpClient Agent,
        string? UnlockKey = null, IReadOnlyList<SigningKeyDto>? UpdateKeys = null);

    protected static async Task<T> Ok<T>(HttpResponseMessage r)
    {
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
        return (await r.Content.ReadFromJsonAsync<T>(Json))!;
    }

    protected static async Task<string?> Code(HttpResponseMessage r) =>
        (await r.Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("code", out var c) ? c.GetString() : null;

    /// <summary>Tenant the helpers act in: null = RentFoxxy through the static IdP; set = built-in accounts of that tenant.</summary>
    protected Guid? Tenant { get; set; }

    protected async Task<HttpClient> UserAsync(params Role[] roles)
    {
        if (Tenant is { } t) return (await f.BuiltInClientAsync(t, roles)).Client;
        var sub = RdcFixture.NewSub();
        await f.SeedUserAsync(sub, roles);
        return f.Client(sub, autoIdempotency: true);
    }

    protected async Task SqlAsync(string sql, params (string, object)[] p)
    {
        await using var c = new NpgsqlConnection(f.SuperCs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in p) cmd.Parameters.AddWithValue(n, v);
        await cmd.ExecuteNonQueryAsync();
    }

    protected async Task<long> ScalarAsync(string sql, params (string, object)[] p)
    {
        await using var c = new NpgsqlConnection(f.SuperCs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in p) cmd.Parameters.AddWithValue(n, v);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    protected async Task<Device> EnrolledAsync(bool businessCritical = false)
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
        return new Device(d.Id, cert, key, e.CommandSigningKeys, f.AgentClient(cert), e.UnlockKey, e.UpdateSigningKeys);
    }

    /// <summary>Enrolled + QC passed + dispatched on an active contract of a customer with the given lock flag.</summary>
    protected async Task<Device> DispatchedAsync(bool lockAllowed = true, bool businessCritical = false, Device? enrolled = null,
        string managementModel = "rdc_only")
    {
        var dev = enrolled ?? await EnrolledAsync(businessCritical);
        await SqlAsync("UPDATE devices SET lifecycle_state = 'qc_passed' WHERE id = @id", ("id", dev.Id));
        var op = await UserAsync(Role.Operations);
        var cust = await Ok<CustomerDto>(await op.PostAsJsonAsync("/v1/customers",
            new CreateCustomerRequest("C-" + Guid.NewGuid().ToString("N")[..8], "Acme Pvt Ltd", managementModel, "it@acme.test", "pilot customer onboarding"), Json));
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

    protected static JsonObject Sign(JsonObject o, ECDsa key)
    {
        var bytes = Encoding.UTF8.GetBytes(Jcs.Canonicalize(o.ToJsonString()));
        o["signature"] = Convert.ToBase64String(key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        return o;
    }

    protected static JsonObject Receipt(Guid commandId, Device d) => Sign(new JsonObject
    {
        ["command_id"] = commandId.ToString(), ["device_id"] = d.Id.ToString(), ["kind"] = "receipt", ["at"] = DateTimeOffset.UtcNow.ToString("O"),
    }, d.Key);

    protected static JsonObject Result(Guid commandId, Device d, string code = "ok") => Sign(new JsonObject
    {
        ["command_id"] = commandId.ToString(), ["device_id"] = d.Id.ToString(), ["kind"] = "result", ["outcome"] = code == "ok" ? "executed" : "failed",
        ["result_code"] = code, ["detail"] = null, ["at"] = DateTimeOffset.UtcNow.ToString("O"),
    }, d.Key);

    protected static async Task<IReadOnlyList<JsonObject>> PollAsync(Device d, int wait = 0) =>
        (await Ok<AgentCommandsResponse>(await d.Agent.GetAsync($"/v1/agents/commands?wait={wait}"))).Commands;

    protected static Task<HttpResponseMessage> RequestAsync(HttpClient c, Guid deviceId, string type, bool ack = false, int? expires = null) =>
        c.PostAsJsonAsync($"/v1/devices/{deviceId}/commands",
            new CreateCommandRequest(type, null, "customer reported device lost at airport", expires, ack), Json);

    /// <summary>Sends the QC test notice and acks it as the device would, so QC sign-off can pass.</summary>
    protected async Task QcNoticeAsync(Device dev, HttpClient op)
    {
        var c = await Ok<CommandDto>(await op.PostAsync($"/v1/devices/{dev.Id}/qc/test-notice", null));
        Assert.Equal("queued", c.State);
        await Ok<JsonObject>(await dev.Agent.PostAsJsonAsync($"/v1/agents/commands/{c.Id}/receipt", Receipt(c.Id, dev)));
        var result = Result(c.Id, dev);
        result.Remove("signature");
        result["shown_at"] = DateTimeOffset.UtcNow.ToString("O");
        await Ok<JsonObject>(await dev.Agent.PostAsJsonAsync($"/v1/agents/commands/{c.Id}/result", Sign(result, dev.Key)));
    }
}
