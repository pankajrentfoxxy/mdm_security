using System.Collections.Concurrent;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Extensions.Options;
using Rdc.Modules.Identity;
using Rdc.Platform;
using Rdc.Platform.Crypto;
using Rdc.Platform.Db;

namespace Rdc.Api.Auth;

/// <summary>
/// ADR-0017. Three kinds of bearer token, picked by their (unverified) issuer and then fully validated by that kind's scheme:
/// built-in accounts (our ES256 tokens, tenant in "tid"), the static IdP (Auth:Authority, one configured tenant) and per-tenant
/// SSO issuers registered in identity_providers. The tenant is then derived from the *validated* issuer, never from a request field.
/// </summary>
public static class TokenSchemes
{
    public const string Selector = "rdc", BuiltIn = "builtin", Static = JwtBearerDefaults.AuthenticationScheme, TenantSso = "tenant-sso";
    private const string SsoItem = "rdc.sso";

    public static string? PeekIssuer(string? authorization)
    {
        if (authorization is null || !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
        try { return new JsonWebToken(authorization[7..].Trim()).Issuer; }
        catch (ArgumentException) { return null; }
    }

    public static void Add(IServiceCollection s, AdminAuthOptions auth, IConfiguration config)
    {
        var builtInIssuer = config["Auth:BuiltIn:Issuer"] ?? new BuiltInAuthOptions().Issuer;
        var staticIssuer = string.IsNullOrEmpty(auth.Issuer) ? auth.Authority : auth.Issuer;
        s.AddSingleton<OidcConfigCache>();

        s.AddAuthentication(Selector)
            .AddPolicyScheme(Selector, "Bearer (by issuer)", o => o.ForwardDefaultSelector = ctx =>
            {
                var iss = PeekIssuer(ctx.Request.Headers.Authorization);
                return iss == builtInIssuer ? BuiltIn : iss is null || iss == staticIssuer || string.IsNullOrEmpty(iss) ? Static : TenantSso;
            })
            .AddJwtBearer(Static, o =>
            {
                o.Authority = string.IsNullOrEmpty(auth.Authority) ? null : auth.Authority;
                o.Audience = auth.Audience;
                o.RequireHttpsMetadata = auth.RequireHttpsMetadata;
                o.MapInboundClaims = false;
                o.TokenValidationParameters.ValidateLifetime = true;
                o.TokenValidationParameters.ClockSkew = TimeSpan.FromMinutes(1);
            })
            .AddJwtBearer(BuiltIn, o =>
            {
                o.MapInboundClaims = false;
                o.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = builtInIssuer,
                    ValidAudience = config["Auth:BuiltIn:Audience"] ?? new BuiltInAuthOptions().Audience,
                    ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
                    ClockSkew = TimeSpan.FromMinutes(1),
                };
            })
            .AddJwtBearer(TenantSso, o =>
            {
                o.MapInboundClaims = false;
                o.Events = new JwtBearerEvents
                {
                    // Look the issuer up (tenant + audience) and fetch its signing keys before validation runs.
                    OnMessageReceived = async ctx =>
                    {
                        var iss = PeekIssuer(ctx.Request.Headers.Authorization);
                        var tenants = ctx.HttpContext.RequestServices.GetRequiredService<ITenants>();
                        if (iss is null || await tenants.IssuerAsync(iss, ctx.HttpContext.RequestAborted) is not { } known)
                        {
                            ctx.Fail("unknown issuer");
                            return;
                        }
                        var cfg = await ctx.HttpContext.RequestServices.GetRequiredService<OidcConfigCache>().GetAsync(iss, ctx.HttpContext.RequestAborted);
                        ctx.HttpContext.Items[SsoItem] = (iss, known, cfg);
                    },
                };
            });

        // Keys for built-in tokens come from the KMS; SSO parameters from the per-request lookup above.
        s.AddOptions<JwtBearerOptions>(BuiltIn).Configure<IKms>((o, kms) =>
            o.TokenValidationParameters.IssuerSigningKeyResolver = (_, _, _, _) => kms.GetPublicKeysAsync(BuiltInTokens.Key).GetAwaiter().GetResult()
                .Select(k =>
                {
                    var ec = System.Security.Cryptography.ECDsa.Create();
                    ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(k.PublicKeySpkiBase64), out _);
                    return (SecurityKey)new ECDsaSecurityKey(ec) { KeyId = k.KeyId };
                }));
        s.AddOptions<JwtBearerOptions>(TenantSso).Configure<IHttpContextAccessor>((o, http) =>
        {
            (string Issuer, TenantIssuer Known, OpenIdConnectConfiguration Config)? Sso() =>
                http.HttpContext?.Items[SsoItem] as (string, TenantIssuer, OpenIdConnectConfiguration)?;
            o.TokenValidationParameters = new TokenValidationParameters
            {
                IssuerValidator = (iss, _, _) => Sso() is { } x && x.Issuer == iss ? iss : throw new SecurityTokenInvalidIssuerException("unknown issuer"),
                AudienceValidator = (aud, _, _) => Sso() is { } x && aud.Contains(x.Known.Audience),
                IssuerSigningKeyResolver = (_, _, _, _) => Sso()?.Config.SigningKeys ?? [],
                ClockSkew = TimeSpan.FromMinutes(1),
            };
        });
        s.AddHttpContextAccessor();
    }
}

/// <summary>OIDC discovery per tenant issuer, cached (keys refresh on the library's schedule). Tests swap <see cref="Factory"/>.</summary>
public sealed class OidcConfigCache
{
    private readonly ConcurrentDictionary<string, IConfigurationManager<OpenIdConnectConfiguration>> _managers = new();

    public Func<string, IConfigurationManager<OpenIdConnectConfiguration>> Factory { get; set; } = issuer =>
        new ConfigurationManager<OpenIdConnectConfiguration>(issuer.TrimEnd('/') + "/.well-known/openid-configuration",
            new OpenIdConnectConfigurationRetriever(), new HttpDocumentRetriever { RequireHttps = true });

    public Task<OpenIdConnectConfiguration> GetAsync(string issuer, CancellationToken ct) => _managers.GetOrAdd(issuer, Factory).GetConfigurationAsync(ct);
}
