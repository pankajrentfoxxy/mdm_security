using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Modules.Identity;

internal enum ActivationStatus { Pending, Active, Ended, Rejected }

/// <summary>
/// Break-glass (docs/runbooks/break-glass.md): sealed accounts are disabled until one Platform Admin requests and a
/// second, different Platform Admin approves. Activation grants the requested roles for 4 hours, raises a critical
/// security event for Security Approvers, and every action under the account is flagged in audit (break_glass = true).
/// </summary>
internal sealed class BreakGlassActivation
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid UserId { get; set; }
    public List<Role> Roles { get; set; } = [];
    public ActivationStatus Status { get; set; } = ActivationStatus.Pending;
    public required string Reason { get; set; }
    public Guid RequestedBy { get; set; }
    public DateTimeOffset RequestedAt { get; set; }
    public Guid? ApprovedBy { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public Guid? EndedBy { get; set; }

    public bool IsLive(DateTimeOffset now) => Status == ActivationStatus.Active && ExpiresAt > now;
}

internal sealed class BreakGlassActivationConfig : IEntityTypeConfiguration<BreakGlassActivation>
{
    public void Configure(EntityTypeBuilder<BreakGlassActivation> b)
    {
        b.ToTable("break_glass_activations", t => t.HasCheckConstraint("ck_break_glass_two_admins", "approved_by IS NULL OR approved_by <> requested_by"));
        b.Property(x => x.Roles).HasConversion(
            v => string.Join(',', v.Select(r => Snake.ToSnake(r.ToString()))),
            v => v.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(r => Enum.Parse<Role>(Snake.ToPascal(r))).ToList(),
            new Microsoft.EntityFrameworkCore.ChangeTracking.ValueComparer<List<Role>>((a, c) => a!.SequenceEqual(c!), v => v.Count, v => v.ToList()));
        b.HasIndex(x => x.UserId).IsUnique().HasFilter("status IN ('pending', 'active')");
    }
}

/// <summary>Seeds the sealed accounts named in Identity:BreakGlassAccounts as disabled break-glass users. It never enables them.</summary>
internal sealed class SeedBreakGlassAccounts(IServiceScopeFactory scopes, IOptions<BreakGlassAccounts> accounts, Microsoft.Extensions.Configuration.IConfiguration config)
    : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        if (accounts.Value.Accounts.Count == 0) return;
        await using var scope = scopes.CreateAsyncScope();
        // Configured accounts belong to the static IdP's tenant. Other tenants' break-glass accounts are per tenant (same flow, same table).
        scope.ServiceProvider.GetRequiredService<TenantContext>().Set(
            Microsoft.Extensions.Configuration.ConfigurationBinder.GetValue<Guid?>(config, "Auth:TenantId") ?? TenantContext.RentFoxxyTenantId);
        var db = scope.ServiceProvider.GetRequiredService<RdcDbContext>();
        var audit = scope.ServiceProvider.GetRequiredService<IAuditLog>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        foreach (var a in accounts.Value.Accounts.Where(a => !string.IsNullOrWhiteSpace(a.Subject)))
        {
            var u = await db.Set<User>().FirstOrDefaultAsync(x => x.IdpSubject == a.Subject, ct);
            if (u is { IsBreakGlass: true }) continue;
            if (u is null)
            {
                u = new User { IdpSubject = a.Subject, Email = a.Email, DisplayName = a.DisplayName };
                db.Set<User>().Add(u);
            }
            u.IsBreakGlass = true;
            u.Status = UserStatus.Disabled;
            await db.SaveChangesAsync(ct);
            await audit.AppendAsync(new AuditEntry("break_glass.account_sealed", "user", u.Id.ToString(),
                After: new JsonObject { ["subject"] = a.Subject }, Reason: "configured break-glass account"), ct);
        }
        await tx.CommitAsync(ct);
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}

public sealed class BreakGlassAccounts
{
    public List<BootstrapAdmin> Accounts { get; set; } = [];
}

internal static class BreakGlassEndpoints
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(4);

    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/v1/break-glass").WithTags("Identity");
        g.MapGet("", List).Produces<IReadOnlyList<BreakGlassActivationDto>>().RequirePermission(Permission.UsersRead);
        g.MapPost("/{userId:guid}/requests", Request).Produces<BreakGlassActivationDto>(201).ProducesProblem(403).ProducesProblem(409)
            .RequirePermission(Permission.RolesManage).RequireStepUp()
            .WithSummary("First Platform Admin: ask to enable a sealed account with the listed roles.");
        g.MapPost("/requests/{id:guid}/approve", Approve).Produces<BreakGlassActivationDto>().ProducesProblem(403).ProducesProblem(409)
            .RequirePermission(Permission.RolesManage).RequireStepUp()
            .WithSummary("Second, different Platform Admin: enable for 4 hours. Alerts Security Approvers.");
        g.MapPost("/requests/{id:guid}/end", End).Produces<BreakGlassActivationDto>().ProducesProblem(409)
            .RequirePermission(Permission.RolesManage).RequireStepUp().WithSummary("Reject a pending request or end an active one early.");
    }

    private static async Task<BreakGlassActivationDto> ToDto(RdcDbContext db, BreakGlassActivation a, TimeProvider clock, CancellationToken ct)
    {
        var subject = await db.Set<User>().Where(u => u.Id == a.UserId).Select(u => u.IdpSubject).FirstAsync(ct);
        var status = a.Status == ActivationStatus.Active && !a.IsLive(clock.GetUtcNow()) ? "expired" : Snake.ToSnake(a.Status.ToString());
        return new(a.Id, a.UserId, subject, a.Roles, status, a.Reason, a.RequestedBy, a.RequestedAt, a.ApprovedBy, a.ApprovedAt, a.ExpiresAt, a.EndedAt);
    }

    private static bool BadReason(string? r) => string.IsNullOrWhiteSpace(r) || r.Trim().Length < 10;

    private static async Task<IResult> List(RdcDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var rows = await db.Set<BreakGlassActivation>().AsNoTracking().OrderByDescending(a => a.RequestedAt).Take(100).ToListAsync(ct);
        var list = new List<BreakGlassActivationDto>();
        foreach (var a in rows) list.Add(await ToDto(db, a, clock, ct));
        return TypedResults.Ok(list);
    }

    private static async Task<IResult> Request(Guid userId, BreakGlassRequest req, RdcDbContext db, IAuditLog audit, ActorContext actor, TimeProvider clock,
        CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        if (req.Roles is not { Count: > 0 }) return Problems.Of(400, "roles_required");
        var u = await db.Set<User>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == userId, ct);
        if (u is null) return Problems.Of(404, "user_not_found");
        if (!u.IsBreakGlass) return Problems.Of(409, "not_break_glass", "Only sealed break-glass accounts use this flow.");
        if (userId == actor.UserId) return Problems.Of(403, "self_activation");
        var a = new BreakGlassActivation
        {
            UserId = userId, Roles = req.Roles.Distinct().ToList(), Reason = req.Reason.Trim(), RequestedBy = actor.UserId!.Value, RequestedAt = clock.GetUtcNow(),
        };
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.Set<BreakGlassActivation>().AnyAsync(x => x.UserId == userId && (x.Status == ActivationStatus.Pending || x.Status == ActivationStatus.Active)
                && (x.Status == ActivationStatus.Pending || x.ExpiresAt > a.RequestedAt), ct))
            return Problems.Of(409, "activation_exists");
        // An expired activation is closed so the one-open-per-account index allows the new request.
        await db.Set<BreakGlassActivation>().Where(x => x.UserId == userId && x.Status == ActivationStatus.Active)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, ActivationStatus.Ended).SetProperty(x => x.EndedAt, x => x.ExpiresAt), ct);
        db.Set<BreakGlassActivation>().Add(a);
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("break_glass.requested", "user", userId.ToString(), After: new JsonObject
        {
            ["activation_id"] = a.Id.ToString(), ["roles"] = new JsonArray(a.Roles.Select(r => (JsonNode)Snake.ToSnake(r.ToString())).ToArray()),
        }, Reason: a.Reason), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Created($"/v1/break-glass", await ToDto(db, a, clock, ct));
    }

    private static async Task<IResult> Approve(Guid id, BreakGlassDecisionRequest req, RdcDbContext db, IAuditLog audit, ISecurityEvents security,
        ActorContext actor, TimeProvider clock, CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var a = await db.Set<BreakGlassActivation>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (a is null) return Problems.Of(404, "activation_not_found");
        if (a.Status != ActivationStatus.Pending) return Problems.Of(409, "not_pending");
        if (a.RequestedBy == actor.UserId) return Problems.Of(403, "same_admin", "A second, different Platform Admin must approve.");
        if (a.UserId == actor.UserId) return Problems.Of(403, "self_activation");
        var now = clock.GetUtcNow();
        a.Status = ActivationStatus.Active;
        a.ApprovedBy = actor.UserId;
        a.ApprovedAt = now;
        a.ExpiresAt = now + Lifetime;
        var u = await db.Set<User>().FirstAsync(x => x.Id == a.UserId, ct);
        u.Status = UserStatus.Active;
        foreach (var r in a.Roles)
        {
            await db.Set<RoleAssignment>().Where(x => x.UserId == u.Id && x.Role == r && x.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now).SetProperty(x => x.RevokeReason, "superseded by break-glass activation"), ct);
            db.Set<RoleAssignment>().Add(new RoleAssignment
            {
                UserId = u.Id, Role = r, GrantedBy = actor.UserId!.Value, GrantedAt = now, ExpiresAt = a.ExpiresAt, Reason = $"break-glass activation {a.Id}",
            });
        }
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("break_glass.enabled", "user", u.Id.ToString(), After: new JsonObject
        {
            ["activation_id"] = a.Id.ToString(), ["requested_by"] = a.RequestedBy.ToString(), ["expires_at"] = a.ExpiresAt,
        }, Reason: req.Reason.Trim()), ct);
        // Alerts every Security Approver: a critical, open security event on their queue.
        await security.RaiseAsync("break_glass_enabled", "critical", null, new JsonObject
        {
            ["user_id"] = u.Id.ToString(), ["subject"] = u.IdpSubject, ["requested_by"] = a.RequestedBy.ToString(), ["approved_by"] = actor.UserId.ToString(),
            ["expires_at"] = a.ExpiresAt,
        }, ct: ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(await ToDto(db, a, clock, ct));
    }

    private static async Task<IResult> End(Guid id, BreakGlassDecisionRequest req, RdcDbContext db, IAuditLog audit, ActorContext actor, TimeProvider clock,
        CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var a = await db.Set<BreakGlassActivation>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (a is null) return Problems.Of(404, "activation_not_found");
        if (a.Status is not (ActivationStatus.Pending or ActivationStatus.Active)) return Problems.Of(409, "not_open");
        var now = clock.GetUtcNow();
        a.Status = a.Status == ActivationStatus.Pending ? ActivationStatus.Rejected : ActivationStatus.Ended;
        a.EndedAt = now;
        a.EndedBy = actor.UserId;
        await Seal(db, a.UserId, now, ct);
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("break_glass.ended", "user", a.UserId.ToString(),
            After: new JsonObject { ["activation_id"] = a.Id.ToString(), ["status"] = Snake.ToSnake(a.Status.ToString()) }, Reason: req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(await ToDto(db, a, clock, ct));
    }

    internal static async Task Seal(RdcDbContext db, Guid userId, DateTimeOffset now, CancellationToken ct)
    {
        await db.Set<User>().Where(u => u.Id == userId).ExecuteUpdateAsync(s => s.SetProperty(u => u.Status, UserStatus.Disabled), ct);
        await db.Set<RoleAssignment>().Where(r => r.UserId == userId && r.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.RevokedAt, now).SetProperty(r => r.RevokeReason, "break-glass ended"), ct);
    }
}
