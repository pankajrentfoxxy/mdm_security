using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Db;

namespace Rdc.Modules.Audit;

internal sealed class AuditLog(RdcDbContext db, ActorContext actor, TenantContext tenant, TimeProvider clock) : IAuditLog
{
    public async Task AppendAsync(AuditEntry entry, CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Audit append must run inside the business transaction.");

        // ponytail: one lock per tenant chain serialises that tenant's audited writes until commit. Fine at admin-rate traffic;
        // if it becomes a bottleneck, batch appends via a single writer queue.
        var lockKey = $"rdc.audit:{tenant.Required}";
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);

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
            SupportGrantId = actor.SupportGrantId,
            PrevHash = prev,
            Hash = "",
        };
        e.Hash = AuditHasher.Compute(prev, e);
        db.Set<AuditEvent>().Add(e);
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>Verifies the current tenant's chain (the EF filter and RLS restrict the walk to it).</summary>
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

/// <summary>RdcApi --verify-audit: recompute every tenant's hash chain (restore drills, incident checks). Exit code 0 only if all verify.</summary>
public static class AuditCli
{
    public static async Task<bool> VerifyAllAsync(IServiceProvider services, TextWriter output, CancellationToken ct = default)
    {
        var ok = true;
        await TenantScopes.ForEachTenantAsync(services.GetRequiredService<IServiceScopeFactory>(), async (sp, c) =>
        {
            var s = await sp.GetRequiredService<AuditChainVerifier>().VerifyAsync(c);
            var tenant = sp.GetRequiredService<TenantContext>().Required;
            ok &= s.Verified;
            await output.WriteLineAsync(s.Verified
                ? $"{tenant}  verified  {s.EventCount} events, last seq {s.LastSeq}"
                : $"{tenant}  BROKEN    first broken seq {s.FirstBrokenSeq}: {s.Problem}");
        }, ct);
        return ok;
    }
}
