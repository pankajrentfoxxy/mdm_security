using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Modules.Identity;

internal enum SupportGrantStatus { Pending, Active, Rejected, Revoked }

/// <summary>
/// Platform table (ADR-0017): a platform user may act inside one tenant, read-only (Support role), for 4 hours,
/// only after a tenant admin approves. Every audit row under it carries support_grant_id and lands in the tenant's chain.
/// </summary>
internal sealed class SupportGrant : IPlatformEntity
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid TargetTenantId { get; set; }
    public Guid RequestedBy { get; set; }
    public required string RequestedByEmail { get; set; }
    public required string Reason { get; set; }
    public SupportGrantStatus Status { get; set; } = SupportGrantStatus.Pending;
    public DateTimeOffset RequestedAt { get; set; } = DateTimeOffset.UtcNow;
    public Guid? DecidedBy { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
}

internal sealed class SupportGrantConfig : IEntityTypeConfiguration<SupportGrant>
{
    public void Configure(EntityTypeBuilder<SupportGrant> b)
    {
        b.ToTable("support_grants");
        b.HasIndex(x => new { x.TargetTenantId, x.Status });
        b.HasIndex(x => x.RequestedBy);
    }
}

public sealed record ActiveSupportGrant(Guid Id, Guid TenantId, DateTimeOffset ExpiresAt);

/// <summary>Used by the API's authorisation gate.</summary>
public static class IdentityGrants
{
    public static Task<ActiveSupportGrant?> FindActiveAsync(RdcDbContext db, Guid grantId, Guid platformUserId, DateTimeOffset now, CancellationToken ct) =>
        SupportGrantEndpoints.FindActiveAsync(db, grantId, platformUserId, now, ct);
}

internal static class SupportGrantEndpoints
{
    public const string Header = "X-Rdc-Support-Grant";
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(4);

    public static void Map(IEndpointRouteBuilder app)
    {
        var p = app.MapGroup("/v1/platform/support-grants").WithTags("Platform");
        p.MapPost("", Request).Produces<SupportGrantDto>(201).ProducesProblem(400).ProducesProblem(404).ProducesProblem(409)
            .RequirePermission(Permission.PlatformSupportRequest)
            .WithSummary("Asks a tenant for 4 hours of read-only access. The tenant id names whom to ask; nothing is accessible until a tenant admin approves.");
        p.MapGet("", Mine).Produces<List<SupportGrantDto>>().RequirePermission(Permission.PlatformSupportRequest)
            .WithSummary("Your support grants. An active one is used by sending its id in X-Rdc-Support-Grant (the tenant switcher).");

        var t = app.MapGroup("/v1/support-grants").WithTags("Tenant");
        t.MapGet("", ForTenant).Produces<List<SupportGrantDto>>().RequirePermission(Permission.SupportGrantApprove);
        t.MapPost("/{id:guid}/approve", (Guid id, TenantActionRequest req, RdcDbContext db, TenantContext tenant, IAuditLog audit, ActorContext actor, TimeProvider clock,
                CancellationToken ct) => Decide(id, req, SupportGrantStatus.Active, db, tenant, audit, actor, clock, ct))
            .Produces<SupportGrantDto>().ProducesProblem(404).ProducesProblem(409).RequirePermission(Permission.SupportGrantApprove).RequireStepUp();
        t.MapPost("/{id:guid}/reject", (Guid id, TenantActionRequest req, RdcDbContext db, TenantContext tenant, IAuditLog audit, ActorContext actor, TimeProvider clock,
                CancellationToken ct) => Decide(id, req, SupportGrantStatus.Rejected, db, tenant, audit, actor, clock, ct))
            .Produces<SupportGrantDto>().ProducesProblem(404).ProducesProblem(409).RequirePermission(Permission.SupportGrantApprove);
        t.MapPost("/{id:guid}/revoke", (Guid id, TenantActionRequest req, RdcDbContext db, TenantContext tenant, IAuditLog audit, ActorContext actor, TimeProvider clock,
                CancellationToken ct) => Decide(id, req, SupportGrantStatus.Revoked, db, tenant, audit, actor, clock, ct))
            .Produces<SupportGrantDto>().ProducesProblem(404).ProducesProblem(409).RequirePermission(Permission.SupportGrantApprove)
            .WithSummary("Ends an active grant now.");
    }

    private static string StatusOf(SupportGrant g, DateTimeOffset now) =>
        g.Status == SupportGrantStatus.Active && g.ExpiresAt <= now ? "expired" : Snake.ToSnake(g.Status.ToString());

    private static SupportGrantDto Dto(SupportGrant g, DateTimeOffset now, string? tenantName = null) => new(g.Id, g.TargetTenantId, tenantName, g.RequestedBy,
        g.RequestedByEmail, g.Reason, StatusOf(g, now), g.RequestedAt, g.DecidedBy, g.DecidedAt, g.ExpiresAt);

    /// <summary>The grant a platform user's request names, if it is theirs, approved and unexpired.</summary>
    internal static async Task<ActiveSupportGrant?> FindActiveAsync(RdcDbContext db, Guid grantId, Guid platformUserId, DateTimeOffset now, CancellationToken ct) =>
        await db.Set<SupportGrant>().AsNoTracking()
            .Where(g => g.Id == grantId && g.RequestedBy == platformUserId && g.Status == SupportGrantStatus.Active && g.ExpiresAt > now)
            .Select(g => new ActiveSupportGrant(g.Id, g.TargetTenantId, g.ExpiresAt!.Value)).FirstOrDefaultAsync(ct);

    private static async Task<IResult> Request(RequestSupportGrantRequest req, RdcDbContext db, ITenants tenants, IAuditLog audit, ActorContext actor,
        IServiceScopeFactory scopes, TimeProvider clock, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Trim().Length < 10) return Problems.Of(400, "reason_required");
        var t = await tenants.GetAsync(req.TargetTenantId, ct);
        if (t is null || t.IsPlatform) return Problems.Of(404, "tenant_not_found");
        var now = clock.GetUtcNow();
        var me = await db.Set<User>().AsNoTracking().FirstAsync(u => u.Id == actor.UserId, ct);
        if (await db.Set<SupportGrant>().AnyAsync(g => g.TargetTenantId == t.Id && g.RequestedBy == me.Id
                && (g.Status == SupportGrantStatus.Pending || (g.Status == SupportGrantStatus.Active && g.ExpiresAt > now)), ct))
            return Problems.Of(409, "support_grant_open", "You already have a pending or active grant for this tenant.");
        var g = new SupportGrant { TargetTenantId = t.Id, RequestedBy = me.Id, RequestedByEmail = me.Email, Reason = req.Reason.Trim(), RequestedAt = now };
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            db.Set<SupportGrant>().Add(g);
            await db.SaveChangesAsync(ct);
            await audit.AppendAsync(new AuditEntry("platform.support_grant_requested", "support_grant", g.Id.ToString(),
                After: new JsonObject { ["tenant_id"] = t.Id.ToString() }, Reason: g.Reason), ct);
            await tx.CommitAsync(ct);
        }
        // Shown to the tenant in its own audit trail too.
        await TenantScopes.InTenantAsync(scopes, t.Id, async (sp, c) =>
        {
            var tdb = sp.GetRequiredService<RdcDbContext>();
            await using var tx = await tdb.Database.BeginTransactionAsync(c);
            await sp.GetRequiredService<IAuditLog>().AppendAsync(new AuditEntry("support_grant.requested", "support_grant", g.Id.ToString(),
                After: new JsonObject { ["requested_by_email"] = g.RequestedByEmail }, Reason: g.Reason), c);
            await tx.CommitAsync(c);
        }, ct, actor);
        return TypedResults.Created($"/v1/platform/support-grants/{g.Id}", Dto(g, now, t.DisplayName));
    }

    private static async Task<IResult> Mine(RdcDbContext db, ITenants tenants, ActorContext actor, TimeProvider clock, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var rows = await db.Set<SupportGrant>().AsNoTracking().Where(g => g.RequestedBy == actor.UserId).OrderByDescending(g => g.RequestedAt).Take(100).ToListAsync(ct);
        var list = new List<SupportGrantDto>();
        foreach (var g in rows) list.Add(Dto(g, now, (await tenants.GetAsync(g.TargetTenantId, ct))?.DisplayName));
        return TypedResults.Ok(list);
    }

    private static async Task<IResult> ForTenant(RdcDbContext db, TenantContext tenant, TimeProvider clock, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var rows = await db.Set<SupportGrant>().AsNoTracking().Where(g => g.TargetTenantId == tenant.Required).OrderByDescending(g => g.RequestedAt)
            .Take(100).ToListAsync(ct);
        return TypedResults.Ok(rows.Select(g => Dto(g, now)).ToList());
    }

    private static async Task<IResult> Decide(Guid id, TenantActionRequest req, SupportGrantStatus to, RdcDbContext db, TenantContext tenant, IAuditLog audit,
        ActorContext actor, TimeProvider clock, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Trim().Length < 10) return Problems.Of(400, "reason_required");
        var now = clock.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var g = await db.Set<SupportGrant>().FirstOrDefaultAsync(x => x.Id == id && x.TargetTenantId == tenant.Required, ct);
        if (g is null) return Problems.Of(404, "support_grant_not_found");
        var from = StatusOf(g, now);
        var allowed = to == SupportGrantStatus.Revoked ? from == "active" : from == "pending";
        if (!allowed) return Problems.Of(409, "support_grant_state", $"The grant is {from}.");
        g.Status = to;
        g.DecidedBy = actor.UserId;
        g.DecidedAt = now;
        if (to == SupportGrantStatus.Active) g.ExpiresAt = now + Lifetime;
        if (to == SupportGrantStatus.Revoked) g.ExpiresAt = now;
        await db.SaveChangesAsync(ct);
        var verb = to switch { SupportGrantStatus.Active => "approved", SupportGrantStatus.Rejected => "rejected", _ => "revoked" };
        await audit.AppendAsync(new AuditEntry($"support_grant.{verb}", "support_grant", g.Id.ToString(), new JsonObject { ["status"] = from },
            new JsonObject { ["status"] = StatusOf(g, now), ["expires_at"] = g.ExpiresAt, ["requested_by_email"] = g.RequestedByEmail }, req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(Dto(g, now));
    }
}
