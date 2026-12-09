using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Rdc.Platform;
using Rdc.Platform.Db;
using Rdc.Platform.Security;

namespace Rdc.Modules.Erp;

public sealed class ErpOptions
{
    /// <summary>Secrets the CRM may sign inbound requests with (≥32 chars). Several = rotation.</summary>
    public string[] InboundSecrets { get; set; } = [];
    /// <summary>Secret RDC signs outbound events and reconciliation reads with.</summary>
    public string? OutboundSecret { get; set; }
    /// <summary>CRM module base URL, e.g. https://crm.internal/api/rdc. Unset = outbox waits, reconciliation idle.</summary>
    public string? CrmBaseUrl { get; set; }
    public int MaxInboxAttempts { get; set; } = 5;
    public int MaxOutboxAttempts { get; set; } = 10;
    public int PresenceMinIntervalMinutes { get; set; } = 15;
    public int ReconcileEveryMinutes { get; set; } = 60;
    public bool ManualEntry { get; set; } = true;
    /// <summary>
    /// M1: the one tenant whose CRM these secrets belong to (RentFoxxy). Per-tenant connectors with their own credentials come in M4.
    /// The ERP credential is what decides the tenant, never a field in the request.
    /// </summary>
    public Guid TenantId { get; set; } = TenantContext.RentFoxxyTenantId;
}

/// <summary>RDC → CRM events. The row is written in the caller's transaction (outbox pattern); <see cref="ErpWorker"/> delivers it.</summary>
internal sealed class ErpOutbound(RdcDbContext db, IOptions<ErpOptions> options, TimeProvider clock) : IErpOutbound
{
    public static readonly IReadOnlySet<string> Types = new HashSet<string>(StringComparer.Ordinal)
    {
        "device.enrolled", "device.qc_passed", "device.presence_changed", "device.tamper_alert", "device.decommissioned",
    };

    public async Task EmitAsync(string type, Guid deviceId, JsonObject data, CancellationToken ct = default)
    {
        if (!Types.Contains(type)) throw new ArgumentException($"unknown outbound type {type}", nameof(type));
        var now = clock.GetUtcNow();
        var id = Guid.CreateVersion7();
        data["device_id"] = deviceId.ToString();
        string Wire(Guid mid) => new JsonObject
        {
            ["message_id"] = mid.ToString(), ["type"] = type, ["occurred_at"] = now, ["source"] = "rdc", ["data"] = data.DeepClone(),
        }.ToJsonString();

        DateTimeOffset? notBefore = null;
        if (type == "device.presence_changed")
        {
            // Rate limit (spec): an undelivered presence event is replaced by the newer state, and the next one waits
            // until PresenceMinInterval after the last delivery. The CRM always ends up with the latest state.
            var pending = await db.Set<ErpOutboxMessage>().FirstOrDefaultAsync(m => m.DeviceId == deviceId && m.Type == type
                && (m.Status == OutboxStatus.Pending || m.Status == OutboxStatus.Failed), ct);
            if (pending is not null)
            {
                pending.Payload = Wire(pending.MessageId);
                pending.OccurredAt = now;
                await db.SaveChangesAsync(ct);
                return;
            }
            var last = await db.Set<ErpOutboxMessage>().Where(m => m.DeviceId == deviceId && m.Type == type && m.DeliveredAt != null)
                .MaxAsync(m => m.DeliveredAt, ct);
            var gap = TimeSpan.FromMinutes(options.Value.PresenceMinIntervalMinutes);
            if (last is { } l && l + gap > now) notBefore = l + gap;
        }
        db.Set<ErpOutboxMessage>().Add(new ErpOutboxMessage
        {
            MessageId = id, Type = type, DeviceId = deviceId, Payload = Wire(id), OccurredAt = now, NextAttemptAt = notBefore,
        });
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>
/// Applies one inbox message. Business changes and the inbox status commit together; a failed apply rolls back to a
/// savepoint so only the failure (attempts, error, next retry) is kept. Overdue events store a reference and nothing else.
/// </summary>
internal sealed class InboxProcessor(RdcDbContext db, IAssetSync assets, IAuditLog audit, ActorContext actor, IOptions<ErpOptions> options,
    TimeProvider clock)
{
    private sealed record Outcome(string? Error, bool Retryable, bool Stale)
    {
        public static readonly Outcome Applied = new(null, false, false);
        public static Outcome From(SyncOutcome s) => new(s.Error, s.Retryable, s.Stale);
    }

    public async Task<ErpInboxMessage?> ProcessAsync(Guid messageId, CancellationToken ct)
    {
        actor.Type = ActorType.Erp;
        actor.Id = "crm";
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var m = await db.Set<ErpInboxMessage>()
            .FromSql($"SELECT * FROM erp_event_inbox WHERE message_id = {messageId} FOR UPDATE SKIP LOCKED").FirstOrDefaultAsync(ct);
        if (m is null || m.Status is MessageStatus.Processed or MessageStatus.DeadLettered) return m;
        actor.CorrelationId = m.MessageId;

        await tx.CreateSavepointAsync("apply", ct);
        Outcome result;
        try
        {
            result = await ApplyAsync(m.Type, JsonDocument.Parse(m.Payload).RootElement, ct);
        }
        catch (Exception e) when (e is DbUpdateException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            result = new($"exception: {e.GetType().Name}", true, false);
        }
        if (result.Error is not null)
        {
            await tx.RollbackToSavepointAsync("apply", ct);
            db.ChangeTracker.Clear();
            m = await db.Set<ErpInboxMessage>().FirstAsync(x => x.MessageId == messageId, ct);
        }

        var now = clock.GetUtcNow();
        m.Attempts++;
        if (result.Error is null)
        {
            m.Status = MessageStatus.Processed;
            m.ProcessedAt = now;
            m.Outcome = result.Stale ? "stale" : "applied";
            m.LastError = null;
            m.NextAttemptAt = null;
        }
        else if (result.Retryable && m.Attempts < options.Value.MaxInboxAttempts)
        {
            m.Status = MessageStatus.Failed;
            m.LastError = result.Error;
            m.NextAttemptAt = now + TimeSpan.FromSeconds(Math.Min(30 * Math.Pow(2, m.Attempts - 1), 3600));
        }
        else
        {
            m.Status = MessageStatus.DeadLettered;
            m.LastError = result.Error;
            m.NextAttemptAt = null;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return m;
    }

    private async Task<Outcome> ApplyAsync(string type, JsonElement e, CancellationToken ct)
    {
        var d = e.GetProperty("data");
        var at = e.GetProperty("occurred_at").GetDateTimeOffset();
        string S(string n) => d.GetProperty(n).GetString()!;
        string? Opt(string n) => d.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        switch (type)
        {
            case "asset.registered" or "asset.updated":
                return Outcome.From(await assets.UpsertAsync(new AssetUpsert(S("asset_id").Trim(), S("serial_number"), S("manufacturer").Trim(), S("model").Trim()), ct));
            case "customer.upserted":
                return await CustomerAsync(S("erp_customer_id"), S("name").Trim(), Opt("support_contact"), at, ct);
            case "contract.upserted":
                return await ContractAsync(S("erp_contract_id"), S("erp_customer_id"), S("status"), Opt("start_date"), Opt("end_date"), at, ct);
            case "device.dispatched":
            {
                var erpContractId = S("erp_contract_id");
                var k = await db.Set<RentalContract>().AsNoTracking().FirstOrDefaultAsync(x => x.ErpContractId == erpContractId, ct);
                if (k is null) return new("contract_not_found", true, false);
                return Outcome.From(await assets.DispatchAsync(S("asset_id"), k.Id, k.CustomerId, d.GetProperty("dispatched_at").GetDateTimeOffset(), ct));
            }
            case "device.returned":
                return Outcome.From(await assets.ReturnAsync(S("asset_id"), d.GetProperty("returned_at").GetDateTimeOffset(), ct));
            case "contract.overdue_case_opened" or "contract.overdue_case_updated" or "contract.overdue_case_closed":
                return await OverdueAsync(S("erp_contract_id"), S("case_ref"), type.EndsWith("_closed", StringComparison.Ordinal) ? "closed" : "open", at, ct);
            default:
                return new("unknown_type", false, false);
        }
    }

    private async Task<Outcome> CustomerAsync(string erpId, string name, string? support, DateTimeOffset at, CancellationToken ct)
    {
        var c = await db.Set<Customer>().FirstOrDefaultAsync(x => x.ErpCustomerId == erpId, ct);
        if (c is not null && c.ErpVersionAt >= at) return new(null, false, true);
        var before = c is null ? null : new JsonObject { ["name"] = c.Name, ["support_contact"] = c.SupportContact };
        if (c is null)
        {
            // Consent flags start as deny and are never taken from the CRM (it does not hold them; docs/erp/mapping.md).
            c = new Customer { ErpCustomerId = erpId, Name = name };
            db.Set<Customer>().Add(c);
        }
        c.Name = name;
        c.SupportContact = support;
        c.ErpVersionAt = at;
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("customer.synced", "customer", c.Id.ToString(), before,
            new JsonObject { ["erp_customer_id"] = erpId, ["name"] = name, ["support_contact"] = support }, "CRM sync"), ct);
        return Outcome.Applied;
    }

    private async Task<Outcome> ContractAsync(string erpId, string erpCustomerId, string status, string? start, string? end, DateTimeOffset at,
        CancellationToken ct)
    {
        var customer = await db.Set<Customer>().AsNoTracking().FirstOrDefaultAsync(x => x.ErpCustomerId == erpCustomerId, ct);
        if (customer is null) return new("customer_not_found", true, false);
        var k = await db.Set<RentalContract>().FirstOrDefaultAsync(x => x.ErpContractId == erpId, ct);
        if (k is not null && k.ErpVersionAt >= at) return new(null, false, true);
        var before = k is null ? null : new JsonObject { ["status"] = k.Status, ["customer_id"] = k.CustomerId.ToString() };
        if (k is null)
        {
            k = new RentalContract { ErpContractId = erpId, CustomerId = customer.Id, Status = status };
            db.Set<RentalContract>().Add(k);
        }
        k.CustomerId = customer.Id;
        k.Status = status;
        k.StartDate = start is null ? null : DateOnly.ParseExact(start, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        k.EndDate = end is null ? null : DateOnly.ParseExact(end, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        k.ErpVersionAt = at;
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("contract.synced", "contract", k.Id.ToString(), before,
            new JsonObject { ["erp_contract_id"] = erpId, ["status"] = status, ["customer_id"] = customer.Id.ToString() }, "CRM sync"), ct);
        return Outcome.Applied;
    }

    /// <summary>No punitive automation: an overdue case is stored as a reference for humans (Recovery tile). Nothing else happens.</summary>
    private async Task<Outcome> OverdueAsync(string erpContractId, string caseRef, string status, DateTimeOffset at, CancellationToken ct)
    {
        var k = await db.Set<RentalContract>().FirstOrDefaultAsync(x => x.ErpContractId == erpContractId, ct);
        if (k is null) return new("contract_not_found", true, false);
        if (k.OverdueCaseAt >= at) return new(null, false, true);
        var before = new JsonObject { ["erp_overdue_case_ref"] = k.ErpOverdueCaseRef, ["overdue_case_status"] = k.OverdueCaseStatus };
        k.ErpOverdueCaseRef = caseRef;
        k.OverdueCaseStatus = status;
        k.OverdueCaseAt = at;
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("contract.overdue_case_recorded", "contract", k.Id.ToString(), before,
            new JsonObject { ["erp_overdue_case_ref"] = caseRef, ["overdue_case_status"] = status }, "CRM sync (reference only)"), ct);
        return Outcome.Applied;
    }
}

/// <summary>Retries failed inbox messages, delivers the outbox to the CRM and runs the reconciliation job.</summary>
internal sealed partial class ErpWorker(IServiceScopeFactory scopes, IHttpClientFactory http, IOptions<ErpOptions> options, TimeProvider clock,
    ILogger<ErpWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15), clock);
        DateTimeOffset nextReconcile = clock.GetUtcNow().AddMinutes(1);
        do
        {
            try
            {
                await RetryInboxAsync(stoppingToken);
                await DeliverOutboxAsync(stoppingToken);
                if (clock.GetUtcNow() >= nextReconcile && options.Value.CrmBaseUrl is not null)
                {
                    await ReconcileAsync(stoppingToken);
                    nextReconcile = clock.GetUtcNow().AddMinutes(options.Value.ReconcileEveryMinutes);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { LogFailed(log, ex); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private AsyncServiceScope ErpScope()
    {
        var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Set(options.Value.TenantId);
        return scope;
    }

    internal async Task<int> RetryInboxAsync(CancellationToken ct)
    {
        await using var scope = ErpScope();
        var db = scope.ServiceProvider.GetRequiredService<RdcDbContext>();
        var now = clock.GetUtcNow();
        var stuck = now.AddMinutes(-1); // Received but never finished (process crashed mid-request)
        var due = await db.Set<ErpInboxMessage>().AsNoTracking()
            .Where(m => (m.Status == MessageStatus.Failed && m.NextAttemptAt <= now) || (m.Status == MessageStatus.Received && m.ReceivedAt < stuck))
            .OrderBy(m => m.OccurredAt).Select(m => m.MessageId).Take(100).ToListAsync(ct);
        var processor = scope.ServiceProvider.GetRequiredService<InboxProcessor>();
        foreach (var id in due) await processor.ProcessAsync(id, ct);
        return due.Count;
    }

    internal async Task<int> DeliverOutboxAsync(CancellationToken ct)
    {
        var o = options.Value;
        if (o.CrmBaseUrl is null || string.IsNullOrEmpty(o.OutboundSecret)) return 0;
        await using var scope = ErpScope();
        var db = scope.ServiceProvider.GetRequiredService<RdcDbContext>();
        var now = clock.GetUtcNow();
        var due = await db.Set<ErpOutboxMessage>()
            .Where(m => (m.Status == OutboxStatus.Pending || m.Status == OutboxStatus.Failed) && (m.NextAttemptAt == null || m.NextAttemptAt <= now))
            .OrderBy(m => m.OccurredAt).Take(100).ToListAsync(ct);
        var client = http.CreateClient("crm");
        var url = new Uri(o.CrmBaseUrl.TrimEnd('/') + "/events");
        foreach (var m in due)
        {
            HttpStatusCode? status = null;
            try
            {
                using var res = await client.SendAsync(Signed(HttpMethod.Post, url, m.Payload, o.OutboundSecret), ct);
                status = res.StatusCode;
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { }
            m.Attempts++;
            if (status is { } s && (int)s is >= 200 and < 300)
            {
                m.Status = OutboxStatus.Delivered;
                m.DeliveredAt = clock.GetUtcNow();
                m.LastError = null;
            }
            else
            {
                var permanent = status is { } p && (int)p is >= 400 and < 500 && p != HttpStatusCode.TooManyRequests && p != HttpStatusCode.RequestTimeout;
                m.LastError = status is null ? "unreachable" : $"http_{(int)status}";
                m.Status = permanent || m.Attempts >= o.MaxOutboxAttempts ? OutboxStatus.DeadLettered : OutboxStatus.Failed;
                m.NextAttemptAt = now + TimeSpan.FromSeconds(Math.Min(30 * Math.Pow(2, m.Attempts - 1), 3600));
            }
            await db.SaveChangesAsync(ct);
        }
        return due.Count;
    }

    internal HttpRequestMessage Signed(HttpMethod method, Uri url, string? body, string secret)
    {
        var bytes = body is null ? [] : Encoding.UTF8.GetBytes(body);
        var ts = clock.GetUtcNow().ToUnixTimeSeconds();
        var req = new HttpRequestMessage(method, url);
        if (body is not null) req.Content = new ByteArrayContent(bytes) { Headers = { ContentType = new("application/json") } };
        req.Headers.Add(ErpSignature.TimestampHeader, ts.ToString(CultureInfo.InvariantCulture));
        req.Headers.Add(ErpSignature.SignatureHeader, ErpSignature.Sign(secret, ts, method.Method, url.PathAndQuery, bytes));
        return req;
    }

    private sealed record CrmAsset(string AssetId, string SerialNumber, bool OnRental, string? ErpContractId);

    /// <summary>
    /// Pages through the CRM's read-only reconciliation endpoint and records differences for review. It never
    /// corrects data on either side: a human decides (spec "ERP Sync: mark a mismatch reviewed").
    /// </summary>
    internal async Task<ReconciliationRun> ReconcileAsync(CancellationToken ct)
    {
        var o = options.Value;
        await using var scope = ErpScope();
        var db = scope.ServiceProvider.GetRequiredService<RdcDbContext>();
        var assets = scope.ServiceProvider.GetRequiredService<IAssetSync>();
        var run = new ReconciliationRun { StartedAt = clock.GetUtcNow() };
        db.Set<ReconciliationRun>().Add(run);
        await db.SaveChangesAsync(ct);
        try
        {
            if (o.CrmBaseUrl is null || string.IsNullOrEmpty(o.OutboundSecret)) throw new InvalidOperationException("Erp:CrmBaseUrl/OutboundSecret not set");
            var client = http.CreateClient("crm");
            string? cursor = null;
            do
            {
                var url = new Uri($"{o.CrmBaseUrl.TrimEnd('/')}/reconcile/assets?limit=500" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)));
                using var res = await client.SendAsync(Signed(HttpMethod.Get, url, null, o.OutboundSecret), ct);
                res.EnsureSuccessStatusCode();
                var page = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct)).RootElement;
                var items = page.GetProperty("items").EnumerateArray().Select(i => new CrmAsset(i.GetProperty("asset_id").GetString()!,
                    i.GetProperty("serial_number").GetString()!, i.GetProperty("on_rental").GetBoolean(),
                    i.TryGetProperty("erp_contract_id", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null)).ToList();
                run.Checked += items.Count;
                run.Mismatches += await CompareAsync(db, assets, items, ct);
                cursor = page.TryGetProperty("next_cursor", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            } while (cursor is not null);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException or TaskCanceledException)
        {
            run.Error = e.GetType().Name + ": " + e.Message[..Math.Min(e.Message.Length, 300)];
        }
        run.FinishedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return run;
    }

    private async Task<int> CompareAsync(RdcDbContext db, IAssetSync assets, List<CrmAsset> crm, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var ids = crm.Select(c => c.AssetId).ToList();
        var rdc = (await assets.ListAsync(ids, ct)).ToDictionary(a => a.AssetId);
        var contractIds = rdc.Values.Where(a => a.ActiveContractId != null).Select(a => a.ActiveContractId!.Value).ToList();
        var erpIds = await db.Set<RentalContract>().AsNoTracking().Where(k => contractIds.Contains(k.Id)).ToDictionaryAsync(k => k.Id, k => k.ErpContractId, ct);
        var open = await db.Set<ReconciliationMismatch>().Where(m => ids.Contains(m.AssetId) && m.Status == MismatchStatus.Open).ToListAsync(ct);
        var found = new List<(string Asset, string Kind, string? Crm, string? Rdc)>();
        foreach (var c in crm)
        {
            if (!rdc.TryGetValue(c.AssetId, out var r)) { found.Add((c.AssetId, "missing_in_rdc", c.SerialNumber, null)); continue; }
            if (!string.Equals(r.SerialNumber, c.SerialNumber.Trim().ToUpperInvariant(), StringComparison.Ordinal))
                found.Add((c.AssetId, "serial_differs", c.SerialNumber, r.SerialNumber));
            var rdcOnRental = r.ActiveContractId is not null;
            if (rdcOnRental != c.OnRental)
                found.Add((c.AssetId, "rental_state_differs", c.OnRental ? "on_rental" : "not_on_rental", r.LifecycleState));
            else if (rdcOnRental && c.ErpContractId is not null && erpIds.GetValueOrDefault(r.ActiveContractId!.Value) != c.ErpContractId)
                found.Add((c.AssetId, "contract_differs", c.ErpContractId, erpIds.GetValueOrDefault(r.ActiveContractId!.Value)));
        }
        foreach (var f in found)
        {
            var m = open.FirstOrDefault(x => x.AssetId == f.Asset && x.Kind == f.Kind);
            if (m is null)
                db.Set<ReconciliationMismatch>().Add(new ReconciliationMismatch
                {
                    AssetId = f.Asset, Kind = f.Kind, CrmValue = f.Crm, RdcValue = f.Rdc, DetectedAt = now, LastSeenAt = now,
                });
            else (m.CrmValue, m.RdcValue, m.LastSeenAt) = (f.Crm, f.Rdc, now);
        }
        foreach (var m in open.Where(m => !found.Any(f => f.Asset == m.AssetId && f.Kind == m.Kind)))
        {
            m.Status = MismatchStatus.Resolved; // the two sides agree again
            m.LastSeenAt = now;
        }
        await db.SaveChangesAsync(ct);
        return found.Count;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "ERP worker cycle failed")]
    private static partial void LogFailed(ILogger logger, Exception ex);
}
