using Microsoft.EntityFrameworkCore;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Db;

namespace Rdc.Modules.Audit;

internal sealed class AuditLog(RdcDbContext db, ActorContext actor, TimeProvider clock) : IAuditLog
{
    // Arbitrary constant key for pg_advisory_xact_lock that serialises chain appends.
    private const long ChainLockKey = 0x5244_4341_5544_4954; // "RDCAUDIT"

    public async Task AppendAsync(AuditEntry entry, CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Audit append must run inside the business transaction.");

        // ponytail: one global lock serialises all audited writes until commit. Fine for admin-rate
        // traffic at 5k devices; if it becomes a bottleneck, batch appends via a single writer queue.
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({ChainLockKey})", ct);

        var prev = await db.Set<AuditEvent>().OrderByDescending(e => e.Seq).Select(e => e.Hash).FirstOrDefaultAsync(ct)
                   ?? AuditHasher.Genesis;

        var e = new AuditEvent
        {
            OccurredAt = AuditHasher.ToMicros(clock.GetUtcNow()),
            ActorType = actor.Type,
            ActorId = actor.Id,
            ActorIp = actor.Ip,
            Action = entry.Action,
            TargetType = entry.TargetType,
            TargetId = entry.TargetId,
            CorrelationId = actor.CorrelationId,
            Before = entry.Before?.ToJsonString(),
            After = entry.After?.ToJsonString(),
            Reason = entry.Reason,
            BreakGlass = actor.BreakGlass,
            PrevHash = prev,
            Hash = "",
        };
        e.Hash = AuditHasher.Compute(prev, e);
        db.Set<AuditEvent>().Add(e);
        await db.SaveChangesAsync(ct);
    }
}

internal sealed class AuditChainVerifier(RdcDbContext db, TimeProvider clock)
{
    public async Task<ChainStatusDto> VerifyAsync(CancellationToken ct = default)
    {
        var expectedPrev = AuditHasher.Genesis;
        long count = 0;
        long? lastSeq = null;
        // ponytail: full O(n) walk. Add checkpointing from the last signed daily digest when the table gets large.
        await foreach (var e in db.Set<AuditEvent>().AsNoTracking().OrderBy(e => e.Seq).AsAsyncEnumerable().WithCancellation(ct))
        {
            if (e.PrevHash != expectedPrev)
                return new(false, count, lastSeq, expectedPrev, e.Seq, "prev_hash_mismatch", clock.GetUtcNow());
            if (AuditHasher.Compute(e.PrevHash, e) != e.Hash)
                return new(false, count, lastSeq, expectedPrev, e.Seq, "hash_mismatch", clock.GetUtcNow());
            expectedPrev = e.Hash;
            lastSeq = e.Seq;
            count++;
        }
        return new(true, count, lastSeq, count == 0 ? null : expectedPrev, null, null, clock.GetUtcNow());
    }
}
