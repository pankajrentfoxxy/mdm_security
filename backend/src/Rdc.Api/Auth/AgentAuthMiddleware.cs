using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Rdc.Platform;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Api.Auth;

/// <summary>ADR-0008. How agent requests reach the API and how their client certificate is presented.</summary>
public sealed class AgentAuthOptions
{
    /// <summary>
    /// Local port that serves agent endpoints only (Kestrel endpoint with client certificates). Admin endpoints answer 404 on it,
    /// and agent endpoints answer 404 on every other port. Null = no port separation (tests only).
    /// </summary>
    public int? AgentPort { get; set; }

    /// <summary>
    /// When a TLS-terminating gateway sits in front, it forwards the verified client cert in this header (base64 DER or URL-encoded PEM).
    /// Accepted only together with <see cref="GatewaySecret"/>; otherwise anyone could claim any certificate.
    /// </summary>
    public string? ForwardedCertHeader { get; set; }
    public string GatewaySecretHeader { get; set; } = "X-Rdc-Gateway-Secret";
    public string? GatewaySecret { get; set; }
}

/// <summary>
/// The gate for agent endpoints: the device is identified by its client certificate only (never by a body field).
/// Unknown, revoked or foreign certificates get 401 and a security event — never an automatic action.
/// </summary>
public sealed partial class AgentAuthMiddleware(RequestDelegate next, IOptions<AgentAuthOptions> options, ILogger<AgentAuthMiddleware> log)
{
    public async Task InvokeAsync(HttpContext ctx, DeviceContext device, ActorContext actor, TenantContext tenant, IDeviceIdentityService identities, ISecurityEvents security,
        IServiceScopeFactory scopes)
    {
        var o = options.Value;
        var meta = ctx.GetEndpoint()?.Metadata;
        var agent = meta?.GetMetadata<AgentEndpointMetadata>();
        var onAgentPort = o.AgentPort is { } port && ctx.Connection.LocalPort == port;

        if (o.AgentPort is not null && meta?.GetMetadata<PublicEndpointMetadata>() is null && (agent is not null) != onAgentPort)
        {
            await Problems.WriteAsync(ctx, 404, "not_found");
            return;
        }
        if (agent is null || agent.EnrollmentToken)
        {
            await next(ctx); // enrollment authenticates with the single-use token in the body
            return;
        }

        var cert = ReadCertificate(ctx, o);
        if (cert is null)
        {
            await Problems.WriteAsync(ctx, 401, "cert_required", "A device client certificate is required.");
            return;
        }

        var (identity, reason) = await identities.ResolveAsync(cert, ctx.RequestAborted);
        if (identity is null && tenant.TenantId is null)
        {
            // No verified tenant (bad chain, unknown tenant): the claim cannot be trusted, so the operator's tenant records it.
            var thumb = cert.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant();
            LogRejected(log, reason!, thumb, ctx.Request.Path);
            await TenantScopes.InTenantAsync(scopes, TenantContext.PlatformTenantId, (sp, c) => sp.GetRequiredService<ISecurityEvents>().RaiseAsync("cert_invalid",
                "medium", null, new JsonObject { ["reason"] = reason, ["cert_thumbprint"] = thumb, ["path"] = ctx.Request.Path.Value, ["remote_ip"] = actor.Ip },
                ct: c), ctx.RequestAborted, actor);
            await Problems.WriteAsync(ctx, 401, "cert_invalid", "The device certificate is not recognised. Re-enroll the device.");
            return;
        }
        if (identity is null)
        {
            // ponytail: one row per rejected request; add per-thumbprint de-duplication if a misbehaving agent floods this.
            var type = reason!.StartsWith("chain_invalid", StringComparison.Ordinal) ? "cert_invalid" : "unenrolled_telemetry";
            await security.RaiseAsync(type, "medium", null, new JsonObject
            {
                ["reason"] = reason, ["cert_thumbprint"] = cert.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant(),
                ["path"] = ctx.Request.Path.Value, ["remote_ip"] = actor.Ip,
            }, ct: ctx.RequestAborted);
            await Problems.WriteAsync(ctx, 401, "cert_invalid", "The device certificate is not recognised. Re-enroll the device.");
            return;
        }

        device.Identity = identity;
        device.Certificate = cert;
        actor.Type = ActorType.Agent;
        actor.Id = identity.DeviceId.ToString();
        await next(ctx);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent certificate rejected before tenant resolution: {Reason} {Thumbprint} {Path}")]
    private static partial void LogRejected(ILogger logger, string reason, string thumbprint, PathString path);

    private static X509Certificate2? ReadCertificate(HttpContext ctx, AgentAuthOptions o)
    {
        if (ctx.Connection.ClientCertificate is { } tls) return tls;
        if (o.ForwardedCertHeader is null || o.GatewaySecret is null) return null;

        var secret = ctx.Request.Headers[o.GatewaySecretHeader].ToString();
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(o.GatewaySecret))) return null;

        var raw = ctx.Request.Headers[o.ForwardedCertHeader].ToString();
        if (raw.Length == 0) return null;
        try
        {
            var text = Uri.UnescapeDataString(raw);
            return text.Contains("-----BEGIN", StringComparison.Ordinal)
                ? X509Certificate2.CreateFromPem(text)
                : X509CertificateLoader.LoadCertificate(Convert.FromBase64String(text));
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            return null;
        }
    }
}
