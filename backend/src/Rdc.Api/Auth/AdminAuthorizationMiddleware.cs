using System.Globalization;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Rdc.Modules.Identity;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Api.Auth;

public sealed class AdminAuthOptions
{
    public string Authority { get; set; } = "";
    /// <summary>Issuer of the static IdP's tokens, if it differs from Authority (tests: a local issuer without discovery).</summary>
    public string Issuer { get; set; } = "";
    /// <summary>The tenant every static-IdP user belongs to (pre-tenancy deployments: RentFoxxy). Per-tenant SSO uses identity_providers.</summary>
    public Guid TenantId { get; set; } = TenantContext.RentFoxxyTenantId;
    public string Audience { get; set; } = "rdc-api";
    public bool RequireHttpsMetadata { get; set; } = true;
    /// <summary>Claim proving MFA. Entra v1 tokens / most IdPs: amr contains "mfa". Entra v2 can use acrs with an auth context id.</summary>
    public string MfaClaim { get; set; } = "amr";
    public string[] MfaValues { get; set; } = ["mfa"];
    public int MaxSessionHours { get; set; } = 8;
    public int StepUpMinutes { get; set; } = 5;
}

/// <summary>
/// The single authorisation gate for admin endpoints. Order: bearer token -> MFA -> session age ->
/// RDC user + roles -> permission -> step-up. The UI only hides what this already forbids.
/// </summary>
public sealed partial class AdminAuthorizationMiddleware(RequestDelegate next, IOptions<AdminAuthOptions> options, TimeProvider clock, ILogger<AdminAuthorizationMiddleware> log)
{
    public async Task InvokeAsync(HttpContext ctx, IdentityService identity, ActorContext actor, IAuditLog audit, Rdc.Platform.Db.RdcDbContext db,
        TenantContext tenant, ITenants tenants, IServiceScopeFactory scopes, IConfiguration config)
    {
        var meta = ctx.GetEndpoint()?.Metadata;
        var perm = meta?.GetMetadata<RequirePermissionMetadata>();
        if (meta is null || perm is null)
        {
            // ERP endpoints: HMAC endpoint filter (ErpSignature). Agent endpoints: AgentAuthMiddleware.
            await next(ctx);
            return;
        }

        var o = options.Value;
        var user = ctx.User;
        if (user.Identity?.IsAuthenticated != true)
        {
            ctx.Response.Headers.WWWAuthenticate = "Bearer";
            await Problems.WriteAsync(ctx, 401, "unauthenticated");
            return;
        }

        var sub = user.FindFirstValue("sub");
        var authTime = ReadUnix(user, "auth_time") ?? ReadUnix(user, "iat");
        if (sub is null || authTime is null)
        {
            await Problems.WriteAsync(ctx, 401, "invalid_token", "Token lacks sub or auth_time/iat.");
            return;
        }

        var mfaValues = user.FindAll(o.MfaClaim).SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToList();
        if (!mfaValues.Any(v => o.MfaValues.Contains(v, StringComparer.Ordinal)))
        {
            await Problems.WriteAsync(ctx, 401, "mfa_required", "Sign in again with multi-factor authentication.");
            return;
        }

        var now = clock.GetUtcNow();
        if (now - authTime > TimeSpan.FromHours(o.MaxSessionHours))
        {
            await Problems.WriteAsync(ctx, 401, "session_expired");
            return;
        }

        // ADR-0017: the home tenant follows from the validated issuer — never from the body, path or a header.
        var home = await HomeTenantAsync(user, o, tenants, config, ctx.RequestAborted);
        var homeInfo = home is null ? null : await tenants.GetAsync(home.Value, ctx.RequestAborted);
        if (homeInfo is null)
        {
            await Problems.WriteAsync(ctx, 401, "unknown_tenant", "This sign-in is not linked to an organisation.");
            return;
        }
        var claims = new IdpClaims(sub, user.FindFirstValue("email") ?? user.FindFirstValue("preferred_username"),
            user.FindFirstValue("name"), authTime.Value, string.Join(' ', mfaValues));

        ResolvedUser resolved;
        var grantHeader = ctx.Request.Headers[SupportGrantHeader].ToString();
        if (grantHeader.Length > 0)
        {
            // A platform user acting inside a customer tenant: only through an approved, unexpired grant of their own; read-only role.
            if (!homeInfo.IsPlatform || !Guid.TryParse(grantHeader, out var grantId))
            {
                await Problems.WriteAsync(ctx, 403, "support_grant_invalid", "Support grants are for platform users.");
                return;
            }
            ResolvedUser? platformUser = null;
            await TenantScopes.InTenantAsync(scopes, homeInfo.Id, async (sp, c) =>
            {
                platformUser = await sp.GetRequiredService<IdentityService>().ResolveAsync(claims, true, c);
            }, ctx.RequestAborted, actor);
            var grant = platformUser is { Disabled: false }
                ? await IdentityGrants.FindActiveAsync(db, grantId, platformUser.Id, now, ctx.RequestAborted)
                : null;
            if (grant is null)
            {
                await Problems.WriteAsync(ctx, 403, "support_grant_invalid", "No active support grant with this id is yours. Ask the tenant to approve one.");
                return;
            }
            tenant.Set(grant.TenantId);
            actor.Type = ActorType.User;
            actor.Id = platformUser!.Id.ToString();
            actor.UserId = platformUser.Id;
            actor.AuthTime = authTime;
            actor.IsPlatformUser = true;
            actor.SupportGrantId = grant.Id;
            actor.BreakGlass = false;
            actor.Roles = [Role.Support];
            resolved = platformUser with { Roles = [Role.Support] };
        }
        else
        {
            tenant.Set(homeInfo.Id);
            resolved = await identity.ResolveAsync(claims, homeInfo.IsPlatform, ctx.RequestAborted);
        }

        if (resolved.Disabled)
        {
            await Problems.WriteAsync(ctx, 403, "user_disabled");
            return;
        }
        if (resolved.Roles.Count == 0)
        {
            LogNoRole(log, resolved.Id, ctx.Request.Path);
            await Problems.WriteAsync(ctx, 403, "no_role", "You have no role in this organisation. Ask your Tenant Admin for access.");
            return;
        }
        // The tenant comes from the token only. A request that names a different tenant (query, header or top-level JSON field) is refused and audited.
        if (await SuppliedTenantAsync(ctx) is { } supplied && supplied != tenant.Required)
        {
            await using (var tx = await db.Database.BeginTransactionAsync(ctx.RequestAborted))
            {
                await audit.AppendAsync(new AuditEntry("access.tenant_mismatch", "endpoint", $"{ctx.Request.Method} {ctx.Request.Path}",
                    After: new JsonObject { ["supplied_tenant_id"] = supplied.ToString() }), ctx.RequestAborted);
                await tx.CommitAsync(ctx.RequestAborted);
            }
            await Problems.WriteAsync(ctx, 400, "tenant_mismatch", "The organisation is taken from your sign-in; this request names a different one.");
            return;
        }
        // Suspension freezes changes (commands, enrollments, settings); reading stays possible so the tenant can see why.
        var acting = actor.SupportGrantId is null ? homeInfo : await tenants.GetAsync(tenant.Required, ctx.RequestAborted);
        if (acting is { IsActive: false } && !HttpMethods.IsGet(ctx.Request.Method))
        {
            await Problems.WriteAsync(ctx, 403, "tenant_suspended", "This organisation is suspended; changes are paused until the operator reactivates it.");
            return;
        }
        if (!Rbac.Allows(resolved.Roles, perm.Permission))
        {
            await using (var tx = await db.Database.BeginTransactionAsync(ctx.RequestAborted))
            {
                await audit.AppendAsync(new AuditEntry("access.denied", "endpoint", $"{ctx.Request.Method} {ctx.Request.Path}",
                    After: new JsonObject { ["permission"] = perm.Permission.ToString() }), ctx.RequestAborted);
                await tx.CommitAsync(ctx.RequestAborted);
            }
            await Problems.WriteAsync(ctx, 403, "forbidden", "Your role does not allow this action.");
            return;
        }
        if (meta.GetMetadata<RequireStepUpMetadata>() is not null && now - authTime > TimeSpan.FromMinutes(o.StepUpMinutes))
        {
            ctx.Response.Headers.WWWAuthenticate =
                $"Bearer error=\"insufficient_user_authentication\", max_age={o.StepUpMinutes * 60}";
            await Problems.WriteAsync(ctx, 401, "step_up_required", $"Re-authenticate with MFA (within {o.StepUpMinutes} minutes) to continue.");
            return;
        }

        await next(ctx);
    }

    public const string SupportGrantHeader = "X-Rdc-Support-Grant";

    /// <summary>A tenant id the caller put in the request, if any. Unparseable values count as a mismatch (Guid.Empty).</summary>
    private static async Task<Guid?> SuppliedTenantAsync(HttpContext ctx)
    {
        static Guid Parse(string v) => Guid.TryParse(v, out var g) ? g : Guid.Empty;
        if (ctx.Request.Query.TryGetValue("tenant_id", out var q)) return Parse(q.ToString());
        if (ctx.Request.Headers.TryGetValue("X-Rdc-Tenant-Id", out var h)) return Parse(h.ToString());
        if (HttpMethods.IsGet(ctx.Request.Method) || ctx.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true
            || ctx.Request.ContentLength > 1_000_000) return null;
        ctx.Request.EnableBuffering();
        try
        {
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object && doc.RootElement.TryGetProperty("tenant_id", out var t)
                ? Parse(t.ToString()) : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null; // the endpoint reports the malformed body
        }
        finally
        {
            ctx.Request.Body.Position = 0;
        }
    }

    private static async Task<Guid?> HomeTenantAsync(ClaimsPrincipal user, AdminAuthOptions o, ITenants tenants, IConfiguration config, CancellationToken ct)
    {
        var iss = user.FindFirstValue("iss");
        if (iss == (config["Auth:BuiltIn:Issuer"] ?? new BuiltInAuthOptions().Issuer))
            return Guid.TryParse(user.FindFirstValue("tid"), out var tid) ? tid : null; // we signed this claim
        var staticIssuer = string.IsNullOrEmpty(o.Issuer) ? o.Authority : o.Issuer;
        if (iss == staticIssuer) return o.TenantId;
        return iss is null ? null : (await tenants.IssuerAsync(iss, ct))?.TenantId;
    }

    private static DateTimeOffset? ReadUnix(ClaimsPrincipal p, string claim) =>
        long.TryParse(p.FindFirstValue(claim), NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? DateTimeOffset.FromUnixTimeSeconds(s) : null;

    [LoggerMessage(Level = LogLevel.Information, Message = "User {UserId} has no RDC role; denied {Path}")]
    private static partial void LogNoRole(ILogger logger, Guid userId, PathString path);
}

/// <summary>Correlation ID flows UI -> API -> queue -> agent -> ack. Accepts a caller-supplied UUID, else mints a UUIDv7.</summary>
public sealed class CorrelationMiddleware(RequestDelegate next)
{
    public const string Header = "X-Correlation-Id";

    public Task InvokeAsync(HttpContext ctx, ActorContext actor)
    {
        actor.CorrelationId = Guid.TryParse(ctx.Request.Headers[Header], out var g) ? g : Guid.CreateVersion7();
        actor.Ip = ctx.Connection.RemoteIpAddress?.ToString();
        ctx.Response.Headers[Header] = actor.CorrelationId.ToString();
        System.Diagnostics.Activity.Current?.SetTag("rdc.correlation_id", actor.CorrelationId.ToString());
        return next(ctx);
    }
}
