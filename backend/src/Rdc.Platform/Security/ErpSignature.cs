using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Rdc.Platform.Http;

namespace Rdc.Platform.Security;

/// <summary>
/// HMAC-SHA256 request signing between the CRM and RDC, both directions (docs/erp/events.md):
/// RDC-Signature: v1=hex(HMAC(secret, "{RDC-Timestamp}.{METHOD} {path?query}." + body)). Timestamps outside ±5 min are refused;
/// replays inside the window are harmless because every message_id is deduplicated.
/// </summary>
public static class ErpSignature
{
    public const string TimestampHeader = "RDC-Timestamp";
    public const string SignatureHeader = "RDC-Signature";
    public const string BodyItem = "rdc.erp.body";
    public static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);
    private const int MaxBodyBytes = 256 * 1024;

    public static string Sign(string secret, long timestamp, string method, string pathAndQuery, ReadOnlySpan<byte> body)
    {
        var prefix = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{timestamp}.{method.ToUpperInvariant()} {pathAndQuery}."));
        var msg = new byte[prefix.Length + body.Length];
        prefix.CopyTo(msg, 0);
        body.CopyTo(msg.AsSpan(prefix.Length));
        return "v1=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), msg));
    }

    public static bool Verify(IEnumerable<string> secrets, string? timestamp, string? signature, string method, string pathAndQuery, ReadOnlySpan<byte> body,
        DateTimeOffset now)
    {
        if (signature is null || !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var ts)) return false;
        if (Math.Abs(now.ToUnixTimeSeconds() - ts) > Tolerance.TotalSeconds) return false;
        var given = Encoding.ASCII.GetBytes(signature.Trim());
        var ok = false;
        foreach (var s in secrets) // every configured secret is tried: rotation keeps old and new valid for a while
            ok |= CryptographicOperations.FixedTimeEquals(given, Encoding.ASCII.GetBytes(Sign(s, ts, method, pathAndQuery, body)));
        return ok;
    }

    /// <summary>The ERP access class gate. Fails closed: no Erp:InboundSecrets configured = 503.</summary>
    internal static async ValueTask<object?> FilterAsync(EndpointFilterInvocationContext inv, EndpointFilterDelegate next)
    {
        var ctx = inv.HttpContext;
        var secrets = ctx.RequestServices.GetRequiredService<IConfiguration>().GetSection("Erp:InboundSecrets").Get<string[]>()?
            .Where(s => s.Length >= 32).ToArray() ?? [];
        if (secrets.Length == 0) return Problems.Of(503, "erp_not_configured", "No ERP webhook secret (≥32 chars) is configured.");
        if (ctx.Request.ContentLength > MaxBodyBytes) return Problems.Of(413, "payload_too_large");
        using var ms = new MemoryStream();
        await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
        if (ms.Length > MaxBodyBytes) return Problems.Of(413, "payload_too_large");
        var body = ms.ToArray();
        var now = ctx.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        if (!Verify(secrets, ctx.Request.Headers[TimestampHeader], ctx.Request.Headers[SignatureHeader], ctx.Request.Method,
                ctx.Request.Path + ctx.Request.QueryString, body, now))
            return Problems.Of(401, "invalid_signature", "RDC-Timestamp/RDC-Signature missing, stale or wrong.");
        ctx.Items[BodyItem] = body;
        var actor = ctx.RequestServices.GetRequiredService<ActorContext>();
        actor.Type = ActorType.Erp;
        actor.Id = "crm";
        // The credential decides the tenant (M1: one CRM, Erp:TenantId, default RentFoxxy). Per-tenant connectors arrive in M4.
        var tenantId = ctx.RequestServices.GetRequiredService<IConfiguration>().GetValue<Guid?>("Erp:TenantId") ?? Db.TenantContext.RentFoxxyTenantId;
        ctx.RequestServices.GetRequiredService<Db.TenantContext>().Set(tenantId);
        return await next(inv);
    }
}
