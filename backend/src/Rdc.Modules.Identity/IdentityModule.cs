using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Modules.Identity;

public sealed class BootstrapAdmin
{
    public string Subject { get; set; } = "";
    public string Email { get; set; } = "";
    public string DisplayName { get; set; } = "";
}

public sealed class IdentityModule : IModule
{
    public string Name => "Identity";

    public void Register(IServiceCollection services, IConfiguration config)
    {
        services.AddScoped<IdentityService>();
        BuiltInRegistration.Register(services, config);
        // Pre-M1 name kept for config compatibility: these subjects become Tenant Admins of the static IdP's tenant (Auth:TenantId).
        services.Configure<List<BootstrapAdmin>>(config.GetSection("Identity:BootstrapPlatformAdmins"));
        services.AddHostedService<BootstrapPlatformAdmins>();
        services.Configure<BreakGlassAccounts>(o => o.Accounts = config.GetSection("Identity:BreakGlassAccounts").Get<List<BootstrapAdmin>>() ?? []);
        services.AddHostedService<SeedBreakGlassAccounts>();
    }

    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/v1/me", Me).Produces<MeDto>().RequirePermission(Permission.SelfRead).WithTags("Identity");

        var users = app.MapGroup("/v1/users").WithTags("Identity");
        users.MapGet("", ListUsers).Produces<Page<UserDto>>().RequirePermission(Permission.UsersRead);
        users.MapPost("/{id:guid}/role-assignments", Grant).Produces<RoleAssignmentDto>(201).ProducesProblem(400).ProducesProblem(403).ProducesProblem(409).RequirePermission(Permission.RolesManage).RequireStepUp();

        users.MapPost("/{id:guid}/status", SetStatus).Produces<UserDto>().ProducesProblem(403).ProducesProblem(409)
            .RequirePermission(Permission.RolesManage).RequireStepUp().WithSummary("Enable or disable a user (not yourself; not break-glass accounts).");
        BreakGlassEndpoints.Map(app);
        BuiltInEndpoints.Map(app);
        SupportGrantEndpoints.Map(app);
        app.MapPost("/v1/platform/tenants/{id:guid}/owner-invitations", InviteOwner).Produces<CreatedUserDto>(201).ProducesProblem(400).ProducesProblem(404)
            .ProducesProblem(409).RequirePermission(Permission.PlatformTenantsManage).RequireStepUp().WithTags("Platform")
            .WithSummary("Invites the first Tenant Owner of a tenant (built-in account). The setup token is shown once.");

        app.MapPost("/v1/role-assignments/{id:guid}/revoke", Revoke).Produces<RoleAssignmentDto>().ProducesProblem(404).ProducesProblem(409)
            .RequirePermission(Permission.RolesManage).RequireStepUp().WithTags("Identity");
    }

    private static async Task<IResult> Me(HttpContext http, RdcDbContext db, ActorContext actor, TenantContext tenant, ITenants tenants, TimeProvider clock,
        CancellationToken ct)
    {
        // Under a support grant the user row lives in the platform tenant, outside this scope: name them from the token.
        var u = await db.Set<User>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == actor.UserId, ct);
        var email = u?.Email ?? http.User.FindFirst("email")?.Value ?? "";
        var name = u?.DisplayName ?? http.User.FindFirst("name")?.Value ?? email;
        var perms = actor.Roles.SelectMany(Rbac.PermissionsOf).Distinct().Select(p => Snake.ToSnake(p.ToString())).Order().ToList();
        var t = (await tenants.GetAsync(tenant.Required, ct))!;
        return TypedResults.Ok(new MeDto(actor.UserId!.Value, email, name, actor.Roles, perms, clock.GetUtcNow(),
            new MeTenantDto(t.Id, t.Slug, t.DisplayName, t.Plan, t.Status, t.IsPlatform, t.CustomerType), actor.SupportGrantId));
    }

    private static async Task<IResult> InviteOwner(Guid id, InviteOwnerRequest req, ITenants tenants, IServiceScopeFactory scopes, ActorContext actor,
        TimeProvider clock, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Email) || !req.Email.Contains('@')) return Problems.Of(400, "invalid_email");
        if (string.IsNullOrWhiteSpace(req.DisplayName)) return Problems.Of(400, "invalid_name");
        if (string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Trim().Length < 10) return Problems.Of(400, "reason_required");
        var t = await tenants.GetAsync(id, ct);
        if (t is null) return Problems.Of(404, "tenant_not_found");
        IResult result = Problems.Of(409, "email_in_use");
        await TenantScopes.InTenantAsync(scopes, id, async (sp, c) =>
        {
            var db = sp.GetRequiredService<RdcDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync(c);
            if (await BuiltInEndpoints.InviteAsync(db, id, req.Email, req.DisplayName, clock, c) is not { } created) return;
            var role = t.IsPlatform ? Role.PlatformOwner : Role.TenantOwner;
            db.Set<RoleAssignment>().Add(new RoleAssignment { UserId = created.User.Id, Role = role, GrantedBy = actor.UserId!.Value, Reason = req.Reason.Trim() });
            await db.SaveChangesAsync(c);
            await sp.GetRequiredService<IAuditLog>().AppendAsync(new AuditEntry("user.owner_invited_by_operator", "user", created.User.Id.ToString(),
                After: new JsonObject { ["email"] = created.User.Email, ["role"] = Snake.ToSnake(role.ToString()) }, Reason: req.Reason.Trim()), c);
            await tx.CommitAsync(c);
            result = TypedResults.Created($"/v1/users/{created.User.Id}", new CreatedUserDto(created.User.Id, created.User.Email, created.User.DisplayName,
                created.SetupToken, clock.GetUtcNow().AddHours(72)));
        }, ct, actor);
        return result;
    }

    private static async Task<IResult> ListUsers(RdcDbContext db, CancellationToken ct, Guid? cursor = null, int limit = 50)
    {
        if (limit is < 1 or > 200) return Problems.Of(400, "invalid_limit", "limit must be 1..200");
        var q = db.Set<User>().AsNoTracking();
        if (cursor is not null) q = q.Where(u => u.Id > cursor);
        var page = await q.OrderBy(u => u.Id).Take(limit + 1).ToListAsync(ct);
        var ids = page.Select(u => u.Id).ToList();
        var grants = await db.Set<RoleAssignment>().AsNoTracking().Where(r => ids.Contains(r.UserId)).ToListAsync(ct);
        var items = page.Take(limit).Select(u => new UserDto(u.Id, u.Email, u.DisplayName, Snake.ToSnake(u.Status.ToString()),
            u.IsBreakGlass, u.LastAuthAt,
            grants.Where(g => g.UserId == u.Id).Select(g => new RoleAssignmentDto(g.Id, g.Role, g.GrantedBy, g.GrantedAt, g.ExpiresAt, g.RevokedAt)).ToList())).ToList();
        return TypedResults.Ok(new Page<UserDto>(items, page.Count > limit ? items[^1].Id.ToString() : null));
    }

    private static async Task<IResult> Grant(Guid id, GrantRoleRequest req, RdcDbContext db, IAuditLog audit, ActorContext actor, TenantContext tenant,
        ITenants tenants, TimeProvider clock, CancellationToken ct)
    {
        var platform = (await tenants.GetAsync(tenant.Required, ct))!.IsPlatform;
        if (!Rbac.FitsTenant(req.Role, platform))
            return Problems.Of(400, "role_not_in_tenant", platform ? "Only platform roles exist in the platform tenant." : "Platform roles cannot be granted in a vendor tenant.");
        // Only an owner may create another owner or Tenant Admin-level access to ownership.
        if (req.Role is Role.TenantOwner or Role.PlatformOwner && !actor.Roles.Contains(req.Role))
            return Problems.Of(403, "owner_only", "Only an owner can grant the owner role.");
        if (string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Trim().Length < 10)
            return Problems.Of(400, "reason_required", "A reason of at least 10 characters is required.");
        if (id == actor.UserId)
            return Problems.Of(403, "self_grant", "You cannot grant a role to yourself; ask another admin.");
        var now = clock.GetUtcNow();
        if (req.ExpiresAt is { } exp && exp <= now)
            return Problems.Of(400, "invalid_expiry", "expires_at must be in the future.");
        if (!await db.Set<User>().AnyAsync(u => u.Id == id, ct))
            return Problems.Of(404, "user_not_found");

        if (await db.Set<User>().AnyAsync(u => u.Id == id && u.IsBreakGlass, ct))
            return Problems.Of(409, "break_glass_account", "Break-glass accounts get roles only through the two-admin activation.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var open = await db.Set<RoleAssignment>().FirstOrDefaultAsync(r => r.UserId == id && r.Role == req.Role && r.RevokedAt == null, ct);
        if (open is not null)
        {
            if (open.IsActive(now)) return Problems.Of(409, "role_already_granted");
            open.RevokedAt = open.ExpiresAt; // close the expired grant so the open-grant unique index allows a new one
            open.RevokeReason = "expired";
            await db.SaveChangesAsync(ct);
        }
        var grant = new RoleAssignment { UserId = id, Role = req.Role, GrantedBy = actor.UserId!.Value, ExpiresAt = req.ExpiresAt, Reason = req.Reason.Trim() };
        db.Set<RoleAssignment>().Add(grant);
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("role.granted", "user", id.ToString(),
            After: new JsonObject { ["assignment_id"] = grant.Id.ToString(), ["role"] = Snake.ToSnake(req.Role.ToString()), ["expires_at"] = req.ExpiresAt },
            Reason: grant.Reason), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Created($"/v1/users/{id}", new RoleAssignmentDto(grant.Id, grant.Role, grant.GrantedBy, grant.GrantedAt, grant.ExpiresAt, null));
    }

    private static async Task<IResult> SetStatus(Guid id, SetUserStatusRequest req, RdcDbContext db, IAuditLog audit, ActorContext actor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Trim().Length < 10) return Problems.Of(400, "reason_required");
        if (!Enum.TryParse<UserStatus>(Snake.ToPascal(req.Status ?? ""), out var to)) return Problems.Of(400, "invalid_status", "active | disabled");
        if (id == actor.UserId) return Problems.Of(403, "self_status");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var u = await db.Set<User>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (u is null) return Problems.Of(404, "user_not_found");
        if (u.IsBreakGlass) return Problems.Of(409, "break_glass_account", "Use the break-glass flow.");
        var before = Snake.ToSnake(u.Status.ToString());
        u.Status = to;
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("user.status_changed", "user", id.ToString(), new JsonObject { ["status"] = before },
            new JsonObject { ["status"] = Snake.ToSnake(to.ToString()) }, req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(new UserDto(u.Id, u.Email, u.DisplayName, Snake.ToSnake(u.Status.ToString()), u.IsBreakGlass, u.LastAuthAt, []));
    }

    private static async Task<IResult> Revoke(Guid id, RevokeRoleRequest req, RdcDbContext db, IAuditLog audit, ActorContext actor, TimeProvider clock, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Trim().Length < 10)
            return Problems.Of(400, "reason_required", "A reason of at least 10 characters is required.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var g = await db.Set<RoleAssignment>().FirstOrDefaultAsync(r => r.Id == id, ct);
        if (g is null) return Problems.Of(404, "role_assignment_not_found");
        if (g.RevokedAt is not null) return Problems.Of(409, "already_revoked");
        g.RevokedAt = clock.GetUtcNow();
        g.RevokedBy = actor.UserId;
        g.RevokeReason = req.Reason.Trim();
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("role.revoked", "user", g.UserId.ToString(),
            Before: new JsonObject { ["assignment_id"] = g.Id.ToString(), ["role"] = Snake.ToSnake(g.Role.ToString()) }, Reason: g.RevokeReason), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(new RoleAssignmentDto(g.Id, g.Role, g.GrantedBy, g.GrantedAt, g.ExpiresAt, g.RevokedAt));
    }
}

/// <summary>
/// First-run only: if no active Platform Admin exists, grant the configured IdP subjects. Audited as system.
/// After that, grants go through the API with a second admin.
/// </summary>
internal sealed class BootstrapPlatformAdmins(IServiceScopeFactory scopes, Microsoft.Extensions.Options.IOptions<List<BootstrapAdmin>> admins, IConfiguration config)
    : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        if (admins.Value.Count == 0) return;
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Set(config.GetValue<Guid?>("Auth:TenantId") ?? TenantContext.RentFoxxyTenantId);
        var db = scope.ServiceProvider.GetRequiredService<RdcDbContext>();
        var audit = scope.ServiceProvider.GetRequiredService<IAuditLog>();
        if (await db.Set<RoleAssignment>().AnyAsync(r => r.Role == Role.TenantAdmin && r.RevokedAt == null, ct)) return;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        foreach (var a in admins.Value.Where(a => !string.IsNullOrWhiteSpace(a.Subject)))
        {
            var user = await db.Set<User>().FirstOrDefaultAsync(u => u.IdpSubject == a.Subject, ct);
            if (user is null)
            {
                user = new User { IdpSubject = a.Subject, Email = a.Email, DisplayName = a.DisplayName };
                db.Set<User>().Add(user);
            }
            var grant = new RoleAssignment { UserId = user.Id, Role = Role.TenantAdmin, GrantedBy = Guid.Empty, Reason = "bootstrap from configuration" };
            db.Set<RoleAssignment>().Add(grant);
            await db.SaveChangesAsync(ct);
            await audit.AppendAsync(new AuditEntry("role.bootstrap_granted", "user", user.Id.ToString(),
                After: new JsonObject { ["role"] = "tenant_admin", ["subject"] = a.Subject }, Reason: grant.Reason), ct);
        }
        await tx.CommitAsync(ct);
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
