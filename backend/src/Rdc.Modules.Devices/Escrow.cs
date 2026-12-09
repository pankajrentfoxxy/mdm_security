using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Crypto;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Modules.Devices;

/// <summary>
/// Persistence-layer secrets (ADR-0022): BitLocker recovery passwords reported by the agent and BIOS supervisor passwords generated for
/// the OEM tool at provisioning. AES-GCM wrapped by the tenant's KMS SecretWrap key; only metadata is listed, a reveal needs step-up and
/// a reason and is audited. Vendor-owned devices only (every enrolled device is, by the enrollment rules).
/// </summary>
internal sealed class EscrowedSecret
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid DeviceId { get; set; }
    /// <summary>bitlocker_recovery | bios_supervisor</summary>
    public required string Kind { get; set; }
    /// <summary>bitlocker: "C:|{protector id}"; bios: the OEM (dell, hp, lenovo). Unique among non-superseded rows.</summary>
    public required string Ref { get; set; }
    public required byte[] Wrapped { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>Null when the agent reported it.</summary>
    public Guid? CreatedBy { get; set; }
    public DateTimeOffset? SupersededAt { get; set; }
}

internal sealed class EscrowedSecretConfig : IEntityTypeConfiguration<EscrowedSecret>
{
    public void Configure(EntityTypeBuilder<EscrowedSecret> b)
    {
        b.ToTable("escrowed_secrets", t => t.HasCheckConstraint("ck_escrowed_secrets_kind", "kind IN ('bitlocker_recovery','bios_supervisor')"));
        // One live secret per BitLocker protector; BIOS passwords are superseded, never overwritten.
        b.HasIndex(x => new { x.DeviceId, x.Kind, x.Ref }).IsUnique().HasFilter("superseded_at IS NULL");
    }
}

internal static partial class EscrowEndpoints
{
    private static readonly HashSet<string> Oems = ["dell", "hp", "lenovo"];

    [GeneratedRegex(@"^\d{6}(-\d{6}){7}$")]
    private static partial Regex RecoveryPassword();

    [GeneratedRegex(@"^[A-Z]:$")]
    private static partial Regex Volume();

    [GeneratedRegex(@"^\{[0-9A-Fa-f-]{36}\}$")]
    private static partial Regex ProtectorId();

    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/v1/devices/{id:guid}/escrow").WithTags("Devices");
        g.MapGet("", List).Produces<List<EscrowedSecretDto>>().ProducesProblem(404).RequirePermission(Permission.DeviceRead)
            .WithSummary("What is escrowed for this device (no secret values).");
        g.MapPost("/{secretId:guid}/reveal", Reveal).Produces<RevealedSecretDto>().ProducesProblem(400).ProducesProblem(404)
            .RequirePermission(Permission.SecretEscrowRead).RequireStepUp().WithSummary("Reveal one escrowed secret. Step-up, reason, audited.");
        g.MapPost("/bios-password", NewBiosPassword).Produces<RevealedSecretDto>(201).ProducesProblem(400).ProducesProblem(404)
            .RequirePermission(Permission.SecretEscrowRead).RequireStepUp()
            .WithSummary("Generate and escrow a BIOS supervisor password to set with the OEM tool (docs/runbooks/bios-password.md). Shown once here.");
        app.MapPost("/v1/agents/escrow/bitlocker", FromAgent).WithTags("Agent").Produces(204).ProducesProblem(400).AgentEndpoint()
            .WithSummary("The agent's BitLocker numerical recovery password for one volume protector. Stored wrapped; never returned to agents.");
    }

    private static EscrowedSecretDto Dto(EscrowedSecret s) => new(s.Id, s.Kind, s.Ref, s.CreatedAt, s.CreatedBy, s.SupersededAt);

    private static async Task<IResult> List(Guid id, RdcDbContext db, CancellationToken ct)
    {
        if (!await db.Set<Device>().AnyAsync(d => d.Id == id, ct)) return Problems.Of(404, "device_not_found");
        return TypedResults.Ok((await db.Set<EscrowedSecret>().AsNoTracking().Where(s => s.DeviceId == id).OrderByDescending(s => s.CreatedAt).ToListAsync(ct))
            .Select(Dto).ToList());
    }

    private static async Task<IResult> Reveal(Guid id, Guid secretId, RevealSecretRequest req, RdcDbContext db, IKms kms, IAuditLog audit, TenantContext tenant,
        CancellationToken ct)
    {
        if ((req.Reason?.Trim().Length ?? 0) < 10) return Problems.Of(400, "reason_required", "Give a reason of at least 10 characters.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var s = await db.Set<EscrowedSecret>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == secretId && x.DeviceId == id, ct);
        if (s is null) return Problems.Of(404, "secret_not_found");
        var value = Encoding.UTF8.GetString(await kms.DecryptAsync(KeyRef.Tenant(KeyPurpose.SecretWrap, tenant.Required), s.Wrapped, ct));
        await audit.AppendAsync(new AuditEntry("escrow.revealed", "device", id.ToString(),
            After: new JsonObject { ["secret_id"] = s.Id.ToString(), ["kind"] = s.Kind, ["ref"] = s.Ref }, Reason: req.Reason!.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(new RevealedSecretDto(Dto(s), value));
    }

    private static async Task<IResult> NewBiosPassword(Guid id, NewBiosPasswordRequest req, RdcDbContext db, IKms kms, IAuditLog audit, ActorContext actor,
        TenantContext tenant, TimeProvider clock, CancellationToken ct)
    {
        if ((req.Reason?.Trim().Length ?? 0) < 10) return Problems.Of(400, "reason_required", "Give a reason of at least 10 characters.");
        var oem = req.Oem?.Trim().ToLowerInvariant() ?? "";
        if (!Oems.Contains(oem)) return Problems.Of(400, "invalid_oem", "oem: dell|hp|lenovo.");
        // 16 characters, letters and digits without look-alikes: inside every OEM tool's length and character limits.
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789";
        var password = RandomNumberGenerator.GetString(alphabet, 16);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await db.Set<Device>().AnyAsync(d => d.Id == id, ct)) return Problems.Of(404, "device_not_found");
        var now = clock.GetUtcNow();
        await db.Set<EscrowedSecret>().Where(s => s.DeviceId == id && s.Kind == "bios_supervisor" && s.SupersededAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.SupersededAt, now), ct);
        var row = new EscrowedSecret
        {
            DeviceId = id, Kind = "bios_supervisor", Ref = oem, CreatedAt = now, CreatedBy = actor.UserId,
            Wrapped = await kms.EncryptAsync(KeyRef.Tenant(KeyPurpose.SecretWrap, tenant.Required), Encoding.UTF8.GetBytes(password), ct),
        };
        db.Set<EscrowedSecret>().Add(row);
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("escrow.bios_password_generated", "device", id.ToString(),
            After: new JsonObject { ["secret_id"] = row.Id.ToString(), ["oem"] = oem }, Reason: req.Reason!.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Created($"/v1/devices/{id}/escrow", new RevealedSecretDto(Dto(row), password));
    }

    private static async Task<IResult> FromAgent(BitLockerEscrowRequest req, DeviceContext device, RdcDbContext db, IKms kms, IAuditLog audit, TenantContext tenant,
        TimeProvider clock, CancellationToken ct)
    {
        if (req.Volume is null || !Volume().IsMatch(req.Volume) || req.ProtectorId is null || !ProtectorId().IsMatch(req.ProtectorId)
            || req.RecoveryPassword is null || !RecoveryPassword().IsMatch(req.RecoveryPassword))
            return Problems.Of(400, "invalid_escrow", "volume \"C:\", protector_id \"{guid}\", recovery_password 8 groups of 6 digits.");
        var deviceId = device.Required.DeviceId;
        var reference = $"{req.Volume}|{req.ProtectorId.ToUpperInvariant()}";
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.Set<EscrowedSecret>().AnyAsync(s => s.DeviceId == deviceId && s.Kind == "bitlocker_recovery" && s.Ref == reference, ct))
            return TypedResults.NoContent();
        var now = clock.GetUtcNow();
        await db.Set<EscrowedSecret>().Where(s => s.DeviceId == deviceId && s.Kind == "bitlocker_recovery" && s.Ref.StartsWith(req.Volume + "|") && s.SupersededAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.SupersededAt, now), ct);
        db.Set<EscrowedSecret>().Add(new EscrowedSecret
        {
            DeviceId = deviceId, Kind = "bitlocker_recovery", Ref = reference, CreatedAt = now,
            Wrapped = await kms.EncryptAsync(KeyRef.Tenant(KeyPurpose.SecretWrap, tenant.Required), Encoding.UTF8.GetBytes(req.RecoveryPassword), ct),
        });
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("escrow.bitlocker_stored", "device", deviceId.ToString(), After: new JsonObject { ["ref"] = reference }), ct);
        await tx.CommitAsync(ct);
        return TypedResults.NoContent();
    }
}
