using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Rdc.Platform;
using Rdc.Platform.Crypto;
using Rdc.Platform.Db;
using Rdc.Platform.Storage;

namespace Rdc.Modules.Audit;

public sealed class AuditOptions
{
    public bool DigestEnabled { get; set; } = true;
    /// <summary>UTC hour at which the previous day is verified and mirrored.</summary>
    public int DigestHourUtc { get; set; } = 1;
    /// <summary>Informational; nothing in RDC deletes audit rows. Confirm with legal.</summary>
    public int RetentionYears { get; set; } = 3;
}

/// <summary>
/// Nightly: verify the whole chain, mirror the previous UTC day's events as NDJSON to immutable storage,
/// and store a KMS-signed digest of the chain head.
/// </summary>
internal sealed partial class AuditDigestJob(IServiceScopeFactory scopes, IOptions<AuditOptions> options, TimeProvider clock, ILogger<AuditDigestJob> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.DigestEnabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = clock.GetUtcNow();
            var next = new DateTimeOffset(now.Date, TimeSpan.Zero).AddHours(options.Value.DigestHourUtc);
            if (next <= now) next = next.AddDays(1);
            await Task.Delay(next - now, clock, stoppingToken);
            try
            {
                var day = DateOnly.FromDateTime(next.UtcDateTime.AddDays(-1));
                foreach (var tenantId in await TenantScopes.ActiveTenantIdsAsync(scopes, stoppingToken))
                    await RunForDayAsync(tenantId, day, stoppingToken); // one chain, one export and one digest per tenant
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogDigestFailed(log, ex);
            }
        }
    }

    internal async Task<JsonObject> RunForDayAsync(Guid tenantId, DateOnly day, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        sp.GetRequiredService<TenantContext>().Set(tenantId);
        var db = sp.GetRequiredService<RdcDbContext>();
        var store = sp.GetRequiredService<IObjectStore>();
        var kms = sp.GetRequiredService<IKms>();

        var status = await sp.GetRequiredService<AuditChainVerifier>().VerifyAsync(ct);
        if (!status.Verified) LogChainBroken(log, status.FirstBrokenSeq, status.Problem);

        var from = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var to = from.AddDays(1);
        var sb = new StringBuilder();
        long count = 0, firstSeq = 0, lastSeq = 0;
        string? lastHash = null;
        await foreach (var e in db.Set<AuditEvent>().AsNoTracking().Where(e => e.OccurredAt >= from && e.OccurredAt < to)
                           .OrderBy(e => e.Seq).AsAsyncEnumerable().WithCancellation(ct))
        {
            sb.Append(Jcs.Canonicalize(AuditEndpoints.ToDto(e), AuditEndpoints.Json)).Append('\n');
            if (count++ == 0) firstSeq = e.Seq;
            lastSeq = e.Seq;
            lastHash = e.Hash;
        }

        var prefix = $"tenants/{tenantId}/audit/{day.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture)}";
        await store.PutAsync($"{prefix}/events.ndjson", Encoding.UTF8.GetBytes(sb.ToString()), "application/x-ndjson", ct);

        var digest = new JsonObject
        {
            ["tenant_id"] = tenantId.ToString(),
            ["date"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["event_count"] = count,
            ["first_seq"] = count == 0 ? null : firstSeq,
            ["last_seq"] = count == 0 ? null : lastSeq,
            ["last_hash"] = lastHash,
            ["chain_verified"] = status.Verified,
            ["chain_head_seq"] = status.LastSeq,
            ["chain_head_hash"] = status.LastHash,
            ["generated_at"] = clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture),
            ["key_id"] = kms.KeyId(KeyPurpose.AuditDigest),
        };
        var sig = await kms.SignAsync(KeyPurpose.AuditDigest, Encoding.UTF8.GetBytes(Jcs.Canonicalize(digest.ToJsonString())), ct);
        var signed = new JsonObject { ["digest"] = digest.DeepClone(), ["alg"] = "ES256", ["signature"] = Convert.ToBase64String(sig) };
        await store.PutAsync($"{prefix}/digest.json", Encoding.UTF8.GetBytes(signed.ToJsonString()), "application/json", ct);

        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await sp.GetRequiredService<IAuditLog>().AppendAsync(
                new AuditEntry("audit.digest_exported", "audit_day", digest["date"]!.ToString(), After: digest.DeepClone()), ct);
            await tx.CommitAsync(ct);
        }
        return signed;
    }

    [LoggerMessage(Level = LogLevel.Critical, Message = "AUDIT CHAIN VERIFICATION FAILED at seq {Seq}: {Problem}")]
    private static partial void LogChainBroken(ILogger logger, long? seq, string? problem);

    [LoggerMessage(Level = LogLevel.Error, Message = "Audit digest export failed")]
    private static partial void LogDigestFailed(ILogger logger, Exception ex);
}
