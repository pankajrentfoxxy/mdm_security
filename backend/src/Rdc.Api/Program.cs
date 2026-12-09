using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Rdc.Api.Auth;
using Rdc.Modules.Approvals;
using Rdc.Modules.Audit;
using Rdc.Modules.Commands;
using Rdc.Modules.Devices;
using Rdc.Modules.Enrollment;
using Rdc.Modules.Erp;
using Rdc.Modules.Identity;
using Rdc.Modules.Notices;
using Rdc.Modules.Policies;
using Rdc.Modules.Recovery;
using Rdc.Modules.Tenancy;
using Rdc.Modules.Security;
using Rdc.Modules.Telemetry;
using Rdc.Platform;
using Rdc.Platform.Crypto;
using Rdc.Platform.Db;
using Rdc.Platform.Messaging;
using Rdc.Platform.Http;
using Rdc.Platform.Security;
using Rdc.Platform.Storage;

var builder = WebApplication.CreateBuilder(args);
if (args.Contains("--migrate"))
{
    // --migrate [--dry-run]: one transaction, row-count report, commits only if counts match (ADR-0015).
    await RdcHost.MigrateAsync(builder.Configuration, args.Contains("--dry-run"), Console.Out);
    return;
}

RdcHost.ConfigureServices(builder);
var app = builder.Build();
if (args.Contains("--create-owner"))
{
    // --create-owner <tenant-slug> <email> <display name>: first owner of a tenant (Platform Owner in "platform"). Prints the setup token once.
    var i = Array.IndexOf(args, "--create-owner");
    if (args.Length < i + 4) throw new ArgumentException("usage: --create-owner <tenant-slug> <email> <display name>");
    var token = await IdentityCli.CreateOwnerAsync(app.Services, args[i + 1], args[i + 2], args[i + 3]);
    Console.WriteLine($"Setup token (valid 72 h, shown once): {token}");
    Console.WriteLine("Open <admin-ui>/setup?token=<token> to choose a password and add the authenticator app.");
    return;
}
if (args.Contains("--verify-audit"))
{
    // --verify-audit: recompute every tenant's audit hash chain (backup/restore drill). Exit 1 on any broken chain.
    Environment.ExitCode = await Rdc.Modules.Audit.AuditCli.VerifyAllAsync(app.Services, Console.Out) ? 0 : 1;
    return;
}
RdcHost.ConfigurePipeline(app);
await app.RunAsync();

public static class RdcHost
{
    public static readonly IModule[] Modules =
    [
        new IdentityModule(), new AuditModule(), new DevicesModule(), new EnrollmentModule(), new TelemetryModule(),
        new PoliciesModule(), new CommandsModule(), new ApprovalsModule(), new NoticesModule(), new ErpModule(),
        new SecurityModule(), new RecoveryModule(), new TenancyModule(),
    ];

    public static readonly ModelCatalog Catalog = new(Modules.Select(m => m.GetType().Assembly).ToList());

    public static void ConfigureDb(DbContextOptionsBuilder o, string connectionString) =>
        o.UseNpgsql(connectionString, n => n.MigrationsAssembly(typeof(RdcHost).Assembly.GetName().Name))
         .UseSnakeCaseNamingConvention();

    public static void ConfigureServices(WebApplicationBuilder builder)
    {
        var s = builder.Services;
        var config = builder.Configuration;

        s.AddSingleton(TimeProvider.System);
        s.AddSingleton(Catalog);
        s.AddScoped<ActorContext>();
        s.AddScoped<TenantContext>();
        s.AddScoped<TenantConnectionInterceptor>();
        s.AddScoped<DeviceContext>();
        s.AddRdcMessaging();
        s.Configure<AgentAuthOptions>(config.GetSection("AgentAuth"));
        // Agent client certs are validated by AgentAuthMiddleware against the RDC device CA + enrollment table, not the OS store.
        builder.WebHost.ConfigureKestrel(k => k.ConfigureHttpsDefaults(h => h.AllowAnyClientCertificate()));
        s.AddDbContext<RdcDbContext>((sp, o) =>
        {
            ConfigureDb(o, config.GetConnectionString("App") ?? throw new InvalidOperationException("ConnectionStrings:App is required"));
            o.AddInterceptors(sp.GetRequiredService<TenantConnectionInterceptor>()); // RLS setting per scope (ADR-0015)
        });

        // KMS (D5): only the dev stub exists in Phase 0; it refuses to run in Production.
        var kmsProvider = config["Kms:Provider"] ?? "dev";
        if (kmsProvider != "dev") throw new InvalidOperationException($"KMS provider '{kmsProvider}' is not implemented yet.");
        if (builder.Environment.IsProduction()) throw new InvalidOperationException("The dev KMS stub must never run in Production.");
        s.Configure<DevKmsOptions>(config.GetSection("Kms:Dev"));
        s.AddSingleton<IKms, DevKms>();

        s.Configure<S3StoreOptions>(config.GetSection("ObjectStore"));
        s.AddSingleton<IObjectStore, S3ObjectStore>();

        var auth = config.GetSection("Auth").Get<AdminAuthOptions>() ?? new AdminAuthOptions();
        s.Configure<AdminAuthOptions>(config.GetSection("Auth"));
        s.Configure<Rdc.Api.Auth.RateLimitOptions>(config.GetSection("RateLimits"));
        TokenSchemes.Add(s, auth, config);
        s.AddAuthorization();

        s.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
            o.SerializerOptions.NumberHandling = JsonNumberHandling.Strict; // numbers are numbers (also keeps OpenAPI types exact)
            o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower));
        });
        s.AddProblemDetails(o => o.CustomizeProblemDetails = c =>
        {
            c.ProblemDetails.Extensions["correlation_id"] = c.HttpContext.RequestServices.GetRequiredService<ActorContext>().CorrelationId;
            c.ProblemDetails.Extensions.TryAdd("code", c.ProblemDetails.Status >= 500 ? "internal_error" : "error");
        });
        s.AddOpenApi(o => o.AddDocumentTransformer((doc, _, _) =>
        {
            doc.Info.Title = "Devisafe Everywhere API";
            doc.Info.Description = "Admin endpoints: OIDC bearer + MFA + RDC role. Agent endpoints: device mTLS. Errors: RFC 9457 with a stable `code`.";
            doc.Servers?.Clear();
            return Task.CompletedTask;
        }));

        s.AddOpenTelemetry()
            .WithTracing(t => t.AddAspNetCoreInstrumentation().AddOtlpExporter())
            .WithMetrics(m => m.AddAspNetCoreInstrumentation().AddOtlpExporter());

        foreach (var m in Modules) m.Register(s, config);
    }

    public static void ConfigurePipeline(WebApplication app)
    {
        app.UseExceptionHandler();
        // Behind a reverse proxy (staging, production): take the client IP from X-Forwarded-For, but only when the hop is in a
        // configured proxy network, and never on the agent port, where devices connect directly. Off unless configured.
        var proxies = app.Configuration.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>();
        if (proxies is { Length: > 0 })
        {
            var fo = new Microsoft.AspNetCore.Builder.ForwardedHeadersOptions
            {
                ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto,
                ForwardLimit = 2,
            };
            fo.KnownIPNetworks.Clear();
            fo.KnownProxies.Clear();
            foreach (var n in proxies) fo.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(n));
            var agentPort = app.Configuration.GetValue<int?>("AgentAuth:AgentPort");
            app.UseWhen(ctx => ctx.Connection.LocalPort != agentPort, b => b.UseForwardedHeaders(fo));
        }
        app.UseMiddleware<CorrelationMiddleware>();
        app.UseRouting();
        app.UseMiddleware<AgentAuthMiddleware>();
        app.UseAuthentication();
        app.UseMiddleware<AdminAuthorizationMiddleware>();
        app.UseMiddleware<Rdc.Api.Auth.RateLimitMiddleware>();
        app.UseMiddleware<IdempotencyMiddleware>();

        app.MapGet("/healthz", () => TypedResults.Ok(new { status = "ok" })).PublicEndpoint().ExcludeFromDescription();
        app.MapGet("/readyz", async (RdcDbContext db, CancellationToken ct) =>
                await db.Database.CanConnectAsync(ct) ? Results.Ok(new { status = "ready" }) : Results.StatusCode(503))
            .PublicEndpoint().ExcludeFromDescription();
        if (app.Configuration.GetValue("OpenApi:Expose", app.Environment.IsDevelopment()))
            app.MapOpenApi("/openapi/{documentName}.yaml").PublicEndpoint();

        foreach (var m in Modules) m.MapEndpoints(app);
        AssertEveryEndpointClassified(app);
    }

    /// <summary>Fail closed: an endpoint without an access class would be reachable without RDC authorisation.</summary>
    public static void AssertEveryEndpointClassified(IEndpointRouteBuilder app)
    {
        var unclassified = app.DataSources.SelectMany(d => d.Endpoints)
            .Where(e => e.Metadata.GetMetadata<RequirePermissionMetadata>() is null
                        && e.Metadata.GetMetadata<AgentEndpointMetadata>() is null
                        && e.Metadata.GetMetadata<ErpEndpointMetadata>() is null
                        && e.Metadata.GetMetadata<PublicEndpointMetadata>() is null)
            .Select(e => e.DisplayName).ToList();
        if (unclassified.Count > 0)
            throw new InvalidOperationException("Endpoints without an access class: " + string.Join(", ", unclassified));
    }

    /// <summary>Runs migrations with the schema-owner role (ConnectionStrings:Migrations), never the app role.</summary>
    public static Task<IReadOnlyList<Rdc.Api.Migrations.TableCount>> MigrateAsync(IConfiguration config, bool dryRun = false, TextWriter? output = null) =>
        Rdc.Api.Migrations.MigrationRunner.RunAsync(
            config.GetConnectionString("Migrations") ?? throw new InvalidOperationException("ConnectionStrings:Migrations is required"),
            Catalog, dryRun, output ?? TextWriter.Null);
}

/// <summary>Used by `dotnet ef migrations add`.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<RdcDbContext>
{
    public RdcDbContext CreateDbContext(string[] args)
    {
        var o = new DbContextOptionsBuilder<RdcDbContext>();
        RdcHost.ConfigureDb(o, "Host=localhost;Database=rdc_design");
        return new RdcDbContext(o.Options, RdcHost.Catalog);
    }
}
