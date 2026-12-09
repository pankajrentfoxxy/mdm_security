using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Crypto;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;
using Rdc.Platform.Storage;

namespace Rdc.Modules.Devices;

/// <summary>
/// Signed agent updates (ADR-0019). A release is a platform row: the MSI sits in object storage, and its manifest (version, sha256, size)
/// is signed once by the platform UpdateSigning key. Agents trust only the keys they received at enrollment, verify the manifest and
/// the package hash, install, health-check and roll back on their own. Rings: canary → pilot → broad.
/// </summary>
internal sealed class AgentRelease : IPlatformEntity
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Version { get; set; }
    public required string Sha256 { get; set; }
    public long SizeBytes { get; set; }
    public required string ObjectKey { get; set; }
    /// <summary>canary | pilot | broad: how far it has been promoted.</summary>
    public string Ring { get; set; } = "canary";
    /// <summary>active | paused | killed.</summary>
    public string Status { get; set; } = "active";
    /// <summary>Signed JSON manifest, served verbatim.</summary>
    public required string Manifest { get; set; }
    /// <summary>Set on kill: a signed manifest that lets devices on this version go back to the previous good one.</summary>
    public string? RollbackManifest { get; set; }
    public int FailureCount { get; set; }
    public string? Notes { get; set; }
    public Guid CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

internal sealed class AgentReleaseConfig : IEntityTypeConfiguration<AgentRelease>
{
    public void Configure(EntityTypeBuilder<AgentRelease> b)
    {
        b.ToTable("agent_releases", t =>
        {
            t.HasCheckConstraint("ck_agent_releases_ring", "ring IN ('canary','pilot','broad')");
            t.HasCheckConstraint("ck_agent_releases_status", "status IN ('active','paused','killed')");
        });
        b.HasIndex(x => x.Version).IsUnique();
        b.Property(x => x.Manifest).HasColumnType("jsonb");
        b.Property(x => x.RollbackManifest).HasColumnType("jsonb");
    }
}

/// <summary>Pure offer logic, unit tested.</summary>
internal static class UpdatePlanner
{
    public static readonly string[] Rings = ["canary", "pilot", "broad"];
    /// <summary>Distinct failure reports after which a release pauses itself.</summary>
    public const int AutoPauseFailures = 3;

    public static int RingIndex(string ring) => Array.IndexOf(Rings, ring);

    public static bool TryVersion(string? s, out Version v) => Version.TryParse(s, out v!) && v.Major >= 0;

    public enum OfferKind { Upgrade, Rollback }

    /// <summary>
    /// What to offer a device. Pinned: exactly that version (if it is not killed). Running a killed version: its rollback manifest.
    /// Otherwise the newest active release promoted at least to the device's ring and newer than what it runs.
    /// </summary>
    public static (AgentRelease Release, OfferKind Kind)? Pick(IReadOnlyList<AgentRelease> releases, string deviceRing, string? pin, string currentVersion)
    {
        if (!TryVersion(currentVersion, out var current)) return null;
        var running = releases.FirstOrDefault(r => r.Version == currentVersion);
        if (running is { Status: "killed", RollbackManifest: not null }) return (running, OfferKind.Rollback);
        if (pin is not null)
        {
            var pinned = releases.FirstOrDefault(r => r.Version == pin && r.Status != "killed");
            return pinned is not null && pinned.Version != currentVersion && TryVersion(pinned.Version, out var pv) && pv > current
                ? (pinned, OfferKind.Upgrade) : null;
        }
        var ring = Math.Max(0, RingIndex(deviceRing));
        var best = releases.Where(r => r.Status == "active" && RingIndex(r.Ring) >= ring && TryVersion(r.Version, out var v) && v > current)
            .MaxBy(r => Version.Parse(r.Version));
        return best is null ? null : (best, OfferKind.Upgrade);
    }
}

internal static class UpdateEndpoints
{
    private const long MaxPackageBytes = 256L * 1024 * 1024;

    public static void Map(IEndpointRouteBuilder app)
    {
        var p = app.MapGroup("/v1/platform/agent-releases").WithTags("Platform");
        p.MapGet("", List).Produces<List<AgentReleaseDto>>().RequirePermission(Permission.PlatformReleasesManage);
        p.MapPost("", Upload).Produces<AgentReleaseDto>(201).ProducesProblem(400).ProducesProblem(409)
            .RequirePermission(Permission.PlatformReleasesManage).RequireStepUp()
            .WithMetadata(new RequestSizeLimitAttribute(MaxPackageBytes))
            .WithSummary("Upload an agent MSI (application/octet-stream, ?version=). Signs its manifest and starts it in the canary ring.");
        p.MapPost("/{id:guid}/promote", Promote).Produces<AgentReleaseDto>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(409)
            .RequirePermission(Permission.PlatformReleasesManage).RequireStepUp();
        p.MapPost("/{id:guid}/pause", (Guid id, ReleaseActionRequest req, RdcDbContext db, IAuditLog a, CancellationToken ct) => SetStatus(id, "paused", req, db, a, ct))
            .Produces<AgentReleaseDto>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(409).RequirePermission(Permission.PlatformReleasesManage);
        p.MapPost("/{id:guid}/resume", (Guid id, ReleaseActionRequest req, RdcDbContext db, IAuditLog a, CancellationToken ct) => SetStatus(id, "active", req, db, a, ct))
            .Produces<AgentReleaseDto>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(409).RequirePermission(Permission.PlatformReleasesManage).RequireStepUp();
        p.MapPost("/{id:guid}/kill", Kill).Produces<AgentReleaseDto>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(409)
            .RequirePermission(Permission.PlatformReleasesManage).RequireStepUp()
            .WithSummary("Withdraw a release for good. Devices that already run it are offered the previous good release (signed rollback).");
        p.MapPost("/halt", Halt).Produces<HaltResultDto>().ProducesProblem(400).RequirePermission(Permission.PlatformReleasesManage)
            .WithSummary("Fleet kill switch: pauses every active release. Nothing is offered until a release is resumed.");

        app.MapPut("/v1/devices/{id:guid}/update-settings", DeviceSettings).WithTags("Devices").Produces<DeviceUpdateSettingsDto>()
            .ProducesProblem(400).ProducesProblem(404).RequirePermission(Permission.LifecycleManage)
            .WithSummary("Update ring (canary, pilot, broad) and an optional pinned agent version for one device.");

        var a = app.MapGroup("/v1/agents/update").WithTags("Agent");
        a.MapGet("", Offer).Produces<UpdateOfferDto>().Produces(204).AgentEndpoint()
            .WithSummary("The signed manifest to install next, or 204. The agent verifies it with keys pinned at enrollment.");
        a.MapGet("/{releaseId:guid}/package", Package).Produces(200).ProducesProblem(404).AgentEndpoint();
        a.MapPost("/report", Report).Produces(204).ProducesProblem(400).ProducesProblem(404).AgentEndpoint()
            .WithSummary("Outcome of an install: installed, failed or rolled_back. Failures raise an alert; 3 pause the release.");
    }

    internal static AgentReleaseDto Dto(AgentRelease r) =>
        new(r.Id, r.Version, r.Sha256, r.SizeBytes, r.Ring, r.Status, r.FailureCount, r.Notes, r.CreatedBy, r.CreatedAt, r.RollbackManifest is not null);

    private static async Task<IResult> List(RdcDbContext db, CancellationToken ct) =>
        TypedResults.Ok((await db.Set<AgentRelease>().AsNoTracking().OrderByDescending(r => r.CreatedAt).ToListAsync(ct)).Select(Dto).ToList());

    /// <summary>The manifest envelope agents verify: every field but signature, JCS, ES256 (same scheme as commands).</summary>
    internal static async Task<string> SignAsync(IKms kms, JsonObject body, CancellationToken ct)
    {
        body["key_id"] = kms.KeyId(KeyPurpose.UpdateSigning);
        var sig = await kms.SignAsync(KeyPurpose.UpdateSigning, Encoding.UTF8.GetBytes(Jcs.Canonicalize(body.ToJsonString())), ct);
        body["signature"] = Convert.ToBase64String(sig);
        return body.ToJsonString();
    }

    private static async Task<IResult> Upload(HttpRequest http, string? version, string? notes, RdcDbContext db, IObjectStore store, IKms kms,
        IAuditLog audit, ActorContext actor, TimeProvider clock, CancellationToken ct)
    {
        if (!UpdatePlanner.TryVersion(version, out var v) || v.ToString() != version)
            return Problems.Of(400, "invalid_version", "version must look like 1.4.0 or 1.4.0.12.");
        if (notes is { Length: > 500 }) return Problems.Of(400, "invalid_notes");
        using var ms = new MemoryStream();
        await http.Body.CopyToAsync(ms, ct);
        var bytes = ms.ToArray();
        // An MSI is an OLE compound file: refuse anything else before it reaches a device.
        if (bytes.Length < 512 || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }))
            return Problems.Of(400, "not_an_msi", "Upload the MSI itself as application/octet-stream.");
        if (await db.Set<AgentRelease>().AnyAsync(r => r.Version == version, ct)) return Problems.Of(409, "version_exists");
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var id = Guid.CreateVersion7();
        var key = $"agent-releases/{version}/{sha}.msi";
        await store.PutAsync(key, bytes, "application/x-msi", ct);
        var manifest = await SignAsync(kms, new JsonObject
        {
            ["kind"] = "upgrade", ["release_id"] = id.ToString(), ["version"] = version, ["sha256"] = sha, ["size_bytes"] = bytes.Length,
            ["issued_at"] = clock.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ssZ"),
        }, ct);
        var r = new AgentRelease
        {
            Id = id, Version = version!, Sha256 = sha, SizeBytes = bytes.Length, ObjectKey = key, Manifest = manifest, Notes = notes?.Trim(),
            CreatedBy = actor.UserId!.Value, CreatedAt = clock.GetUtcNow(),
        };
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Set<AgentRelease>().Add(r);
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("platform.agent_release_uploaded", "agent_release", id.ToString(),
            After: new JsonObject { ["version"] = version, ["sha256"] = sha, ["ring"] = "canary" }), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Created($"/v1/platform/agent-releases/{id}", Dto(r));
    }

    private static async Task<IResult> Promote(Guid id, PromoteReleaseRequest req, RdcDbContext db, IAuditLog audit, CancellationToken ct)
    {
        var to = UpdatePlanner.RingIndex(req.Ring ?? "");
        if (to < 0) return Problems.Of(400, "invalid_ring", "Use canary, pilot or broad.");
        var r = await db.Set<AgentRelease>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (r is null) return Problems.Of(404, "release_not_found");
        if (r.Status != "active") return Problems.Of(409, "release_not_active", $"Release is {r.Status}.");
        if (to <= UpdatePlanner.RingIndex(r.Ring)) return Problems.Of(409, "not_a_promotion", $"Release is already in {r.Ring}.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var before = r.Ring;
        r.Ring = req.Ring!;
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("platform.agent_release_promoted", "agent_release", id.ToString(),
            new JsonObject { ["ring"] = before }, new JsonObject { ["ring"] = r.Ring }), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(Dto(r));
    }

    private static async Task<IResult> SetStatus(Guid id, string to, ReleaseActionRequest req, RdcDbContext db, IAuditLog audit, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Trim().Length < 10) return Problems.Of(400, "reason_required");
        var r = await db.Set<AgentRelease>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (r is null) return Problems.Of(404, "release_not_found");
        if (r.Status == "killed" || r.Status == to) return Problems.Of(409, "release_state", $"Release is {r.Status}.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var before = r.Status;
        r.Status = to;
        if (to == "active") r.FailureCount = 0;
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry(to == "active" ? "platform.agent_release_resumed" : "platform.agent_release_paused", "agent_release",
            id.ToString(), new JsonObject { ["status"] = before }, new JsonObject { ["status"] = to }, req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(Dto(r));
    }

    private static async Task<IResult> Kill(Guid id, ReleaseActionRequest req, RdcDbContext db, IKms kms, IAuditLog audit, TimeProvider clock,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Trim().Length < 10) return Problems.Of(400, "reason_required");
        var all = await db.Set<AgentRelease>().ToListAsync(ct);
        var r = all.FirstOrDefault(x => x.Id == id);
        if (r is null) return Problems.Of(404, "release_not_found");
        if (r.Status == "killed") return Problems.Of(409, "release_state", "Release is already killed.");
        var v = Version.Parse(r.Version);
        // The previous good release: newest lower version that is not killed and reached broad (so every device may run it).
        var previous = all.Where(x => x.Id != id && x.Status != "killed" && x.Ring == "broad" && Version.Parse(x.Version) < v)
            .MaxBy(x => Version.Parse(x.Version));
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        r.Status = "killed";
        if (previous is not null)
            r.RollbackManifest = await SignAsync(kms, new JsonObject
            {
                ["kind"] = "rollback", ["release_id"] = previous.Id.ToString(), ["version"] = previous.Version, ["sha256"] = previous.Sha256,
                ["size_bytes"] = previous.SizeBytes, ["downgrade_from"] = r.Version, ["issued_at"] = clock.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ssZ"),
            }, ct);
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("platform.agent_release_killed", "agent_release", id.ToString(), null,
            new JsonObject { ["status"] = "killed", ["rollback_to"] = previous?.Version }, req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(Dto(r));
    }

    private static async Task<IResult> Halt(ReleaseActionRequest req, RdcDbContext db, IAuditLog audit, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Trim().Length < 10) return Problems.Of(400, "reason_required");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var n = await db.Set<AgentRelease>().Where(r => r.Status == "active").ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, "paused"), ct);
        await audit.AppendAsync(new AuditEntry("platform.agent_updates_halted", "platform", null, After: new JsonObject { ["paused_releases"] = n },
            Reason: req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(new HaltResultDto(n));
    }

    private static async Task<IResult> DeviceSettings(Guid id, DeviceUpdateSettingsRequest req, RdcDbContext db, IAuditLog audit, CancellationToken ct)
    {
        if (UpdatePlanner.RingIndex(req.Ring ?? "") < 0) return Problems.Of(400, "invalid_ring", "Use canary, pilot or broad.");
        var pin = string.IsNullOrWhiteSpace(req.PinnedVersion) ? null : req.PinnedVersion.Trim();
        if (pin is not null && !await db.Set<AgentRelease>().AnyAsync(r => r.Version == pin && r.Status != "killed", ct))
            return Problems.Of(400, "unknown_version", "Pin a version that has been released and not killed.");
        var d = await db.Set<Device>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (d is null) return Problems.Of(404, "device_not_found");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var before = new JsonObject { ["ring"] = d.UpdateRing, ["pinned_version"] = d.PinnedAgentVersion };
        d.UpdateRing = req.Ring!;
        d.PinnedAgentVersion = pin;
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("device.update_settings_changed", "device", id.ToString(), before,
            new JsonObject { ["ring"] = d.UpdateRing, ["pinned_version"] = pin }), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(new DeviceUpdateSettingsDto(d.UpdateRing, d.PinnedAgentVersion));
    }

    private static async Task<IResult> Offer([FromQuery(Name = "current_version")] string? currentVersion, DeviceContext device, RdcDbContext db, CancellationToken ct)
    {
        var d = await db.Set<Device>().AsNoTracking().FirstAsync(x => x.Id == device.Required.DeviceId, ct);
        var releases = await db.Set<AgentRelease>().AsNoTracking().ToListAsync(ct);
        var pick = UpdatePlanner.Pick(releases, d.UpdateRing, d.PinnedAgentVersion, currentVersion ?? "");
        if (pick is not { } p) return TypedResults.NoContent();
        var manifest = JsonNode.Parse(p.Kind == UpdatePlanner.OfferKind.Rollback ? p.Release.RollbackManifest! : p.Release.Manifest)!.AsObject();
        return TypedResults.Ok(new UpdateOfferDto(manifest, $"v1/agents/update/{manifest["release_id"]}/package"));
    }

    private static async Task<IResult> Package(Guid releaseId, RdcDbContext db, IObjectStore store, CancellationToken ct)
    {
        var r = await db.Set<AgentRelease>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == releaseId, ct);
        if (r is null) return Problems.Of(404, "release_not_found");
        return TypedResults.File(await store.GetAsync(r.ObjectKey, ct), "application/x-msi", $"RdcAgent-{r.Version}.msi");
    }

    private static readonly HashSet<string> Outcomes = ["installed", "failed", "rolled_back"];

    private static async Task<IResult> Report(UpdateReportRequest req, DeviceContext device, RdcDbContext db, ISecurityEvents security, CancellationToken ct)
    {
        if (!Outcomes.Contains(req.Outcome ?? "")) return Problems.Of(400, "invalid_outcome", "Use installed, failed or rolled_back.");
        var r = await db.Set<AgentRelease>().FirstOrDefaultAsync(x => x.Id == req.ReleaseId, ct);
        if (r is null) return Problems.Of(404, "release_not_found");
        if (req.Outcome == "installed") return TypedResults.NoContent();
        var deviceId = device.Required.DeviceId;
        var raised = await security.RaiseOnceAsync(req.Outcome == "failed" ? "update_failed" : "update_rolled_back", deviceId, new JsonObject
        {
            ["release_id"] = r.Id.ToString(), ["version"] = r.Version, ["from_version"] = Trunc(req.FromVersion, 50), ["detail"] = Trunc(req.Detail, 300),
        }, $"update:{r.Id}:{deviceId}", TimeSpan.FromDays(3650), ct);
        // Counted once per device; paused at the threshold so the bad build stops spreading.
        if (raised)
            await db.Set<AgentRelease>().Where(x => x.Id == r.Id).ExecuteUpdateAsync(u => u
                .SetProperty(x => x.FailureCount, x => x.FailureCount + 1)
                .SetProperty(x => x.Status, x => x.Status == "active" && x.FailureCount + 1 >= UpdatePlanner.AutoPauseFailures ? "paused" : x.Status), ct);
        return TypedResults.NoContent();
    }

    private static string? Trunc(string? s, int n) => s is null ? null : s.Length <= n ? s : s[..n];
}
