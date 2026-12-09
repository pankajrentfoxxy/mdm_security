using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Rdc.Contracts;
using Rdc.Platform.Security;

namespace Rdc.IntegrationTests;

public partial class AuthTests(RdcFixture f)
{
    /// <summary>Every admin endpoint the host exposes, discovered at runtime so new endpoints are covered automatically.</summary>
    private List<(string Method, string Path)> AdminEndpoints() =>
        f.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<RequirePermissionMetadata>() is not null)
            .SelectMany(e => (e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()?.HttpMethods ?? ["GET"])
                .Select(m => (m, RouteParam().Replace("/" + e.RoutePattern.RawText!.TrimStart('/'), Guid.NewGuid().ToString()))))
            .ToList();

    private static HttpRequestMessage Request(string method, string path) => new(new HttpMethod(method), path)
    {
        Content = method == "GET" ? null : new StringContent("{}", Encoding.UTF8, "application/json"),
        Headers = { { "Idempotency-Key", Guid.NewGuid().ToString() } },
    };

    private static async Task<string?> Code(HttpResponseMessage r) =>
        (await r.Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("code", out var c) ? c.GetString() : null;

    [Fact]
    public void There_are_admin_endpoints_to_check() => Assert.True(AdminEndpoints().Count >= 5);

    [Fact]
    public async Task Every_admin_endpoint_requires_a_token()
    {
        var client = f.Client();
        foreach (var (m, p) in AdminEndpoints())
        {
            var r = await client.SendAsync(Request(m, p));
            Assert.True(r.StatusCode == HttpStatusCode.Unauthorized, $"{m} {p} returned {r.StatusCode}");
        }
    }

    [Fact]
    public async Task A_user_without_a_role_gets_403_on_every_admin_endpoint()
    {
        var client = f.Client(RdcFixture.NewSub()); // valid MFA token, auto-provisioned, no role
        foreach (var (m, p) in AdminEndpoints())
        {
            var r = await client.SendAsync(Request(m, p));
            Assert.True(r.StatusCode == HttpStatusCode.Forbidden, $"{m} {p} returned {r.StatusCode}");
            Assert.Equal("no_role", await Code(r));
        }
    }

    [Fact]
    public async Task Token_without_mfa_is_rejected()
    {
        var sub = RdcFixture.NewSub();
        await f.SeedUserAsync(sub, Role.Auditor);
        var r = await f.Client(sub, mfa: false).GetAsync("/v1/me");
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("mfa_required", await Code(r));
    }

    [Fact]
    public async Task Session_older_than_8_hours_is_rejected()
    {
        var sub = RdcFixture.NewSub();
        await f.SeedUserAsync(sub, Role.Auditor);
        var r = await f.Client(sub, authAge: TimeSpan.FromHours(9)).GetAsync("/v1/me");
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("session_expired", await Code(r));
    }

    [Fact]
    public async Task Me_returns_roles_and_permissions_and_login_is_audited()
    {
        var sub = RdcFixture.NewSub();
        var id = await f.SeedUserAsync(sub, Role.Auditor);
        var r = await f.Client(sub).GetAsync("/v1/me");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.True(r.Headers.Contains("X-Correlation-Id"));
        var me = await r.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("auditor", me.GetProperty("roles")[0].GetString());
        Assert.Contains(me.GetProperty("permissions").EnumerateArray(), p => p.GetString() == "audit_read");

        var events = await f.Client(sub).GetFromJsonAsync<JsonElement>($"/v1/audit-events?target_type=user&target_id={id}&action=auth.login");
        Assert.Single(events.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Forbidden_action_is_denied_and_audited()
    {
        var sub = RdcFixture.NewSub();
        await f.SeedUserAsync(sub, Role.Auditor);
        var target = await f.SeedUserAsync(RdcFixture.NewSub());
        var client = f.Client(sub);
        var req = Request("POST", $"/v1/users/{target}/role-assignments");
        req.Content = JsonContent.Create(new { role = "security_admin", reason = "trying to escalate privileges" });
        var r = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.Equal("forbidden", await Code(r));

        var denied = await client.GetFromJsonAsync<JsonElement>("/v1/audit-events?action=access.denied&limit=200");
        Assert.Contains(denied.GetProperty("items").EnumerateArray(),
            e => e.GetProperty("target_id").GetString() == $"POST /v1/users/{target}/role-assignments");
    }

    [Fact]
    public async Task Role_grant_requires_recent_step_up()
    {
        var admin = RdcFixture.NewSub();
        await f.SeedUserAsync(admin, Role.PlatformAdmin);
        var target = await f.SeedUserAsync(RdcFixture.NewSub());

        var stale = Request("POST", $"/v1/users/{target}/role-assignments");
        stale.Content = JsonContent.Create(new { role = "auditor", reason = "quarterly audit access" });
        var r = await f.Client(admin, authAge: TimeSpan.FromMinutes(10)).SendAsync(stale);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("step_up_required", await Code(r));
        Assert.Contains("insufficient_user_authentication", r.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);

        var fresh = Request("POST", $"/v1/users/{target}/role-assignments");
        fresh.Content = JsonContent.Create(new { role = "auditor", reason = "quarterly audit access" });
        r = await f.Client(admin).SendAsync(fresh);
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
    }

    [Fact]
    public async Task Admins_cannot_grant_roles_to_themselves()
    {
        var admin = RdcFixture.NewSub();
        var id = await f.SeedUserAsync(admin, Role.PlatformAdmin);
        var req = Request("POST", $"/v1/users/{id}/role-assignments");
        req.Content = JsonContent.Create(new { role = "security_approver", reason = "I would like more power" });
        var r = await f.Client(admin).SendAsync(req);
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.Equal("self_grant", await Code(r));
    }

    [Fact]
    public async Task Writes_are_idempotent_per_key()
    {
        var admin = RdcFixture.NewSub();
        await f.SeedUserAsync(admin, Role.PlatformAdmin);
        var target = await f.SeedUserAsync(RdcFixture.NewSub());
        var client = f.Client(admin);
        var key = Guid.NewGuid().ToString();

        HttpRequestMessage Grant(string reason) => new(HttpMethod.Post, $"/v1/users/{target}/role-assignments")
        {
            Content = JsonContent.Create(new { role = "finance", reason }),
            Headers = { { "Idempotency-Key", key } },
        };

        var first = await client.SendAsync(Grant("finance review access"));
        var retry = await client.SendAsync(Grant("finance review access"));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await retry.Content.ReadAsStringAsync());
        Assert.True(retry.Headers.Contains("Idempotent-Replay"));

        var reuse = await client.SendAsync(Grant("a different request body"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reuse.StatusCode);

        var noKey = new HttpRequestMessage(HttpMethod.Post, $"/v1/users/{target}/role-assignments")
        { Content = JsonContent.Create(new { role = "auditor", reason = "missing key request" }) };
        var missing = await client.SendAsync(noKey);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal("idempotency_key_required", await Code(missing));
    }

    [Fact]
    public async Task Health_endpoints_are_public()
    {
        Assert.Equal(HttpStatusCode.OK, (await f.Client().GetAsync("/healthz")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await f.Client().GetAsync("/readyz")).StatusCode);
    }

    [GeneratedRegex(@"\{[^}]+\}")]
    private static partial Regex RouteParam();
}
