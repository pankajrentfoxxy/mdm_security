using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Modules.Policies;

internal static class PolicyEpoch
{
    /// <summary>Highest epoch ever issued: every publish and retire takes the next one, so it only grows.</summary>
    public static Task<int> CurrentAsync(RdcDbContext db, CancellationToken ct) =>
        db.Database.SqlQuery<int>($"""
            SELECT greatest(coalesce(max(version), 0), coalesce(max(retired_epoch), 0))::int AS "Value" FROM policies
            """).SingleAsync(ct);

    /// <summary>Serialises epoch allocation for the rest of the caller's transaction.</summary>
    public static async Task<int> NextAsync(RdcDbContext db, CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtext('rdc.policy_epoch'))", ct);
        return await CurrentAsync(db, ct) + 1;
    }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
}

internal sealed class PolicyQuery(RdcDbContext db) : IPolicyQuery
{
    public Task<int> CurrentEpochAsync(CancellationToken ct = default) => PolicyEpoch.CurrentAsync(db, ct);

    public async Task<EffectivePolicy> EffectiveAsync(Guid deviceId, Guid? customerId, CancellationToken ct = default)
    {
        // ponytail: rollout_ring is recorded but every published policy applies fleet-wide; ring staging arrives with agent update rings.
        var live = await db.Set<Policy>().AsNoTracking().Where(p => p.Status == PolicyStatus.Published && (p.Scope == PolicyScope.Global
            || (p.Scope == PolicyScope.Customer && p.ScopeTargetId == customerId) || (p.Scope == PolicyScope.Device && p.ScopeTargetId == deviceId)))
            .ToListAsync(ct);
        int? interval = null;
        bool? lockAllowed = null;
        foreach (var p in live.OrderBy(p => p.Scope).ThenBy(p => p.Version)) // global, then customer, then device: most specific wins
        {
            var s = JsonSerializer.Deserialize<PolicySettingsDto>(p.Settings, PolicyEpoch.Json)!;
            interval = s.HeartbeatIntervalSeconds ?? interval;
            lockAllowed = s.LockAllowed ?? lockAllowed;
        }
        // A policy can only narrow: lock still needs the customer/contract flag (default deny) on top of this.
        return new EffectivePolicy(await CurrentEpochAsync(ct), interval, lockAllowed ?? true, live.Select(p => p.Id).ToList());
    }
}

internal static class PolicyEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/v1/policies").WithTags("Policies");
        g.MapGet("", List).Produces<PolicyListDto>().RequirePermission(Permission.PolicyRead);
        g.MapPost("", Create).Produces<PolicyDto>(201).ProducesProblem(400).RequirePermission(Permission.PolicyDraft);
        g.MapPut("/{id:guid}", Update).Produces<PolicyDto>().ProducesProblem(409).RequirePermission(Permission.PolicyDraft)
            .WithSummary("Edit a draft. Published policies are immutable: create a new draft instead.");
        g.MapPost("/{id:guid}/publish", Publish).Produces<PolicyDto>().ProducesProblem(403).ProducesProblem(409)
            .RequirePermission(Permission.PolicyPublish).RequireStepUp()
            .WithSummary("Publisher must not be the author. Supersedes the published policy for the same scope and target.");
        g.MapPost("/{id:guid}/retire", Retire).Produces<PolicyDto>().ProducesProblem(409)
            .RequirePermission(Permission.PolicyPublish).RequireStepUp();
    }

    private static PolicyDto ToDto(Policy p) => new(p.Id, p.Name, p.Version, Snake.ToSnake(p.Scope.ToString()), p.ScopeTargetId,
        JsonSerializer.Deserialize<PolicySettingsDto>(p.Settings, PolicyEpoch.Json)!, Snake.ToSnake(p.RolloutRing.ToString()),
        Snake.ToSnake(p.Status.ToString()), p.CreatedBy, p.CreatedAt, p.PublishedBy, p.PublishedAt, p.RetiredAt);

    private static bool BadReason(string? r) => string.IsNullOrWhiteSpace(r) || r.Trim().Length < 10;

    private static IResult? Validate(PolicySettingsDto? s)
    {
        if (s is null) return Problems.Of(400, "invalid_policy", "settings required.");
        if (s.HeartbeatIntervalSeconds is < 300 or > 900) return Problems.Of(400, "invalid_policy", "heartbeat_interval_seconds must be 300–900.");
        return null;
    }

    private static async Task<IResult> List(RdcDbContext db, CancellationToken ct)
    {
        var items = await db.Set<Policy>().AsNoTracking().OrderByDescending(p => p.CreatedAt).Take(500).ToListAsync(ct);
        return TypedResults.Ok(new PolicyListDto(await PolicyEpoch.CurrentAsync(db, ct), items.Select(ToDto).ToList()));
    }

    private static async Task<IResult> Create(CreatePolicyRequest req, RdcDbContext db, IDeviceRegistry devices, IAuditLog audit, ActorContext actor,
        TimeProvider clock, CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        if (Validate(req.Settings) is { } bad) return bad;
        if (string.IsNullOrWhiteSpace(req.Name) || req.Name.Length > 100) return Problems.Of(400, "invalid_policy", "name required (≤100).");
        if (!Enum.TryParse<PolicyScope>(Snake.ToPascal(req.Scope ?? ""), out var scope)) return Problems.Of(400, "invalid_policy", "scope: global|customer|device.");
        if (!Enum.TryParse<RolloutRing>(Snake.ToPascal(req.RolloutRing ?? ""), out var ring)) return Problems.Of(400, "invalid_policy", "rollout_ring: canary|pilot|broad.");
        if ((scope == PolicyScope.Global) != (req.ScopeTargetId is null)) return Problems.Of(400, "invalid_policy", "scope_target_id is required for customer/device scope only.");
        if (scope == PolicyScope.Device && await devices.FindAsync(req.ScopeTargetId!.Value, ct) is null) return Problems.Of(400, "invalid_policy", "Unknown device.");
        var p = new Policy
        {
            Name = req.Name.Trim(), Scope = scope, ScopeTargetId = req.ScopeTargetId, RolloutRing = ring, CreatedBy = actor.UserId!.Value,
            CreatedAt = clock.GetUtcNow(), Settings = JsonSerializer.Serialize(req.Settings, PolicyEpoch.Json),
        };
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Set<Policy>().Add(p);
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("policy.drafted", "policy", p.Id.ToString(), After: JsonSerializer.SerializeToNode(ToDto(p), PolicyEpoch.Json),
            Reason: req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Created($"/v1/policies/{p.Id}", ToDto(p));
    }

    private static async Task<IResult> Update(Guid id, UpdatePolicyRequest req, RdcDbContext db, IAuditLog audit, CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        if (Validate(req.Settings) is { } bad) return bad;
        if (!Enum.TryParse<RolloutRing>(Snake.ToPascal(req.RolloutRing ?? ""), out var ring)) return Problems.Of(400, "invalid_policy", "rollout_ring: canary|pilot|broad.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var p = await db.Set<Policy>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return Problems.Of(404, "policy_not_found");
        if (p.Status != PolicyStatus.Draft) return Problems.Of(409, "policy_not_draft", "Published policies are immutable; create a new draft.");
        var before = JsonSerializer.SerializeToNode(ToDto(p), PolicyEpoch.Json);
        p.Settings = JsonSerializer.Serialize(req.Settings, PolicyEpoch.Json);
        p.RolloutRing = ring;
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("policy.draft_updated", "policy", id.ToString(), before, JsonSerializer.SerializeToNode(ToDto(p), PolicyEpoch.Json),
            req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(ToDto(p));
    }

    private static async Task<IResult> Publish(Guid id, PolicyActionRequest req, RdcDbContext db, IAuditLog audit, ActorContext actor, TimeProvider clock,
        CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var p = await db.Set<Policy>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return Problems.Of(404, "policy_not_found");
        if (p.Status != PolicyStatus.Draft) return Problems.Of(409, "policy_not_draft");
        if (p.CreatedBy == actor.UserId) return Problems.Of(403, "self_publish", "The author of a policy cannot publish it.");
        var epoch = await PolicyEpoch.NextAsync(db, ct);
        var now = clock.GetUtcNow();
        var superseded = await db.Set<Policy>().Where(x => x.Status == PolicyStatus.Published && x.Scope == p.Scope && x.ScopeTargetId == p.ScopeTargetId)
            .ToListAsync(ct);
        foreach (var old in superseded)
        {
            old.Status = PolicyStatus.Retired;
            old.RetiredEpoch = epoch;
            old.RetiredAt = now;
        }
        p.Status = PolicyStatus.Published;
        p.Version = epoch;
        p.PublishedBy = actor.UserId;
        p.PublishedAt = now;
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("policy.published", "policy", id.ToString(), After: new JsonObject
        {
            ["version"] = epoch, ["superseded"] = new JsonArray(superseded.Select(x => (JsonNode)x.Id.ToString()).ToArray()),
        }, Reason: req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(ToDto(p));
    }

    private static async Task<IResult> Retire(Guid id, PolicyActionRequest req, RdcDbContext db, IAuditLog audit, TimeProvider clock, CancellationToken ct)
    {
        if (BadReason(req.Reason)) return Problems.Of(400, "reason_required");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var p = await db.Set<Policy>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return Problems.Of(404, "policy_not_found");
        if (p.Status != PolicyStatus.Published) return Problems.Of(409, "policy_not_published");
        p.Status = PolicyStatus.Retired;
        p.RetiredEpoch = await PolicyEpoch.NextAsync(db, ct);
        p.RetiredAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("policy.retired", "policy", id.ToString(), After: new JsonObject { ["epoch"] = p.RetiredEpoch },
            Reason: req.Reason.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(ToDto(p));
    }
}
