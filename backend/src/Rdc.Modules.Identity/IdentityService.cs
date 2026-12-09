using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Db;

namespace Rdc.Modules.Identity;

public sealed record ResolvedUser(Guid Id, bool Disabled, bool IsBreakGlass, IReadOnlyList<Role> Roles);

public sealed record IdpClaims(string Subject, string? Email, string? Name, DateTimeOffset AuthTime, string? Amr);

/// <summary>
/// Maps an authenticated identity to an RDC user of the current tenant and its active roles. Roles live in RDC, never in the token.
/// Runs inside the tenant scope the token resolved to; the user lookup is therefore tenant-scoped (EF filter + RLS).
/// </summary>
public sealed class IdentityService(RdcDbContext db, IAuditLog audit, ActorContext actor, TimeProvider clock)
{
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(8);

    /// <param name="platformTenant">Platform roles count only in the platform tenant, tenant roles only in a vendor tenant.</param>
    public async Task<ResolvedUser> ResolveAsync(IdpClaims c, bool platformTenant, CancellationToken ct)
    {
        actor.Type = ActorType.User;
        actor.Id = $"sub:{c.Subject}";

        var user = await db.Set<User>().FirstOrDefaultAsync(u => u.IdpSubject == c.Subject, ct)
                   ?? await ProvisionAsync(c, ct);
        actor.Id = user.Id.ToString();
        actor.UserId = user.Id;
        actor.AuthTime = c.AuthTime;
        actor.BreakGlass = user.IsBreakGlass; // set before any audit row below, so every row under the account is flagged

        if (user.LastAuthAt is null || c.AuthTime > user.LastAuthAt)
        {
            var kind = user.LastAuthAt is { } last && c.AuthTime - last < SessionLifetime ? "auth.step_up" : "auth.login";
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            // Conditional update: concurrent requests with the same token record the login once.
            var updated = await db.Set<User>()
                .Where(u => u.Id == user.Id && (u.LastAuthAt == null || u.LastAuthAt < c.AuthTime))
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.LastAuthAt, c.AuthTime), ct);
            if (updated == 1)
                await audit.AppendAsync(new AuditEntry(kind, "user", user.Id.ToString(),
                    After: new JsonObject { ["auth_time"] = c.AuthTime, ["amr"] = c.Amr }), ct);
            await tx.CommitAsync(ct);
        }

        var now = clock.GetUtcNow();
        // A sealed account has no roles unless a two-admin activation is live (it expires on its own after 4 hours).
        var sealedNow = user.IsBreakGlass && !await db.Set<BreakGlassActivation>().AnyAsync(a => a.UserId == user.Id
            && a.Status == ActivationStatus.Active && a.ExpiresAt > now, ct);
        var roles = user.Status == UserStatus.Disabled || sealedNow
            ? []
            : (await db.Set<RoleAssignment>().AsNoTracking().Where(r => r.UserId == user.Id && r.RevokedAt == null).ToListAsync(ct))
                .Where(r => r.IsActive(now) && Rdc.Platform.Security.Rbac.FitsTenant(r.Role, platformTenant)).Select(r => r.Role).Distinct().ToList();
        actor.Roles = roles;
        actor.BreakGlass = user.IsBreakGlass;
        actor.IsPlatformUser = platformTenant;
        return new ResolvedUser(user.Id, user.Status == UserStatus.Disabled || sealedNow, user.IsBreakGlass, roles);
    }

    private async Task<User> ProvisionAsync(IdpClaims c, CancellationToken ct)
    {
        var user = new User
        {
            IdpSubject = c.Subject,
            Email = c.Email ?? "",
            DisplayName = c.Name ?? c.Email ?? c.Subject,
        };
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            db.Set<User>().Add(user);
            await db.SaveChangesAsync(ct);
            await audit.AppendAsync(new AuditEntry("user.provisioned", "user", user.Id.ToString(),
                After: new JsonObject { ["email"] = user.Email, ["display_name"] = user.DisplayName }), ct);
            await tx.CommitAsync(ct);
            return user;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.ChangeTracker.Clear(); // lost a race with a parallel first request
            return await db.Set<User>().FirstAsync(u => u.IdpSubject == c.Subject, ct);
        }
    }
}
