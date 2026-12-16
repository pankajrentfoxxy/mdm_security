using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Rdc.Contracts;
using Rdc.Modules.Identity;
using Microsoft.Extensions.Logging;
using Rdc.Platform.Db;
using Rdc.Platform.Storage;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(Rdc.IntegrationTests.RdcFixture))]
// One shared database: tests that tamper with the audit chain must not interleave with chain checks.
[assembly: CollectionBehavior(CollectionBehavior.CollectionPerAssembly)]

namespace Rdc.IntegrationTests;

/// <summary>One PostgreSQL 16 container + migrated schema + API host per test run.</summary>
public sealed class RdcFixture : IAsyncLifetime
{
    public const string Issuer = "https://test-idp.rdc.local";
    public const string CertHeader = "X-Client-Cert";
    public const string GatewaySecret = "test-gateway-secret";
    public const string ErpInboundSecret = "test-erp-inbound-secret-0123456789abcdef";
    public const string ErpOutboundSecret = "test-erp-outbound-secret-0123456789abcdef";
    public const string CrmBaseUrl = "https://crm.test/api/rdc";
    private static readonly RsaSecurityKey SigningKey = new(RSA.Create(2048)) { KeyId = "test" };

    private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder("postgres:16")
        .WithPassword("postgres_test")
        .WithResourceMapping(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "postgres-init.sql")), DotNet.Testcontainers.Builders.FilePath.Of("/docker-entrypoint-initdb.d/00-init.sql"))
        .Build();

    public WebApplicationFactory<Program> Factory { get; private set; } = null!;
    public string AppCs { get; private set; } = "";
    public string OwnerCs { get; private set; } = "";
    public string SuperCs { get; private set; } = "";
    /// <summary>App / owner role with the RLS tenant setting for RentFoxxy (tenant #1) applied at connect, for raw-SQL tests.</summary>
    public string AppTenantCs { get; private set; } = "";
    public string OwnerTenantCs { get; private set; } = "";
    public static readonly Guid RentFoxxy = TenantContext.RentFoxxyTenantId;
    public InMemoryObjectStore Store { get; } = new();
    /// <summary>Stands in for the CRM module (outbox deliveries, reconciliation reads).</summary>
    public StubCrm Crm { get; } = new();

    /// <summary>Stands in for customers' alert webhooks; alert emails are written to <see cref="MailDirectory"/>.</summary>
    public StubAlerts Alerts { get; } = new();
    public string MailDirectory { get; } = Directory.CreateTempSubdirectory("rdc-test-mail-").FullName;

    public async ValueTask InitializeAsync()
    {
        await _pg.StartAsync();
        var b = new NpgsqlConnectionStringBuilder(_pg.GetConnectionString()) { Database = "rdc" };
        SuperCs = b.ConnectionString;
        OwnerCs = new NpgsqlConnectionStringBuilder(SuperCs) { Username = "rdc_owner", Password = "rdc_owner_dev" }.ConnectionString;
        AppCs = new NpgsqlConnectionStringBuilder(SuperCs) { Username = "rdc_app", Password = "rdc_app_dev" }.ConnectionString;
        AppTenantCs = new NpgsqlConnectionStringBuilder(AppCs) { Options = $"-c rdc.tenant_id={RentFoxxy}" }.ConnectionString;
        OwnerTenantCs = new NpgsqlConnectionStringBuilder(OwnerCs) { Options = $"-c rdc.tenant_id={RentFoxxy}" }.ConnectionString;

        await RdcHost.MigrateAsync(new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Migrations"] = OwnerCs }).Build());

        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(w =>
        {
            w.UseEnvironment("Testing");
            // RDC_TEST_LOG=1 prints server logs (errors only) to the console when diagnosing a failing test.
            if (Environment.GetEnvironmentVariable("RDC_TEST_LOG") is "1" or "sql")
                w.ConfigureLogging(l => l.AddConsole().SetMinimumLevel(LogLevel.Error)
                    .AddFilter("Microsoft.EntityFrameworkCore.Database.Command",
                        Environment.GetEnvironmentVariable("RDC_TEST_LOG") == "sql" ? LogLevel.Information : LogLevel.Error));
            w.UseSetting("ConnectionStrings:App", AppCs);
            w.UseSetting("Auth:Authority", "");
            w.UseSetting("Auth:Issuer", Issuer);
            w.UseSetting("Auth:Audience", "rdc-api");
            w.UseSetting("Audit:DigestEnabled", "false");
            w.UseSetting("OpenApi:Expose", "true");
            // Tests drive many writes per second; RateLimitTests runs its own host with low limits.
            foreach (var k in new[] { "TenantWritesPerMinute", "TenantCommandRequestsPerMinute", "DeviceRequestsPerMinute", "PublicRequestsPerMinute" })
                w.UseSetting($"RateLimits:{k}", "1000000");
            w.UseSetting("Kms:Dev:KeyPath", Path.Combine(Path.GetTempPath(), $"rdc-test-kms-{Guid.NewGuid()}.json"));
            w.UseSetting("DeviceCa:CertificatePath", Path.Combine(Path.GetTempPath(), $"rdc-test-ca-{Guid.NewGuid()}.pem"));
            w.UseSetting("DeviceCa:RootCertificatePath", Path.Combine(Path.GetTempPath(), $"rdc-test-root-{Guid.NewGuid()}.pem"));
            w.UseSetting("DeviceCa:DevBootstrap", "true");
            // TestServer has no TLS, so agent tests present the client cert the way a gateway forwards it (ADR-0008).
            w.UseSetting("AgentAuth:ForwardedCertHeader", CertHeader);
            w.UseSetting("AgentAuth:GatewaySecret", GatewaySecret);
            w.UseSetting("Erp:InboundSecrets:0", ErpInboundSecret);
            w.UseSetting("Erp:OutboundSecret", ErpOutboundSecret);
            w.UseSetting("Erp:CrmBaseUrl", CrmBaseUrl);
            w.UseSetting("Wipe:AllowedSerials", "*"); // the allow-list itself is tested with its own host
            w.UseSetting("Smtp:From", "alerts@devisafe.test");
            w.UseSetting("Smtp:PickupDirectory", MailDirectory);
            w.ConfigureServices(s =>
            {
                s.AddSingleton<IObjectStore>(Store);
                s.AddHttpClient("crm").ConfigurePrimaryHttpMessageHandler(() => Crm);
                s.AddHttpClient("alerts").ConfigurePrimaryHttpMessageHandler(() => Alerts);
                s.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
                {
                    o.Authority = null;
                    o.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidIssuer = Issuer,
                        ValidAudience = "rdc-api",
                        IssuerSigningKey = SigningKey,
                        ClockSkew = TimeSpan.FromSeconds(30),
                    };
                });
            });
        });
        _ = Factory.Server; // start host (runs endpoint classification check)
    }

    public async ValueTask DisposeAsync()
    {
        await Factory.DisposeAsync();
        await _pg.DisposeAsync();
        Directory.Delete(MailDirectory, recursive: true);
    }

    public static string Token(string sub, bool mfa = true, TimeSpan? authAge = null, string? email = null)
    {
        var now = DateTimeOffset.UtcNow;
        var claims = new Dictionary<string, object>
        {
            ["sub"] = sub,
            ["auth_time"] = (now - (authAge ?? TimeSpan.Zero)).ToUnixTimeSeconds(),
            ["email"] = email ?? $"{sub}@test.local",
            ["name"] = sub,
            ["amr"] = mfa ? new[] { "pwd", "mfa" } : new[] { "pwd" },
        };
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = "rdc-api",
            Claims = claims,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime.AddSeconds(-5),
            Expires = now.UtcDateTime.AddHours(1),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.RsaSha256),
        });
    }

    public HttpClient Client(string? sub = null, bool mfa = true, TimeSpan? authAge = null, bool autoIdempotency = false)
    {
        var c = autoIdempotency ? Factory.CreateDefaultClient(new AutoIdempotencyKey()) : Factory.CreateClient();
        if (sub is not null) c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(sub, mfa, authAge));
        return c;
    }

    /// <summary>A service scope acting inside a tenant (default RentFoxxy), like a request or job would.</summary>
    public AsyncServiceScope TenantScope(Guid? tenantId = null)
    {
        var scope = Factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Set(tenantId ?? RentFoxxy);
        return scope;
    }

    /// <summary>Creates a user with the given roles directly in the DB (test setup only) and returns its id. Static-IdP users are RentFoxxy's.</summary>
    public Task<Guid> SeedUserAsync(string sub, params Role[] roles) => SeedUserInAsync(RentFoxxy, sub, roles);

    public async Task<Guid> SeedUserInAsync(Guid tenantId, string sub, params Role[] roles)
    {
        await using var scope = TenantScope(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<RdcDbContext>();
        var user = new User { IdpSubject = sub, Email = $"{sub}@test.local", DisplayName = sub };
        db.Set<User>().Add(user);
        foreach (var r in roles)
            db.Set<RoleAssignment>().Add(new RoleAssignment { UserId = user.Id, Role = r, GrantedBy = Guid.Empty, Reason = "integration test seed" });
        await db.SaveChangesAsync();
        return user.Id;
    }

    /// <summary>
    /// A built-in-account client inside any tenant: seeds the user and roles there and signs a real token with the KMS key (the "tid"
    /// claim is what makes the tenant). Platform roles only take effect in the platform tenant.
    /// </summary>
    public async Task<(HttpClient Client, Guid UserId)> BuiltInClientAsync(Guid tenantId, params Role[] roles)
    {
        var id = Guid.CreateVersion7();
        await using (var scope = TenantScope(tenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<RdcDbContext>();
            db.Set<User>().Add(new User { Id = id, IdpSubject = $"local:{id}", Email = $"{id:N}@tenant.test", DisplayName = $"user {id:N}"[..13] });
            foreach (var r in roles)
                db.Set<RoleAssignment>().Add(new RoleAssignment { UserId = id, Role = r, GrantedBy = Guid.Empty, Reason = "integration test seed" });
            await db.SaveChangesAsync();
        }
        var (token, _) = await Factory.Services.GetRequiredService<BuiltInTokens>().MintAsync(tenantId, id, $"{id:N}@tenant.test", "test user");
        var c = Factory.CreateDefaultClient(new AutoIdempotencyKey());
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (c, id);
    }

    /// <summary>Creates a vendor tenant through the operator API (keys and CA included) and returns its id.</summary>
    public async Task<Guid> CreateTenantAsync(string? slug = null, string plan = "recover")
    {
        var (op, _) = await BuiltInClientAsync(TenantContext.PlatformTenantId, Role.PlatformOwner);
        var res = await op.PostAsJsonAsync("/v1/platform/tenants", new CreateTenantRequest(slug ?? "t-" + Guid.NewGuid().ToString("N")[..10],
            "Vendor Pvt Ltd", "Vendor", null, null, plan, 500, "support@vendor.test", "integration test onboarding"),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower });
        var body = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"tenant create: {(int)res.StatusCode} {body}");
        return System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("id").GetGuid();
    }

    /// <summary>An HTTP client that authenticates as a device with the given client certificate.</summary>
    public HttpClient AgentClient(System.Security.Cryptography.X509Certificates.X509Certificate2 cert)
    {
        var c = Factory.CreateClient();
        c.DefaultRequestHeaders.Add(CertHeader, Convert.ToBase64String(cert.RawData));
        c.DefaultRequestHeaders.Add("X-Rdc-Gateway-Secret", GatewaySecret);
        return c;
    }

    public static string NewSub() => "u-" + Guid.NewGuid().ToString("N")[..12];
}

/// <summary>Adds a fresh Idempotency-Key to every write, like the admin UI does.</summary>
public sealed class AutoIdempotencyKey : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get && !request.Headers.Contains("Idempotency-Key"))
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return base.SendAsync(request, cancellationToken);
    }
}

public sealed class InMemoryObjectStore : IObjectStore
{
    public System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> Objects { get; } = new();

    public Task PutAsync(string key, byte[] content, string contentType, CancellationToken ct = default)
    {
        // WORM semantics: an object can be written once.
        if (!Objects.TryAdd(key, content)) throw new InvalidOperationException($"object {key} already exists (immutable)");
        return Task.CompletedTask;
    }

    public Task<byte[]> GetAsync(string key, CancellationToken ct = default) => Task.FromResult(Objects[key]);
}

public sealed class StubAlerts : HttpMessageHandler
{
    public System.Collections.Concurrent.ConcurrentQueue<(HttpRequestMessage Request, byte[] Body)> Received { get; } = new();
    public System.Net.HttpStatusCode Status { get; set; } = System.Net.HttpStatusCode.OK;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Received.Enqueue((request, await request.Content!.ReadAsByteArrayAsync(ct)));
        return new HttpResponseMessage(Status);
    }
}

/// <summary>Records requests to the CRM and answers them: 200 for events, the configured items for reconciliation.</summary>
public sealed class StubCrm : HttpMessageHandler
{
    public System.Collections.Concurrent.ConcurrentQueue<(HttpRequestMessage Request, byte[] Body)> Received { get; } = new();
    public System.Net.HttpStatusCode EventStatus { get; set; } = System.Net.HttpStatusCode.OK;
    public System.Text.Json.Nodes.JsonArray ReconcileItems { get; set; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
        Received.Enqueue((request, body));
        if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/reconcile/assets", StringComparison.Ordinal))
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(new System.Text.Json.Nodes.JsonObject { ["items"] = ReconcileItems.DeepClone(), ["next_cursor"] = null }.ToJsonString(),
                    System.Text.Encoding.UTF8, "application/json"),
            };
        return new HttpResponseMessage(EventStatus);
    }
}
