using System.Globalization;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Rdc.Modules.Identity;
using Rdc.Platform;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Api.Auth;

public sealed class AdminAuthOptions
{
    public string Authority { get; set; } = "";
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
    public async Task InvokeAsync(HttpContext ctx, IdentityService identity, ActorContext actor, IAuditLog audit, Rdc.Platform.Db.RdcDbContext db)
    {
        var meta = ctx.GetEndpoint()?.Metadata;
        var perm = meta?.GetMetadata<RequirePermissionMetadata>();
        if (meta is null || perm is null)
        {
            if (meta?.GetMetadata<AgentEndpointMetadata>() is not null || meta?.GetMetadata<ErpEndpointMetadata>() is not null)
            {
                // Device mTLS and ERP HMAC gates arrive in Phases 1 and 3. Until then these classes fail closed.
                await Problems.WriteAsync(ctx, 501, "not_supported", "This endpoint class is not enabled yet.");
                return;
            }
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

        var resolved = await identity.ResolveAsync(new IdpClaims(sub, user.FindFirstValue("email") ?? user.FindFirstValue("preferred_username"),
            user.FindFirstValue("name"), authTime.Value, string.Join(' ', mfaValues)), ctx.RequestAborted);

        if (resolved.Disabled)
        {
            await Problems.WriteAsync(ctx, 403, "user_disabled");
            return;
        }
        if (resolved.Roles.Count == 0)
        {
            LogNoRole(log, resolved.Id, ctx.Request.Path);
            await Problems.WriteAsync(ctx, 403, "no_role", "You have no RDC role. Ask a Platform Admin for access.");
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
