using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Rdc.Platform.Db;

/// <summary>Transactional outbox: written in the same transaction as the business change, relayed to RabbitMQ (Phase 2).</summary>
internal sealed class OutboxMessage
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Type { get; set; }
    public required string Payload { get; set; }
    public Guid? CorrelationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? PublishedAt { get; set; }
    public int Attempts { get; set; }
    public string? LastError { get; set; }
}

/// <summary>Stored response for an Idempotency-Key, scoped to the caller.</summary>
internal sealed class IdempotencyRecord
{
    public required string Key { get; set; }
    public required string Actor { get; set; }
    public required string RequestHash { get; set; }
    public int? StatusCode { get; set; }
    public string? ContentType { get; set; }
    public byte[]? Body { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

internal sealed class OutboxConfig : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> b)
    {
        b.ToTable("outbox_messages");
        b.Property(x => x.Payload).HasColumnType("jsonb");
        b.HasIndex(x => x.CreatedAt).HasFilter("published_at IS NULL");
    }
}

internal sealed class IdempotencyConfig : IEntityTypeConfiguration<IdempotencyRecord>
{
    public void Configure(EntityTypeBuilder<IdempotencyRecord> b)
    {
        b.ToTable("idempotency_records");
        b.HasKey(x => new { x.Actor, x.Key });
        b.Property(x => x.Key).HasMaxLength(200);
        b.HasIndex(x => x.CreatedAt);
    }
}
