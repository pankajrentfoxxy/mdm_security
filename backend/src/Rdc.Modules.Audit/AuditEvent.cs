using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Rdc.Platform;
using Rdc.Platform.Crypto;
using Rdc.Platform.Db;

namespace Rdc.Modules.Audit;

/// <summary>
/// Append-only, hash-chained. Protected by: DB grants (app role has INSERT/SELECT only), a trigger that
/// raises on UPDATE/DELETE/TRUNCATE, RdcDbContext's IAppendOnly guard, and an architecture test.
/// </summary>
internal sealed class AuditEvent : IAppendOnly
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public long Seq { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public ActorType ActorType { get; set; }
    public required string ActorId { get; set; }
    public string? ActorIp { get; set; }
    public required string Action { get; set; }
    public required string TargetType { get; set; }
    public string? TargetId { get; set; }
    public Guid CorrelationId { get; set; }
    public string? Before { get; set; }
    public string? After { get; set; }
    public string? Reason { get; set; }
    public bool BreakGlass { get; set; }
    /// <summary>Set when a platform user acted under a tenant-approved support grant (shown to the tenant).</summary>
    public Guid? SupportGrantId { get; set; }
    public required string PrevHash { get; set; }
    public required string Hash { get; set; }
}

internal static class AuditHasher
{
    public static readonly string Genesis = new('0', 64);

    /// <summary>Postgres timestamptz keeps microseconds; truncate so the stored value hashes identically.</summary>
    public static DateTimeOffset ToMicros(DateTimeOffset t) => new(t.UtcTicks - t.UtcTicks % 10, TimeSpan.Zero);

    /// <summary>hash = SHA-256(prev_hash || JCS(event)), hex lower-case. One chain per tenant (ADR-0015): prev is the tenant's latest row.</summary>
    public static string Compute(string prevHash, AuditEvent e)
    {
        var canonical = new JsonObject
        {
            ["id"] = e.Id.ToString(),
            ["occurred_at"] = e.OccurredAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture),
            ["actor_type"] = Snake.ToSnake(e.ActorType.ToString()),
            ["actor_id"] = e.ActorId,
            ["actor_ip"] = e.ActorIp,
            ["action"] = e.Action,
            ["target_type"] = e.TargetType,
            ["target_id"] = e.TargetId,
            ["correlation_id"] = e.CorrelationId.ToString(),
            ["before"] = e.Before is null ? null : JsonNode.Parse(e.Before),
            ["after"] = e.After is null ? null : JsonNode.Parse(e.After),
            ["reason"] = e.Reason,
            ["break_glass"] = e.BreakGlass,
        };
        // Added in M1; omitted when null so every pre-M1 hash still verifies.
        if (e.SupportGrantId is { } g) canonical["support_grant_id"] = g.ToString();
        var bytes = Encoding.UTF8.GetBytes(prevHash + Jcs.Canonicalize(canonical.ToJsonString()));
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}

internal sealed class AuditEventConfig : IEntityTypeConfiguration<AuditEvent>
{
    public void Configure(EntityTypeBuilder<AuditEvent> b)
    {
        b.ToTable("audit_events");
        b.Property(x => x.Seq).UseIdentityAlwaysColumn();
        b.HasIndex(x => x.Seq).IsUnique();
        b.Property(x => x.Before).HasColumnType("jsonb");
        b.Property(x => x.After).HasColumnType("jsonb");
        b.Property(x => x.PrevHash).HasMaxLength(64).IsFixedLength();
        b.Property(x => x.Hash).HasMaxLength(64).IsFixedLength();
        b.HasIndex(x => x.Hash).IsUnique();
        b.HasIndex(x => x.PrevHash).IsUnique(); // a chain cannot fork
        b.HasIndex(x => new { x.TargetType, x.TargetId });
        b.HasIndex(x => x.ActorId);
        b.HasIndex(x => x.CorrelationId);
        b.HasIndex(x => x.OccurredAt);
    }
}
