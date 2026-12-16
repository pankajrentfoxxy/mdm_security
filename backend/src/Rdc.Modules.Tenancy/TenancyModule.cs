using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Crypto;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Modules.Tenancy;

/// <summary>Tenants, per-tenant SSO issuers, and the operator (platform) endpoints. ADR-0015.</summary>
public sealed class TenancyModule : IModule
{
    public string Name => "Tenancy";

    public void Register(IServiceCollection services, IConfiguration config) => services.AddScoped<ITenants, TenantDirectory>();

    public void MapEndpoints(IEndpointRouteBuilder app) => TenancyEndpoints.Map(app);
}

internal enum TenantStatus { Active, Suspended, Exited }

internal enum KycStatus { Pending, Verified, Rejected, Suspended }

/// <summary>Platform table: one vendor organisation. Its id is a UUID so it can equal a DeviceSure Organization.id.</summary>
internal sealed class Tenant : IPlatformEntity
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Slug { get; set; }
    public required string LegalName { get; set; }
    public required string DisplayName { get; set; }
    public string? RegistrationNo { get; set; }
    public string? Gstin { get; set; }
    public KycStatus KycStatus { get; set; } = KycStatus.Pending;
    public string Plan { get; set; } = Plans.Track;
    /// <summary>ADR-0023: vendor (rents or sells devices to customers) or business (tracks its own employees' devices). Changes wording, not rules.</summary>
    public string CustomerType { get; set; } = "vendor";
    public int DeviceQuota { get; set; } = 25;
    public string FeatureFlags { get; set; } = "{}";
    public string Region { get; set; } = "in-central";
    public string Branding { get; set; } = "{}";
    public string? SupportContact { get; set; }
    /// <summary>Alert "device offline longer than N days" (prompt alert catalogue, default 3).</summary>
    public int OfflineAlertDays { get; set; } = 3;
    /// <summary>ADR-0025: precise location in Lost mode. Off until the organisation switches it on.</summary>
    public bool LocationEnabled { get; set; }
    /// <summary>ADR-0025: list of machine-wide installed software. Off until the organisation switches it on.</summary>
    public bool SoftwareInventoryEnabled { get; set; }
    public Guid? DevicesureOrgId { get; set; }
    public TenantStatus Status { get; set; } = TenantStatus.Active;
    public string? SuspendedReason { get; set; }
    public bool IsPlatform { get; set; }
    public string? DeviceCaCertificatePem { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

internal enum ProviderStatus { Active, Disabled }

/// <summary>Platform table: a tenant's own OIDC issuer (Entra ID, Google Workspace). Issuer → tenant is resolved before any tenant context exists.</summary>
internal sealed class IdentityProvider : IPlatformEntity
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OwnerTenantId { get; set; }
    public required string Issuer { get; set; }
    public required string Audience { get; set; }
    public required string DisplayName { get; set; }
    public ProviderStatus Status { get; set; } = ProviderStatus.Active;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

internal sealed class TenantConfig : IEntityTypeConfiguration<Tenant>
{
    public void Configure(EntityTypeBuilder<Tenant> b)
    {
        b.ToTable("tenants");
        b.HasIndex(x => x.Slug).IsUnique();
        b.HasIndex(x => x.DevicesureOrgId).IsUnique().HasFilter("devicesure_org_id IS NOT NULL");
        b.Property(x => x.FeatureFlags).HasColumnType("jsonb");
        b.Property(x => x.Branding).HasColumnType("jsonb");
        b.Property(x => x.Slug).HasMaxLength(40);
    }
}

internal sealed class IdentityProviderConfig : IEntityTypeConfiguration<IdentityProvider>
{
    public void Configure(EntityTypeBuilder<IdentityProvider> b)
    {
        b.ToTable("identity_providers");
        b.HasIndex(x => x.Issuer).IsUnique(); // one issuer belongs to exactly one tenant
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.OwnerTenantId);
    }
}

internal sealed class TenantDirectory(RdcDbContext db) : ITenants
{
    public async Task<TenantInfo?> GetAsync(Guid tenantId, CancellationToken ct = default) =>
        Info(await db.Set<Tenant>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == tenantId, ct));

    public async Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken ct = default) =>
        Info(await db.Set<Tenant>().AsNoTracking().FirstOrDefaultAsync(t => t.Slug == slug.Trim().ToLowerInvariant(), ct));

    public Task<TenantIssuer?> IssuerAsync(string issuer, CancellationToken ct = default) =>
        db.Set<IdentityProvider>().AsNoTracking().Where(p => p.Issuer == issuer && p.Status == ProviderStatus.Active)
            .Select(p => new TenantIssuer(p.OwnerTenantId, p.Audience)).FirstOrDefaultAsync(ct);

    public Task SetDeviceCaAsync(Guid tenantId, string certificatePem, CancellationToken ct = default) =>
        db.Set<Tenant>().Where(t => t.Id == tenantId && t.DeviceCaCertificatePem == null)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.DeviceCaCertificatePem, certificatePem), ct);

    internal static TenantInfo? Info(Tenant? t) => t is null ? null : new TenantInfo(t.Id, t.Slug, t.DisplayName, Snake.ToSnake(t.Status.ToString()),
        t.Plan, t.IsPlatform, t.DeviceQuota, t.SupportContact, t.DeviceCaCertificatePem, t.OfflineAlertDays, t.CustomerType,
        t.LocationEnabled, t.SoftwareInventoryEnabled);
}

internal static partial class TenancyEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        var p = app.MapGroup("/v1/platform").WithTags("Platform");
        p.MapGet("/tenants", List).Produces<List<TenantDto>>().RequirePermission(Permission.PlatformTenantsRead)
            .WithSummary("All tenants with active device counts (cross-tenant read through an audited platform function).");
        p.MapPost("/tenants", Create).Produces<TenantDto>(201).ProducesProblem(400).ProducesProblem(409)
            .RequirePermission(Permission.PlatformTenantsManage).RequireStepUp().WithSummary("Creates a tenant and its keys (signing, device CA, unlock root).");
        p.MapPost("/tenants/{id:guid}/suspend", (Guid id, TenantActionRequest req, IServiceScopeFactory s, RdcDbContext db, IAuditLog a, ActorContext act, IKms k, CancellationToken ct) =>
                SetStatus(id, TenantStatus.Suspended, req, s, db, a, act, ct))
            .Produces<TenantDto>().ProducesProblem(404).RequirePermission(Permission.PlatformTenantsManage).RequireStepUp()
            .WithSummary("Freezes the tenant: no command is delivered or requested and no device enrolls until reactivated. Visible in the tenant's audit.");
        p.MapPost("/tenants/{id:guid}/reactivate", (Guid id, TenantActionRequest req, IServiceScopeFactory s, RdcDbContext db, IAuditLog a, ActorContext act, CancellationToken ct) =>
                SetStatus(id, TenantStatus.Active, req, s, db, a, act, ct))
            .Produces<TenantDto>().ProducesProblem(404).RequirePermission(Permission.PlatformTenantsManage).RequireStepUp();
        p.MapGet("/serial-conflicts", SerialConflicts).Produces<List<SerialConflictDto>>().RequirePermission(Permission.PlatformTenantsRead)
            .WithSummary("BIOS serials enrolled in more than one tenant (possible resale or fraud).");

        var t = app.MapGroup("/v1/tenant").WithTags("Tenant");
        t.MapGet("", Current).Produces<TenantDto>().RequirePermission(Permission.SelfRead);
        t.MapPut("", UpdateSettings).Produces<TenantDto>().ProducesProblem(400).RequirePermission(Permission.SystemConfig).RequireStepUp();
        t.MapGet("/identity-providers", Providers).Produces<List<IdentityProviderDto>>().RequirePermission(Permission.SystemConfig);
        t.MapPost("/identity-providers", AddProvider).Produces<IdentityProviderDto>(201).ProducesProblem(400).ProducesProblem(409)
            .RequirePermission(Permission.SystemConfig).RequireStepUp().WithSummary("Adds the tenant's own OIDC issuer (single sign-on).");
        t.MapPost("/identity-providers/{id:guid}/disable", DisableProvider).Produces<IdentityProviderDto>().ProducesProblem(404)
            .RequirePermission(Permission.SystemConfig).RequireStepUp();
    }

    [GeneratedRegex("^[a-z][a-z0-9-]{2,39}$")]
    private static partial Regex SlugRule();

    private static TenantDto Dto(Tenant t, long? devices = null) => new(t.Id, t.Slug, t.LegalName, t.DisplayName, t.RegistrationNo, t.Gstin,
        Snake.ToSnake(t.KycStatus.ToString()), t.Plan, t.DeviceQuota, t.Region, t.SupportContact, t.DevicesureOrgId, Snake.ToSnake(t.Status.ToString()),
        t.SuspendedReason, t.IsPlatform, t.CreatedAt, devices, t.OfflineAlertDays, t.CustomerType, t.LocationEnabled, t.SoftwareInventoryEnabled);

    private static bool BadReason(string? r) => string.IsNullOrWhiteSpace(r) || r.Trim().Length < 10;

    private sealed record DeviceCount(Guid TenantId, long Devices);

    private static async Task<IResult> List(RdcDbContext db, IAuditLog audit, CancellationToken ct)
    {
        var tenants = await db.Set<Tenant>().AsNoTracking().OrderBy(t => t.CreatedAt).ToListAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // SECURITY DEFINER function owned by a BYPASSRLS role: the only cross-tenant read path, and every call is audited.
        var counts = await db.Database.SqlQuery<DeviceCount>($"SELECT tenant_id, devices FROM rdc_platform_device_counts()").ToListAsync(ct);
        await audit.AppendAsync(new AuditEntry("platform.tenant_counts_viewed", "platform", null), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(tenants.Select(t => Dto(t, counts.FirstOrDefault(c => c.TenantId == t.Id)?.Devices ?? 0)).ToList());
    }

    private static async Task<IResult> Create(CreateTenantRequest req, RdcDbContext db, IKms kms, IAuditLog audit, ActorContext actor,
        IServiceScopeFactory scopes, CancellationToken ct)
    {
        var slug = (req.Slug ?? "").Trim().ToLowerInvariant();
        if (!SlugRule().IsMatch(slug)) return Problems.Of(400, "invalid_slug", "3–40 characters: lower-case letters, digits and '-', starting with a letter.");
        if (string.IsNullOrWhiteSpace(req.LegalName) || string.IsNullOrWhiteSpace(req.DisplayName)) return Problems.Of(400, "invalid_name");
        if (!Plans.IsValid(req.Plan ?? "")) return Problems.Of(400, "invalid_plan", "track | protect | recover");
        if (req.DeviceQuota is < 1 or > 1_000_000) return Problems.Of(400, "invalid_quota");
        var customerType = req.CustomerType ?? "vendor";
        if (customerType is not ("vendor" or "business")) return Problems.Of(400, "invalid_customer_type", "vendor | business");
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        if (await db.Set<Tenant>().AnyAsync(t => t.Slug == slug, ct)) return Problems.Of(409, "slug_taken");

        var t = new Tenant
        {
            Slug = slug, LegalName = req.LegalName.Trim(), DisplayName = req.DisplayName.Trim(), RegistrationNo = req.RegistrationNo?.Trim(),
            Gstin = req.Gstin?.Trim().ToUpperInvariant(), Plan = req.Plan!, DeviceQuota = req.DeviceQuota, SupportContact = req.SupportContact?.Trim(),
            CustomerType = customerType,
        };
        await kms.EnsureTenantKeysAsync(t.Id, ct); // before the row: a tenant never exists without its keys
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            db.Set<Tenant>().Add(t);
            await db.SaveChangesAsync(ct);
            await audit.AppendAsync(new AuditEntry("platform.tenant_created", "tenant", t.Id.ToString(),
                After: new JsonObject { ["slug"] = t.Slug, ["plan"] = t.Plan, ["device_quota"] = t.DeviceQuota, ["customer_type"] = t.CustomerType }, Reason: req.Reason.Trim()), ct);
            await tx.CommitAsync(ct);
        }
        // The tenant's own chain starts with its creation (operator actions are visible to the tenant).
        await TenantScopes.InTenantAsync(scopes, t.Id, async (sp, c) =>
        {
            var tdb = sp.GetRequiredService<RdcDbContext>();
            await using var tx = await tdb.Database.BeginTransactionAsync(c);
            await sp.GetRequiredService<IAuditLog>().AppendAsync(new AuditEntry("tenant.created", "tenant", t.Id.ToString(),
                After: new JsonObject { ["plan"] = t.Plan }, Reason: req.Reason.Trim()), c);
            await tx.CommitAsync(c);
        }, ct, actor);
        return TypedResults.Created($"/v1/platform/tenants/{t.Id}", Dto(t, 0));
    }

    private static async Task<IResult> SetStatus(Guid id, TenantStatus to, TenantActionRequest req, IServiceScopeFactory scopes, RdcDbContext db,
        IAuditLog audit, ActorContext actor, CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        var t = await db.Set<Tenant>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (t is null) return Problems.Of(404, "tenant_not_found");
        if (t.IsPlatform) return Problems.Of(409, "platform_tenant");
        var before = Snake.ToSnake(t.Status.ToString());
        var action = to == TenantStatus.Suspended ? "suspended" : "reactivated";
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            t.Status = to;
            t.SuspendedReason = to == TenantStatus.Suspended ? req.Reason.Trim() : null;
            await db.SaveChangesAsync(ct);
            await audit.AppendAsync(new AuditEntry($"platform.tenant_{action}", "tenant", id.ToString(), new JsonObject { ["status"] = before },
                new JsonObject { ["status"] = Snake.ToSnake(to.ToString()) }, req.Reason.Trim()), ct);
            await tx.CommitAsync(ct);
        }
        await TenantScopes.InTenantAsync(scopes, id, async (sp, c) =>
        {
            var tdb = sp.GetRequiredService<RdcDbContext>();
            await using var tx = await tdb.Database.BeginTransactionAsync(c);
            await sp.GetRequiredService<IAuditLog>().AppendAsync(new AuditEntry($"tenant.{action}_by_operator", "tenant", id.ToString(),
                new JsonObject { ["status"] = before }, new JsonObject { ["status"] = Snake.ToSnake(to.ToString()) }, req.Reason.Trim()), c);
            await tx.CommitAsync(c);
        }, ct, actor);
        return TypedResults.Ok(Dto(t));
    }

    private sealed record SerialRow(string SerialNumber, int TenantCount, Guid[] TenantIds);

    private static async Task<IResult> SerialConflicts(RdcDbContext db, IAuditLog audit, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var rows = await db.Database.SqlQuery<SerialRow>($"SELECT serial_number, tenant_count, tenant_ids FROM rdc_platform_serial_conflicts()").ToListAsync(ct);
        await audit.AppendAsync(new AuditEntry("platform.serial_conflicts_viewed", "platform", null, After: new JsonObject { ["rows"] = rows.Count }), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(rows.Select(r => new SerialConflictDto(r.SerialNumber, r.TenantCount, r.TenantIds)).ToList());
    }

    private static async Task<IResult> Current(RdcDbContext db, TenantContext tenant, CancellationToken ct) =>
        TypedResults.Ok(Dto(await db.Set<Tenant>().AsNoTracking().FirstAsync(t => t.Id == tenant.Required, ct)));

    private static async Task<IResult> UpdateSettings(UpdateTenantSettingsRequest req, RdcDbContext db, TenantContext tenant, IAuditLog audit,
        ISoftwareInventory software, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.DisplayName) || req.DisplayName.Length > 100) return Problems.Of(400, "invalid_name");
        if (req.SupportContact is { Length: > 200 }) return Problems.Of(400, "invalid_support_contact");
        if (req.OfflineAlertDays is < 1 or > 90) return Problems.Of(400, "invalid_offline_alert_days", "offline_alert_days must be 1..90.");
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var t = await db.Set<Tenant>().FirstAsync(x => x.Id == tenant.Required, ct);
        static JsonObject Snapshot(Tenant t) => new()
        {
            ["display_name"] = t.DisplayName, ["support_contact"] = t.SupportContact, ["offline_alert_days"] = t.OfflineAlertDays,
            ["location_enabled"] = t.LocationEnabled, ["software_inventory_enabled"] = t.SoftwareInventoryEnabled,
        };
        var before = Snapshot(t);
        t.DisplayName = req.DisplayName.Trim();
        t.SupportContact = req.SupportContact?.Trim();
        t.OfflineAlertDays = req.OfflineAlertDays ?? t.OfflineAlertDays;
        t.LocationEnabled = req.LocationEnabled ?? t.LocationEnabled;
        t.SoftwareInventoryEnabled = req.SoftwareInventoryEnabled ?? t.SoftwareInventoryEnabled;
        await db.SaveChangesAsync(ct);
        if (!t.SoftwareInventoryEnabled) await software.DeleteAllAsync(ct);
        await audit.AppendAsync(new AuditEntry("tenant.settings_changed", "tenant", t.Id.ToString(), before, Snapshot(t), req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(Dto(t));
    }

    private static IdentityProviderDto Dto(IdentityProvider p) =>
        new(p.Id, p.Issuer, p.Audience, p.DisplayName, Snake.ToSnake(p.Status.ToString()), p.CreatedAt);

    private static async Task<IResult> Providers(RdcDbContext db, TenantContext tenant, CancellationToken ct) =>
        TypedResults.Ok((await db.Set<IdentityProvider>().AsNoTracking().Where(p => p.OwnerTenantId == tenant.Required)
            .OrderBy(p => p.CreatedAt).ToListAsync(ct)).Select(Dto).ToList());

    private static async Task<IResult> AddProvider(CreateIdentityProviderRequest req, RdcDbContext db, TenantContext tenant, IAuditLog audit, CancellationToken ct)
    {
        if (!Uri.TryCreate(req.Issuer, UriKind.Absolute, out var iss) || iss.Scheme != Uri.UriSchemeHttps)
            return Problems.Of(400, "invalid_issuer", "The issuer must be an https URL.");
        if (string.IsNullOrWhiteSpace(req.Audience) || string.IsNullOrWhiteSpace(req.DisplayName)) return Problems.Of(400, "invalid_provider");
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        var issuer = req.Issuer.Trim();
        if (await db.Set<IdentityProvider>().AnyAsync(p => p.Issuer == issuer, ct))
            return Problems.Of(409, "issuer_in_use", "This issuer is already linked to a tenant.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var p = new IdentityProvider { OwnerTenantId = tenant.Required, Issuer = issuer, Audience = req.Audience.Trim(), DisplayName = req.DisplayName.Trim() };
        db.Set<IdentityProvider>().Add(p);
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("tenant.identity_provider_added", "identity_provider", p.Id.ToString(),
            After: new JsonObject { ["issuer"] = p.Issuer, ["audience"] = p.Audience }, Reason: req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Created($"/v1/tenant/identity-providers/{p.Id}", Dto(p));
    }

    private static async Task<IResult> DisableProvider(Guid id, TenantActionRequest req, RdcDbContext db, TenantContext tenant, IAuditLog audit, CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var p = await db.Set<IdentityProvider>().FirstOrDefaultAsync(x => x.Id == id && x.OwnerTenantId == tenant.Required, ct);
        if (p is null) return Problems.Of(404, "identity_provider_not_found");
        p.Status = ProviderStatus.Disabled;
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("tenant.identity_provider_disabled", "identity_provider", p.Id.ToString(), Reason: req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(Dto(p));
    }
}
