using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Rdc.Platform.Db;

namespace Rdc.Platform.Messaging;

/// <summary>Receives every relayed outbox message on every backend instance (e.g. to wake long-polls). Must be idempotent.</summary>
public interface IBusSubscriber
{
    string Type { get; }
    void Handle(string payload);
}

/// <summary>Transactional outbox (ADR-0005): call Enqueue inside the business transaction, Nudge after commit.</summary>
public interface IOutbox
{
    void Enqueue(string type, string payload, Guid? correlationId);
    void Nudge();
}

internal sealed class Outbox(RdcDbContext db, EventBus bus, TimeProvider clock) : IOutbox
{
    public void Enqueue(string type, string payload, Guid? correlationId) =>
        db.Set<OutboxMessage>().Add(new OutboxMessage { Type = type, Payload = payload, CorrelationId = correlationId, CreatedAt = clock.GetUtcNow() });

    public void Nudge() => bus.Nudge();
}

/// <summary>
/// Relays unpublished outbox rows to the RabbitMQ topic exchange rdc.events (publisher confirms) and fans every message
/// back out to local <see cref="IBusSubscriber"/>s on each instance. Without RabbitMq:Uri (tests, single node) messages go
/// straight to local subscribers. If the broker is down, rows stay unpublished and are retried; agents still re-poll.
/// </summary>
internal sealed partial class EventBus(IServiceScopeFactory scopes, IEnumerable<IBusSubscriber> subscribers, IConfiguration config,
    ILogger<EventBus> log, TimeProvider clock) : BackgroundService
{
    private const string Exchange = "rdc.events";
    private readonly SemaphoreSlim _nudge = new(0);
    private readonly ILookup<string, IBusSubscriber> _subs = subscribers.ToLookup(s => s.Type);

    public void Nudge()
    {
        if (_nudge.CurrentCount == 0) _nudge.Release();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var uri = config["RabbitMq:Uri"];
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (string.IsNullOrEmpty(uri)) await RelayLoopAsync(null, stoppingToken);
                else await RunWithBrokerAsync(new Uri(uri), stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(log, ex);
                await Task.Delay(TimeSpan.FromSeconds(5), clock, stoppingToken);
            }
        }
    }

    private async Task RunWithBrokerAsync(Uri uri, CancellationToken ct)
    {
        var factory = new ConnectionFactory { Uri = uri, ClientProvidedName = "rdc-api" };
        await using var conn = await factory.CreateConnectionAsync(ct);
        await using var pub = await conn.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true,
            publisherConfirmationTrackingEnabled: true), ct);
        await pub.ExchangeDeclareAsync(Exchange, ExchangeType.Topic, durable: true, cancellationToken: ct);

        await using var sub = await conn.CreateChannelAsync(cancellationToken: ct);
        var q = await sub.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true, cancellationToken: ct);
        await sub.QueueBindAsync(q.QueueName, Exchange, "#", cancellationToken: ct);
        var consumer = new AsyncEventingBasicConsumer(sub);
        consumer.ReceivedAsync += (_, ea) =>
        {
            Deliver(ea.RoutingKey, Encoding.UTF8.GetString(ea.Body.Span));
            return Task.CompletedTask;
        };
        await sub.BasicConsumeAsync(q.QueueName, autoAck: true, consumer, ct);
        await RelayLoopAsync(pub, ct);
    }

    private async Task RelayLoopAsync(IChannel? pub, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            while (await RelayBatchAsync(pub, ct) > 0) { }
            await _nudge.WaitAsync(TimeSpan.FromSeconds(1), ct);
        }
    }

    private async Task<int> RelayBatchAsync(IChannel? pub, CancellationToken ct)
    {
        var n = 0;
        // ponytail: one pass over every tenant per batch; a per-tenant notify channel if tenant count makes this slow.
        foreach (var tenantId in await TenantScopes.ActiveTenantIdsAsync(scopes, ct))
            await TenantScopes.InTenantAsync(scopes, tenantId, async (sp, c) => n += await RelayTenantBatchAsync(sp, tenantId, pub, c), ct);
        return n;
    }

    private async Task<int> RelayTenantBatchAsync(IServiceProvider sp, Guid tenantId, IChannel? pub, CancellationToken ct)
    {
        var db = sp.GetRequiredService<RdcDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var batch = await db.Set<OutboxMessage>()
            .FromSql($"SELECT * FROM outbox_messages WHERE published_at IS NULL ORDER BY created_at LIMIT 100 FOR UPDATE SKIP LOCKED").ToListAsync(ct);
        foreach (var m in batch)
        {
            if (pub is null) Deliver(m.Type, m.Payload);
            else await pub.BasicPublishAsync(Exchange, m.Type, mandatory: false,
                new BasicProperties
                {
                    MessageId = m.Id.ToString(), CorrelationId = m.CorrelationId?.ToString(), Persistent = true,
                    Headers = new Dictionary<string, object?> { ["tenant_id"] = tenantId.ToString() },
                },
                Encoding.UTF8.GetBytes(m.Payload), ct);
            m.PublishedAt = clock.GetUtcNow();
            m.Attempts++;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return batch.Count;
    }

    private void Deliver(string type, string payload)
    {
        foreach (var s in _subs[type])
        {
            try { s.Handle(payload); }
            catch (Exception ex) { LogSubscriberFailed(log, type, ex); }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Event bus failed; retrying in 5 s")]
    private static partial void LogFailed(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Bus subscriber for {Type} failed")]
    private static partial void LogSubscriberFailed(ILogger logger, string type, Exception ex);
}

public static class MessagingRegistration
{
    public static IServiceCollection AddRdcMessaging(this IServiceCollection s)
    {
        s.AddSingleton<EventBus>();
        s.AddHostedService(sp => sp.GetRequiredService<EventBus>());
        s.AddScoped<IOutbox, Outbox>();
        return s;
    }
}
