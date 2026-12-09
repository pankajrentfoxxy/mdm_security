using System.Buffers.Text;
using System.Formats.Asn1;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Crypto;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Modules.Identity;

/// <summary>
/// Built-in sign-in for vendors without an IdP (ADR-0017): email + password + mandatory TOTP. Tenant-owned, so it sits under RLS.
/// Passkeys (WebAuthn) are deferred to M4 (deviation logged in the M1 report).
/// </summary>
internal sealed class LocalCredential
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid UserId { get; set; }
    /// <summary>Lower-case. Unique per tenant.</summary>
    public required string Email { get; set; }
    public string? PasswordHash { get; set; }
    /// <summary>TOTP seed, AES-GCM wrapped by the tenant's KMS SecretWrap key. Never returned after setup.</summary>
    public byte[]? TotpSecretWrapped { get; set; }
    public bool TotpConfirmed { get; set; }
    /// <summary>Last accepted TOTP time step: a code is accepted once (no replay inside its 30 s window).</summary>
    public long LastTotpStep { get; set; }
    public string? SetupTokenHash { get; set; }
    public DateTimeOffset? SetupExpiresAt { get; set; }
    public int FailedAttempts { get; set; }
    public int Lockouts { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

internal sealed class LocalCredentialConfig : IEntityTypeConfiguration<LocalCredential>
{
    public void Configure(EntityTypeBuilder<LocalCredential> b)
    {
        b.ToTable("local_credentials");
        b.HasOne<User>().WithMany().HasForeignKey(x => x.UserId);
        b.HasIndex(x => x.UserId).IsUnique();
        b.HasIndex(x => x.Email).IsUnique();
        b.HasIndex(x => x.SetupTokenHash).IsUnique().HasFilter("setup_token_hash IS NOT NULL");
    }
}

/// <summary>PBKDF2-SHA256, 600 000 iterations (OWASP 2023), 16-byte salt. Format: pbkdf2-sha256$iter$salt$hash.</summary>
public static class PasswordHasher
{
    private const int Iterations = 600_000;

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string password, string stored)
    {
        var p = stored.Split('$');
        if (p.Length != 4 || p[0] != "pbkdf2-sha256" || !int.TryParse(p[1], CultureInfo.InvariantCulture, out var iter)) return false;
        var expected = Convert.FromBase64String(p[3]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(p[2]), iter, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}

/// <summary>RFC 6238 TOTP: HMAC-SHA1, 6 digits, 30 s steps (what every authenticator app supports).</summary>
public static class Totp
{
    public static long Step(DateTimeOffset t) => t.ToUnixTimeSeconds() / 30;

    public static string Code(byte[] secret, long step)
    {
        Span<byte> counter = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(counter, step);
#pragma warning disable CA5350 // RFC 6238 TOTP is defined over HMAC-SHA1 (authenticator apps); HMAC-SHA1 remains sound as a PRF.
        var h = HMACSHA1.HashData(secret, counter);
#pragma warning restore CA5350
        var o = h[^1] & 0x0f;
        var bin = ((h[o] & 0x7f) << 24) | (h[o + 1] << 16) | (h[o + 2] << 8) | h[o + 3];
        return (bin % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }

    /// <summary>The matched step within ±1 step of now and newer than <paramref name="lastUsed"/>, or null.</summary>
    public static long? Match(byte[] secret, string? code, DateTimeOffset now, long lastUsed)
    {
        if (code is not { Length: 6 } || !code.All(char.IsAsciiDigit)) return null;
        var s = Step(now);
        for (var d = -1; d <= 1; d++)
            if (s + d > lastUsed && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(secret, s + d)), Encoding.ASCII.GetBytes(code)))
                return s + d;
        return null;
    }

    public static string Base32(byte[] data)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var sb = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                sb.Append(alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }
        if (bits > 0) sb.Append(alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }
}

public sealed class BuiltInAuthOptions
{
    public string Issuer { get; set; } = "urn:device-secure:built-in";
    public string Audience { get; set; } = "rdc-api";
    public int TokenHours { get; set; } = 8;
}

/// <summary>Mints access tokens for built-in accounts: ES256, signed by the platform AuthTokenSigning key in the KMS.</summary>
public sealed class BuiltInTokens(IKms kms, Microsoft.Extensions.Options.IOptions<BuiltInAuthOptions> options, TimeProvider clock)
{
    public static readonly KeyRef Key = new(KeyPurpose.AuthTokenSigning);

    public async Task<(string Token, DateTimeOffset ExpiresAt)> MintAsync(Guid tenantId, Guid userId, string email, string name, CancellationToken ct = default)
    {
        var o = options.Value;
        var now = clock.GetUtcNow();
        var exp = now.AddHours(o.TokenHours);
        var header = new JsonObject { ["alg"] = "ES256", ["typ"] = "JWT", ["kid"] = kms.KeyId(Key) };
        var payload = new JsonObject
        {
            ["iss"] = o.Issuer, ["aud"] = o.Audience, ["sub"] = $"local:{userId}", ["tid"] = tenantId.ToString(),
            ["email"] = email, ["name"] = name, ["amr"] = new JsonArray("pwd", "otp", "mfa"),
            ["auth_time"] = now.ToUnixTimeSeconds(), ["iat"] = now.ToUnixTimeSeconds(), ["nbf"] = now.ToUnixTimeSeconds() - 5,
            ["exp"] = exp.ToUnixTimeSeconds(), ["jti"] = Guid.CreateVersion7().ToString(),
        };
        var signingInput = $"{B64(header.ToJsonString())}.{B64(payload.ToJsonString())}";
        var der = await kms.SignAsync(Key, Encoding.ASCII.GetBytes(signingInput), ct);
        return ($"{signingInput}.{Base64Url.EncodeToString(DerToP1363(der))}", exp);
    }

    private static string B64(string json) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json));

    /// <summary>KMS returns DER (r, s); JWS ES256 needs the fixed 64-byte r‖s form.</summary>
    internal static byte[] DerToP1363(byte[] der)
    {
        var seq = new AsnReader(der, AsnEncodingRules.DER).ReadSequence();
        var r = seq.ReadIntegerBytes().ToArray().SkipWhile(b => b == 0).ToArray();
        var s = seq.ReadIntegerBytes().ToArray().SkipWhile(b => b == 0).ToArray();
        var outp = new byte[64];
        r.CopyTo(outp, 32 - r.Length);
        s.CopyTo(outp, 64 - s.Length);
        return outp;
    }
}

internal static class BuiltInEndpoints
{
    private static readonly TimeSpan SetupLifetime = TimeSpan.FromHours(72);

    public static void Map(IEndpointRouteBuilder app)
    {
        var a = app.MapGroup("/v1/auth").WithTags("Auth");
        a.MapPost("/login", Login).Produces<LoginResponse>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(429).PublicEndpoint()
            .WithSummary("Built-in account sign-in: email + password + TOTP code. Returns an 8-hour access token. Signing in again is the step-up.");
        a.MapPost("/setup", Setup).Produces<SetupResponse>().ProducesProblem(400).ProducesProblem(401).PublicEndpoint()
            .WithSummary("First sign-in with the one-time setup token: set the password and get the TOTP secret (shown once).");
        a.MapPost("/setup/verify", VerifySetup).Produces(204).ProducesProblem(400).ProducesProblem(401).PublicEndpoint()
            .WithSummary("Confirms the authenticator app with one code. Sign-in works only after this.");

        app.MapPost("/v1/users", CreateUser).Produces<CreatedUserDto>(201).ProducesProblem(400).ProducesProblem(409)
            .RequirePermission(Permission.RolesManage).RequireStepUp().WithTags("Identity")
            .WithSummary("Invites a built-in account. The setup token is shown once; hand it to the person out of band.");
    }

    internal static string NewTenantToken(Guid tenantId) => Base64Url.EncodeToString([.. tenantId.ToByteArray(), .. RandomNumberGenerator.GetBytes(32)]);

    internal static Guid? TokenTenant(string? token)
    {
        if (token is not { Length: > 0 and < 100 }) return null;
        try
        {
            var raw = Base64Url.DecodeFromChars(token);
            return raw.Length == 48 ? new Guid(raw.AsSpan(0, 16)) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    internal static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string? WeakPassword(string? p) =>
        p is null || p.Length < 12 ? "At least 12 characters." : p.Length > 200 ? "At most 200 characters." : null;

    /// <summary>
    /// Creates a built-in user in the current tenant with a setup token. Also used by the platform (tenant owner invite) and the CLI
    /// bootstrap. Caller owns the transaction and audit.
    /// </summary>
    internal static async Task<(User User, string SetupToken)?> InviteAsync(RdcDbContext db, Guid tenantId, string email, string displayName, TimeProvider clock,
        CancellationToken ct)
    {
        var e = email.Trim().ToLowerInvariant();
        if (await db.Set<LocalCredential>().AnyAsync(c => c.Email == e, ct)) return null;
        var token = NewTenantToken(tenantId);
        var user = new User { IdpSubject = "local:pending", Email = e, DisplayName = displayName.Trim() };
        user.IdpSubject = $"local:{user.Id}";
        db.Set<User>().Add(user);
        db.Set<LocalCredential>().Add(new LocalCredential
        {
            UserId = user.Id, Email = e, SetupTokenHash = Hash(token), SetupExpiresAt = clock.GetUtcNow() + SetupLifetime,
        });
        await db.SaveChangesAsync(ct);
        return (user, token);
    }

    private static async Task<IResult> CreateUser(CreateUserRequest req, RdcDbContext db, TenantContext tenant, IAuditLog audit, TimeProvider clock, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Email) || !req.Email.Contains('@') || req.Email.Length > 200) return Problems.Of(400, "invalid_email");
        if (string.IsNullOrWhiteSpace(req.DisplayName) || req.DisplayName.Length > 100) return Problems.Of(400, "invalid_name");
        if (string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Trim().Length < 10) return Problems.Of(400, "reason_required");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var created = await InviteAsync(db, tenant.Required, req.Email, req.DisplayName, clock, ct);
        if (created is not { } c) return Problems.Of(409, "email_in_use", "A built-in account with this email already exists in this organisation.");
        await audit.AppendAsync(new AuditEntry("user.invited", "user", c.User.Id.ToString(),
            After: new JsonObject { ["email"] = c.User.Email, ["kind"] = "built_in" }, Reason: req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Created($"/v1/users/{c.User.Id}", new CreatedUserDto(c.User.Id, c.User.Email, c.User.DisplayName, c.SetupToken,
            clock.GetUtcNow() + SetupLifetime));
    }

    private static async Task<(LocalCredential? Cred, IResult? Error)> FindSetupAsync(string? token, RdcDbContext db, TenantContext tenant, ITenants tenants,
        TimeProvider clock, CancellationToken ct)
    {
        if (TokenTenant(token) is not { } tid || await tenants.GetAsync(tid, ct) is not { } t || !t.IsActive)
            return (null, Problems.Of(401, "setup_token_invalid"));
        tenant.Set(tid);
        var h = Hash(token!);
        var c = await db.Set<LocalCredential>().FirstOrDefaultAsync(x => x.SetupTokenHash == h, ct);
        if (c is null || c.SetupExpiresAt <= clock.GetUtcNow()) return (null, Problems.Of(401, "setup_token_invalid", "Ask your admin for a new invitation."));
        return (c, null);
    }

    private static async Task<IResult> Setup(SetupRequest req, RdcDbContext db, TenantContext tenant, ITenants tenants, IKms kms, TimeProvider clock,
        CancellationToken ct)
    {
        if (WeakPassword(req.Password) is { } why) return Problems.Of(400, "weak_password", why);
        var (c, error) = await FindSetupAsync(req.SetupToken, db, tenant, tenants, clock, ct);
        if (c is null) return error!;
        var secret = RandomNumberGenerator.GetBytes(20);
        c.PasswordHash = PasswordHasher.Hash(req.Password);
        c.TotpSecretWrapped = await kms.EncryptAsync(KeyRef.Tenant(KeyPurpose.SecretWrap, tenant.Required), secret, ct);
        c.TotpConfirmed = false;
        await db.SaveChangesAsync(ct);
        var t = (await tenants.GetAsync(tenant.Required, ct))!;
        var b32 = Totp.Base32(secret);
        var label = Uri.EscapeDataString($"Devisafe Everywhere ({t.Slug}):{c.Email}");
        return TypedResults.Ok(new SetupResponse($"otpauth://totp/{label}?secret={b32}&issuer=Device%20Secure&algorithm=SHA1&digits=6&period=30", b32));
    }

    private static async Task<IResult> VerifySetup(SetupVerifyRequest req, RdcDbContext db, TenantContext tenant, ITenants tenants, IKms kms, IAuditLog audit,
        ActorContext actor, TimeProvider clock, CancellationToken ct)
    {
        var (c, error) = await FindSetupAsync(req.SetupToken, db, tenant, tenants, clock, ct);
        if (c is null) return error!;
        if (c.TotpSecretWrapped is null || c.PasswordHash is null) return Problems.Of(400, "setup_incomplete", "Set the password first.");
        var secret = await kms.DecryptAsync(KeyRef.Tenant(KeyPurpose.SecretWrap, tenant.Required), c.TotpSecretWrapped, ct);
        var now = clock.GetUtcNow();
        if (Totp.Match(secret, req.Code, now, c.LastTotpStep) is not { } step) return Problems.Of(400, "invalid_code", "The code did not match. Check the phone's clock.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        c.TotpConfirmed = true;
        c.LastTotpStep = step;
        c.SetupTokenHash = null;
        c.SetupExpiresAt = null;
        await db.SaveChangesAsync(ct);
        actor.Type = ActorType.User;
        actor.Id = c.UserId.ToString();
        actor.UserId = c.UserId;
        await audit.AppendAsync(new AuditEntry("user.credentials_set", "user", c.UserId.ToString(), After: new JsonObject { ["mfa"] = "totp" }), ct);
        await tx.CommitAsync(ct);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> Login(LoginRequest req, RdcDbContext db, TenantContext tenant, ITenants tenants, IKms kms, BuiltInTokens tokens,
        IAuditLog audit, ActorContext actor, TimeProvider clock, CancellationToken ct)
    {
        // The organisation slug only says where to look the account up (like an IdP's issuer); the tenant in the token is the account's own.
        if (string.IsNullOrWhiteSpace(req.Organisation) || await tenants.FindBySlugAsync(req.Organisation, ct) is not { } t)
            return Problems.Of(401, "invalid_credentials", "Organisation, email, password or code is wrong.");
        tenant.Set(t.Id);
        var now = clock.GetUtcNow();
        var email = (req.Email ?? "").Trim().ToLowerInvariant();
        var c = await db.Set<LocalCredential>().FirstOrDefaultAsync(x => x.Email == email, ct);
        if (c is null || c.PasswordHash is null || !c.TotpConfirmed)
        {
            PasswordHasher.Verify(req.Password ?? "", DummyHash); // same work whether or not the account exists
            return Problems.Of(401, "invalid_credentials", "Organisation, email, password or code is wrong.");
        }
        if (c.LockedUntil > now)
            return Problems.Of(429, "login_locked", $"Too many failed attempts. Try again after {c.LockedUntil:HH:mm} UTC.");

        var secret = await kms.DecryptAsync(KeyRef.Tenant(KeyPurpose.SecretWrap, t.Id), c.TotpSecretWrapped!, ct);
        var step = PasswordHasher.Verify(req.Password ?? "", c.PasswordHash) ? Totp.Match(secret, req.Code, now, c.LastTotpStep) : null;
        var user = await db.Set<User>().AsNoTracking().FirstAsync(u => u.Id == c.UserId, ct);
        actor.Type = ActorType.User;
        actor.Id = user.Id.ToString();
        actor.UserId = user.Id;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (step is null || user.Status == UserStatus.Disabled || !t.IsActive)
        {
            c.FailedAttempts++;
            if (c.FailedAttempts >= 5)
            {
                // 5 failures → 15 min, doubling up to 24 h (same back-off as unlock codes).
                c.LockedUntil = now + TimeSpan.FromMinutes(Math.Min(15 * Math.Pow(2, c.Lockouts), 24 * 60));
                c.Lockouts++;
                c.FailedAttempts = 0;
            }
            await db.SaveChangesAsync(ct);
            await audit.AppendAsync(new AuditEntry("auth.login_failed", "user", user.Id.ToString(),
                After: new JsonObject { ["locked_until"] = c.LockedUntil, ["kind"] = "built_in" }), ct);
            await tx.CommitAsync(ct);
            return user.Status == UserStatus.Disabled ? Problems.Of(403, "user_disabled")
                : !t.IsActive ? Problems.Of(403, "tenant_suspended", "This organisation is suspended.")
                : Problems.Of(401, "invalid_credentials", "Organisation, email, password or code is wrong.");
        }
        c.FailedAttempts = 0;
        c.Lockouts = 0;
        c.LockedUntil = null;
        c.LastTotpStep = step.Value;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct); // auth.login itself is audited on the first request carrying the new auth_time (IdentityService)
        var (token, exp) = await tokens.MintAsync(t.Id, user.Id, user.Email, user.DisplayName, ct);
        return TypedResults.Ok(new LoginResponse(token, exp, t.Slug, t.DisplayName));
    }

    private static readonly string DummyHash = PasswordHasher.Hash(Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)));
}

internal static class BuiltInRegistration
{
    public static void Register(IServiceCollection s, IConfiguration config)
    {
        s.Configure<BuiltInAuthOptions>(config.GetSection("Auth:BuiltIn"));
        s.AddSingleton<BuiltInTokens>();
    }
}

/// <summary>Command-line bootstrap of a tenant's first owner (the operator's first Platform Owner too). No secret goes to a log.</summary>
public static class IdentityCli
{
    public static async Task<string> CreateOwnerAsync(IServiceProvider services, string tenantSlug, string email, string displayName)
    {
        await using var scope = services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var t = await sp.GetRequiredService<ITenants>().FindBySlugAsync(tenantSlug) ?? throw new ArgumentException($"No tenant '{tenantSlug}'.");
        sp.GetRequiredService<TenantContext>().Set(t.Id);
        var actor = sp.GetRequiredService<ActorContext>();
        actor.Type = ActorType.System;
        actor.Id = "cli:create-owner";
        var db = sp.GetRequiredService<RdcDbContext>();
        await sp.GetRequiredService<IKms>().EnsureTenantKeysAsync(t.Id);
        await using var tx = await db.Database.BeginTransactionAsync();
        var created = await BuiltInEndpoints.InviteAsync(db, t.Id, email, displayName, sp.GetRequiredService<TimeProvider>(), default)
                      ?? throw new InvalidOperationException("A built-in account with this email already exists in that tenant.");
        var role = t.IsPlatform ? Role.PlatformOwner : Role.TenantOwner;
        db.Set<RoleAssignment>().Add(new RoleAssignment { UserId = created.User.Id, Role = role, GrantedBy = Guid.Empty, Reason = "bootstrap from command line" });
        await db.SaveChangesAsync();
        await sp.GetRequiredService<IAuditLog>().AppendAsync(new AuditEntry("role.bootstrap_granted", "user", created.User.Id.ToString(),
            After: new JsonObject { ["role"] = Snake.ToSnake(role.ToString()), ["email"] = created.User.Email }, Reason: "bootstrap from command line"));
        await tx.CommitAsync();
        return created.SetupToken;
    }
}
