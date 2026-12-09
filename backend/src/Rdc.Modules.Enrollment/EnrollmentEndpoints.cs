using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Crypto;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Modules.Enrollment;

internal static class EnrollmentModuleRegistration
{
    public static void Register(IServiceCollection s, IConfiguration config)
    {
        s.Configure<DeviceCaOptions>(config.GetSection("DeviceCa"));
        s.AddSingleton<DeviceCa>();
        s.AddScoped<IDeviceIdentityService, DeviceIdentityService>();
    }
}

internal static class EnrollmentEndpoints
{
    private static readonly string[] Enrollable = ["in_stock", "provisioning", "returned", "reimaging"];

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/devices/{id:guid}/enrollment-tokens", CreateToken)
            .Produces<EnrollmentTokenDto>(201).ProducesProblem(404).ProducesProblem(409)
            .RequirePermission(Permission.EnrollmentTokenCreate).WithTags("Enrollment")
            .WithSummary("Single-use enrollment token for the technician (shown once, valid 24 h). Earlier unused tokens are invalidated.");

        app.MapPost("/v1/devices/enroll", Enroll)
            .Produces<EnrollResponse>(201).ProducesProblem(400).ProducesProblem(401).ProducesProblem(409)
            .AgentEndpoint(enrollmentToken: true).WithTags("Agent");

        app.MapPost("/v1/agents/cert/renew", Renew)
            .Produces<EnrollResponse>().ProducesProblem(400)
            .AgentEndpoint().WithTags("Agent");
    }

    internal static string HashToken(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static async Task<IResult> CreateToken(Guid id, RdcDbContext db, IDeviceRegistry devices, IAuditLog audit, ActorContext actor,
        TimeProvider clock, CancellationToken ct)
    {
        var device = await devices.FindAsync(id, ct);
        if (device is null) return Problems.Of(404, "device_not_found");
        if (!Enrollable.Contains(device.LifecycleState))
            return Problems.Of(409, "device_not_enrollable", $"Device is {device.LifecycleState}.");

        var now = clock.GetUtcNow();
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var row = new EnrollmentToken { DeviceId = id, TokenHash = HashToken(token), CreatedBy = actor.UserId!.Value, CreatedAt = now, ExpiresAt = now.AddHours(24) };

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Set<EnrollmentToken>().Where(t => t.DeviceId == id && t.UsedAt == null && t.ExpiresAt > now)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.ExpiresAt, now), ct);
        db.Set<EnrollmentToken>().Add(row);
        await db.SaveChangesAsync(ct);
        await devices.TransitionAsync(id, ["in_stock", "returned", "reimaging"], "provisioning", ct);
        await audit.AppendAsync(new AuditEntry("enrollment_token.created", "device", id.ToString(),
            After: new JsonObject { ["token_id"] = row.Id.ToString(), ["expires_at"] = row.ExpiresAt }), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Created($"/v1/devices/{id}", new EnrollmentTokenDto(row.Id, id, token, row.ExpiresAt));
    }

    private static async Task<IResult> Enroll(EnrollRequest req, RdcDbContext db, IDeviceRegistry devices, DeviceCa ca, IKms kms,
        IAuditLog audit, IErpOutbound erp, ActorContext actor, IOptions<HeartbeatOptions> hb, TimeProvider clock, CancellationToken ct)
    {
        if (!TryKeyProtection(req.KeyProtection, out var protection))
            return Problems.Of(400, "invalid_key_protection", "key_protection must be tpm or software_dpapi.");
        var now = clock.GetUtcNow();
        var hash = HashToken(req.EnrollmentToken ?? "");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var token = await db.Set<EnrollmentToken>().FirstOrDefaultAsync(t => t.TokenHash == hash, ct);
        if (token is null) return Problems.Of(401, "enrollment_token_invalid");
        if (token.UsedAt is not null) return Problems.Of(409, "enrollment_token_used", "Generate a new token in the admin UI.");
        if (token.ExpiresAt <= now) return Problems.Of(401, "enrollment_token_expired", "Generate a new token in the admin UI.");

        // Single use, race-safe: only one request can flip used_at.
        var claimed = await db.Set<EnrollmentToken>().Where(t => t.Id == token.Id && t.UsedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.UsedAt, now), ct);
        if (claimed != 1) return Problems.Of(409, "enrollment_token_used");

        var device = (await devices.FindAsync(token.DeviceId, ct))!;
        actor.Type = ActorType.Agent;
        actor.Id = device.Id.ToString();

        if (!string.Equals(Normalise(req.SerialNumber), device.SerialNumber, StringComparison.Ordinal))
            return Problems.Of(409, "serial_conflict", "The BIOS serial does not match the serial registered for this asset.");
        if (!Enrollable.Contains(device.LifecycleState))
            return Problems.Of(409, "device_not_enrollable", $"Device is {device.LifecycleState}.");
        if (await db.Set<Enrollment>().AnyAsync(e => e.DeviceId == device.Id && e.Status == EnrollmentStatus.Active, ct))
            return Problems.Of(409, "asset_conflict", "This asset already has an active enrollment. Use the re-enroll flow.");

        X509Certificate2 cert;
        try { cert = ca.Issue(device.Id, req.CsrPem, now); }
        catch (CsrRejectedException e) { return Problems.Of(400, "csr_rejected", e.Message); }

        var enrollment = new Enrollment
        {
            DeviceId = device.Id, EnrollmentTokenId = token.Id, CertSerial = cert.SerialNumber, CertThumbprint = DeviceCa.Thumbprint(cert),
            CertNotAfter = cert.NotAfter.ToUniversalTime(), KeyProtection = protection, AgentVersion = Trunc(req.AgentVersion, 50),
            Status = EnrollmentStatus.Active, EnrolledBy = token.CreatedBy.ToString(), EnrolledAt = now,
        };
        db.Set<Enrollment>().Add(enrollment);
        await db.SaveChangesAsync(ct);
        await devices.SetCurrentEnrollmentAsync(device.Id, enrollment.Id, ct);
        await audit.AppendAsync(new AuditEntry("device.enrolled", "device", device.Id.ToString(), After: new JsonObject
        {
            ["enrollment_id"] = enrollment.Id.ToString(), ["cert_thumbprint"] = enrollment.CertThumbprint,
            ["cert_not_after"] = enrollment.CertNotAfter, ["key_protection"] = req.KeyProtection, ["agent_version"] = enrollment.AgentVersion,
            ["reported_manufacturer"] = Trunc(req.Manufacturer, 100), ["reported_model"] = Trunc(req.Model, 100),
        }), ct);
        await erp.EmitAsync("device.enrolled", device.Id, new JsonObject
        {
            ["asset_id"] = device.AssetId, ["enrolled_at"] = now, ["key_protection"] = req.KeyProtection, ["agent_version"] = enrollment.AgentVersion,
        }, ct);
        await tx.CommitAsync(ct);

        return TypedResults.Created($"/v1/devices/{device.Id}", await Response(device.Id, enrollment, cert, ca, kms, hb.Value, ct));
    }

    private static async Task<IResult> Renew(RenewCertificateRequest req, DeviceContext device, RdcDbContext db, DeviceCa ca, IKms kms,
        IDeviceRegistry devices, IAuditLog audit, IOptions<HeartbeatOptions> hb, TimeProvider clock, CancellationToken ct)
    {
        if (!TryKeyProtection(req.KeyProtection, out var protection))
            return Problems.Of(400, "invalid_key_protection");
        var id = device.Required;
        var now = clock.GetUtcNow();
        X509Certificate2 cert;
        try { cert = ca.Issue(id.DeviceId, req.CsrPem, now); }
        catch (CsrRejectedException e) { return Problems.Of(400, "csr_rejected", e.Message); }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var old = await db.Set<Enrollment>().FirstAsync(e => e.Id == id.EnrollmentId, ct);
        old.Status = EnrollmentStatus.Superseded;
        await db.SaveChangesAsync(ct); // before insert: one active enrollment per device
        var renewed = new Enrollment
        {
            DeviceId = id.DeviceId, EnrollmentTokenId = old.EnrollmentTokenId, CertSerial = cert.SerialNumber, CertThumbprint = DeviceCa.Thumbprint(cert),
            CertNotAfter = cert.NotAfter.ToUniversalTime(), KeyProtection = protection, AgentVersion = old.AgentVersion,
            Status = EnrollmentStatus.Active, EnrolledBy = $"renewal:{old.Id}", EnrolledAt = now,
        };
        db.Set<Enrollment>().Add(renewed);
        await db.SaveChangesAsync(ct);
        await devices.SetCurrentEnrollmentAsync(id.DeviceId, renewed.Id, ct);
        await audit.AppendAsync(new AuditEntry("device.cert_renewed", "device", id.DeviceId.ToString(),
            Before: new JsonObject { ["enrollment_id"] = old.Id.ToString(), ["cert_thumbprint"] = old.CertThumbprint },
            After: new JsonObject { ["enrollment_id"] = renewed.Id.ToString(), ["cert_thumbprint"] = renewed.CertThumbprint, ["key_protection"] = req.KeyProtection }), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(await Response(id.DeviceId, renewed, cert, ca, kms, hb.Value, ct));
    }

    private static async Task<EnrollResponse> Response(Guid deviceId, Enrollment e, X509Certificate2 cert, DeviceCa ca, IKms kms, HeartbeatOptions hb, CancellationToken ct)
    {
        var keys = (await kms.GetPublicKeysAsync(KeyPurpose.CommandSigning, ct))
            .Select(k => new SigningKeyDto(k.KeyId, k.Algorithm, k.PublicKeySpkiBase64, k.NotBefore, k.NotAfter)).ToList();
        return new EnrollResponse(deviceId, e.Id, cert.ExportCertificatePem(), ca.CertificatePem, e.CertNotAfter, keys,
            new HeartbeatConfigDto(hb.EffectiveIntervalSeconds, hb.JitterPercent));
    }

    internal static string Normalise(string? serial) => (serial ?? "").Trim().ToUpperInvariant();

    private static string Trunc(string? s, int max) => s is null ? "" : s.Length <= max ? s : s[..max];

    private static bool TryKeyProtection(string? value, out KeyProtection p)
    {
        p = value switch { "tpm" => KeyProtection.Tpm, "software_dpapi" => KeyProtection.SoftwareDpapi, _ => (KeyProtection)(-1) };
        return (int)p >= 0;
    }
}

internal sealed class DeviceIdentityService(RdcDbContext db, DeviceCa ca, TimeProvider clock) : IDeviceIdentityService
{
    public async Task<(DeviceIdentity? Identity, string? Reason)> ResolveAsync(X509Certificate2 cert, CancellationToken ct = default)
    {
        if (!ca.Validates(cert, clock.GetUtcNow(), out var chainProblem))
            return (null, $"chain_invalid:{chainProblem}");
        var thumb = DeviceCa.Thumbprint(cert);
        var e = await db.Set<Enrollment>().AsNoTracking().FirstOrDefaultAsync(x => x.CertThumbprint == thumb, ct);
        if (e is null) return (null, "unknown_certificate");
        if (e.Status != EnrollmentStatus.Active) return (null, $"enrollment_{Snake.ToSnake(e.Status.ToString())}");
        return (new DeviceIdentity(e.DeviceId, e.Id, thumb), null);
    }

    public async Task<IReadOnlyDictionary<Guid, EnrollmentSummary>> GetCurrentAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken ct = default)
    {
        var rows = await db.Set<Enrollment>().AsNoTracking()
            .Where(e => deviceIds.Contains(e.DeviceId) && e.Status == EnrollmentStatus.Active).ToListAsync(ct);
        return rows.ToDictionary(e => e.DeviceId, e => new EnrollmentSummary(e.Id, Snake.ToSnake(e.Status.ToString()),
            Snake.ToSnake(e.KeyProtection.ToString()), e.CertThumbprint, e.CertNotAfter, e.AgentVersion, e.EnrolledAt));
    }
}
