using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Rdc.Platform;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Api.Auth;

/// <summary>Per-minute budgets (M2 hardening, prompt S21). Fixed windows: simple, and generous enough that people never meet them.</summary>
public sealed class RateLimitOptions
{
    /// <summary>Admin writes per tenant (all its users together).</summary>
    public int TenantWritesPerMinute { get; set; } = 600;
    /// <summary>Command requests per tenant: the brake on scripted mass locks, on top of the mass_action alert.</summary>
    public int TenantCommandRequestsPerMinute { get; set; } = 120;
    public int DeviceRequestsPerMinute { get; set; } = 60;
    /// <summary>Sign-in, setup and enrollment per client IP (accounts also lock after 5 wrong attempts).</summary>
    public int PublicRequestsPerMinute { get; set; } = 120;
}

/// <summary>
/// Runs after authentication, so the partition is the verified tenant or device, never something the caller chose. Answers 429
/// rate_limited with Retry-After. Reads by people are not limited here.
/// </summary>
internal sealed class RateLimitMiddleware(RequestDelegate next, IOptions<RateLimitOptions> options) : IDisposable
{
    private readonly PartitionedRateLimiter<string> _limiter = PartitionedRateLimiter.Create<string, string>(key =>
        RateLimitPartition.GetFixedWindowLimiter(key, k => new FixedWindowRateLimiterOptions
        {
            PermitLimit = Limit(options.Value, k), Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true,
        }));

    private static int Limit(RateLimitOptions o, string key) => key[..key.IndexOf(':', StringComparison.Ordinal)] switch
    {
        "cmd" => o.TenantCommandRequestsPerMinute,
        "write" => o.TenantWritesPerMinute,
        "device" => o.DeviceRequestsPerMinute,
        _ => o.PublicRequestsPerMinute,
    };

    public async Task InvokeAsync(HttpContext ctx, TenantContext tenant, DeviceContext device)
    {
        var endpoint = ctx.GetEndpoint();
        var keys = new List<string>(2);
        if (endpoint?.Metadata.GetMetadata<AgentEndpointMetadata>() is not null && device.Identity is { } d)
            keys.Add($"device:{d.DeviceId}");
        else if (endpoint?.Metadata.GetMetadata<PublicEndpointMetadata>() is not null)
            keys.Add($"ip:{ctx.Connection.RemoteIpAddress}");
        else if (endpoint?.Metadata.GetMetadata<RequirePermissionMetadata>() is not null && !HttpMethods.IsGet(ctx.Request.Method) && tenant.TenantId is { } t)
        {
            keys.Add($"write:{t}");
            if ((endpoint as RouteEndpoint)?.RoutePattern.RawText == "/v1/devices/{id:guid}/commands") keys.Add($"cmd:{t}");
        }

        foreach (var key in keys)
        {
            using var lease = _limiter.AttemptAcquire(key);
            if (lease.IsAcquired) continue;
            ctx.Response.Headers.RetryAfter = (lease.TryGetMetadata(MetadataName.RetryAfter, out var retry) ? (int)Math.Ceiling(retry.TotalSeconds) : 60)
                .ToString(CultureInfo.InvariantCulture);
            await Problems.WriteAsync(ctx, 429, "rate_limited", "Too many requests from your organisation in the last minute. Try again shortly.");
            return;
        }
        await next(ctx);
    }

    public void Dispose() => _limiter.Dispose();
}
