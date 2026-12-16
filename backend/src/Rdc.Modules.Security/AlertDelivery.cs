using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Rdc.Contracts;
using Rdc.Platform;
using Rdc.Platform.Crypto;
using Rdc.Platform.Db;
using Rdc.Platform.Http;
using Rdc.Platform.Security;

namespace Rdc.Modules.Security;

/// <summary>Outgoing mail server for alert emails ("Smtp" section). No host and no pickup folder = email channels cannot be created.</summary>
public sealed class SmtpOptions
{
    public string? Host { get; set; }
    public int Port { get; set; } = 587;
    /// <summary>STARTTLS. Turn off only for a relay on the same host.</summary>
    public bool UseTls { get; set; } = true;
    public string? User { get; set; }
    public string? Password { get; set; }
    public string? From { get; set; }
    /// <summary>Dev and tests: write .eml files here instead of sending.</summary>
    public string? PickupDirectory { get; set; }
    public bool Configured => !string.IsNullOrWhiteSpace(From) && (!string.IsNullOrWhiteSpace(Host) || !string.IsNullOrWhiteSpace(PickupDirectory));
}

/// <summary>Where alerts are sent outside the console (ADR-0025). Delivering an alert tells people; it never queues a command.</summary>
internal sealed class AlertChannel
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    /// <summary>email | webhook</summary>
    public required string Kind { get; set; }
    public required string Name { get; set; }
    public required string Target { get; set; }
    /// <summary>Webhooks: HMAC secret, AES-GCM wrapped by the tenant's KMS SecretWrap key.</summary>
    public byte[]? SecretWrapped { get; set; }
    public Severity MinSeverity { get; set; }
    public bool Enabled { get; set; } = true;
    public Guid CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

internal enum DeliveryStatus { Pending, Delivered, Dead }

internal sealed class AlertDelivery
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ChannelId { get; set; }
    /// <summary>Null for a test message.</summary>
    public Guid? SecurityEventId { get; set; }
    public DeliveryStatus Status { get; set; } = DeliveryStatus.Pending;
    public int Attempts { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? DeliveredAt { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? LastErrorAt { get; set; }
}

internal sealed class AlertChannelConfig : IEntityTypeConfiguration<AlertChannel>
{
    public void Configure(EntityTypeBuilder<AlertChannel> b) =>
        b.ToTable("alert_channels", t => t.HasCheckConstraint("ck_alert_channels_kind", "kind IN ('email','webhook')"));
}

internal sealed class AlertDeliveryConfig : IEntityTypeConfiguration<AlertDelivery>
{
    public void Configure(EntityTypeBuilder<AlertDelivery> b)
    {
        b.ToTable("alert_deliveries");
        b.HasOne<AlertChannel>().WithMany().HasForeignKey(x => x.ChannelId);
        b.HasOne<SecurityEvent>().WithMany().HasForeignKey(x => x.SecurityEventId);
        b.HasIndex(x => x.NextAttemptAt).HasFilter("status = 'pending'");
        b.HasIndex(x => new { x.ChannelId, x.CreatedAt });
    }
}

internal static class AlertDeliveries
{
    /// <summary>The same alert type on the same device goes to a channel at most once in this window, so a noisy device cannot flood inboxes.</summary>
    public static readonly TimeSpan QuietPeriod = TimeSpan.FromMinutes(15);
    public const int MaxAttempts = 8;

    /// <summary>Adds deliveries for a new alert to the caller's DbContext: saved in the same SaveChanges as the alert itself.</summary>
    public static async Task EnqueueAsync(RdcDbContext db, SecurityEvent e, CancellationToken ct)
    {
        var since = e.CreatedAt - QuietPeriod;
        foreach (var c in await db.Set<AlertChannel>().AsNoTracking().Where(c => c.Enabled).ToListAsync(ct))
        {
            if (e.Severity < c.MinSeverity) continue;
            if (await db.Set<AlertDelivery>().Where(d => d.ChannelId == c.Id && d.CreatedAt >= since)
                    .Join(db.Set<SecurityEvent>(), d => d.SecurityEventId, x => x.Id, (d, x) => x).AnyAsync(x => x.Type == e.Type && x.DeviceId == e.DeviceId, ct)) continue;
            db.Set<AlertDelivery>().Add(new AlertDelivery { ChannelId = c.Id, SecurityEventId = e.Id, CreatedAt = e.CreatedAt, NextAttemptAt = e.CreatedAt });
        }
    }
}

/// <summary>Webhook targets are chosen by tenants, so the server must not be usable to reach its own network (SSRF).</summary>
internal static class PublicHttp
{
    public const string Client = "alerts";

    /// <summary>https on port 443 to a host name, without credentials in the URL. The address is checked again at connect time.</summary>
    public static Uri? Parse(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.IsDefaultPort && u.UserInfo.Length == 0
        && u.HostNameType == UriHostNameType.Dns && u.Host.Contains('.', StringComparison.Ordinal) && url!.Length <= 1000 ? u : null;

    public static bool IsPublic(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (IPAddress.IsLoopback(a)) return false;
        var b = a.GetAddressBytes();
        if (a.AddressFamily == AddressFamily.InterNetwork)
            return !(b[0] is 0 or 10 or 127 or >= 224 || (b[0] == 100 && b[1] is >= 64 and <= 127) || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 192 && b[1] == 0 && b[2] is 0 or 2)
                || (b[0] == 198 && b[1] is 18 or 19) || (b[0] == 198 && b[1] == 51 && b[2] == 100) || (b[0] == 203 && b[1] == 0 && b[2] == 113));
        // Global unicast 2000::/3 only, minus the ranges that embed or tunnel IPv4 (2001::/23 incl. Teredo, 6to4) and documentation.
        return (b[0] & 0xE0) == 0x20 && !(b[0] == 0x20 && b[1] == 0x02) && !(b[0] == 0x20 && b[1] == 0x01 && (b[2] is 0 or 1 || (b[2] == 0x0D && b[3] == 0xB8)));
    }

    public static SocketsHttpHandler Handler() => new()
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(10), PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = async (ctx, ct) =>
        {
            // Resolve, check, then connect to the checked address: a second lookup could answer differently (DNS rebinding).
            var addresses = (await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct)).Where(IsPublic).ToArray();
            if (addresses.Length == 0) throw new HttpRequestException("target_not_public");
            var s = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await s.ConnectAsync(addresses, ctx.DnsEndPoint.Port, ct);
                return new NetworkStream(s, ownsSocket: true);
            }
            catch
            {
                s.Dispose();
                throw;
            }
        },
    };
}

/// <summary>Sends pending alert deliveries: at least once, with growing delays, then gives up and shows the error in the console.</summary>
internal sealed partial class AlertDeliveryWorker(IServiceScopeFactory scopes, IHttpClientFactory http, IOptions<SmtpOptions> smtp, TimeProvider clock,
    ILogger<AlertDeliveryWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15), clock);
        do
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { LogFailed(log, ex); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal Task RunOnceAsync(CancellationToken ct) => TenantScopes.ForEachTenantAsync(scopes, RunForTenantAsync, ct);

    private async Task RunForTenantAsync(IServiceProvider sp, CancellationToken ct)
    {
        var db = sp.GetRequiredService<RdcDbContext>();
        var now = clock.GetUtcNow();
        List<AlertDelivery> batch;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            // Claim first (a lease in next_attempt_at), send outside the transaction: another instance skips these rows.
            batch = await db.Set<AlertDelivery>().FromSql($"""
                SELECT * FROM alert_deliveries WHERE status = 'pending' AND next_attempt_at <= {now} ORDER BY next_attempt_at LIMIT 50 FOR UPDATE SKIP LOCKED
                """).ToListAsync(ct);
            foreach (var d in batch)
            {
                d.Attempts++;
                d.NextAttemptAt = now + TimeSpan.FromSeconds(Math.Max(120, Math.Min(30 * Math.Pow(2, d.Attempts), 3600)));
            }
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        if (batch.Count == 0) return;

        var tenant = sp.GetRequiredService<TenantContext>().Required;
        var org = (await sp.GetRequiredService<ITenants>().GetAsync(tenant, ct))?.DisplayName ?? "";
        var ids = batch.Select(d => d.SecurityEventId).ToList();
        var events = await db.Set<SecurityEvent>().AsNoTracking().Where(e => ids.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct);
        var assets = await sp.GetRequiredService<IDeviceRegistry>().AssetIdsAsync(events.Values.Where(e => e.DeviceId is not null).Select(e => e.DeviceId!.Value).Distinct().ToList(), ct);
        var channels = await db.Set<AlertChannel>().AsNoTracking().ToDictionaryAsync(c => c.Id, ct);
        foreach (var d in batch)
        {
            var c = channels[d.ChannelId];
            var e = d.SecurityEventId is { } id ? events[id] : null;
            string? error;
            if (!c.Enabled) error = "channel_disabled";
            else
            {
                var message = Message(org, e, e?.DeviceId is { } dev ? assets.GetValueOrDefault(dev) : null);
                try { error = c.Kind == "email" ? await EmailAsync(c, message, ct) : await WebhookAsync(sp, tenant, c, d, message, ct); }
                catch (Exception ex) when (ex is SmtpException or HttpRequestException or IOException or CryptographicException
                    || (ex is OperationCanceledException && !ct.IsCancellationRequested))
                {
                    error = ex is HttpRequestException { Message: "target_not_public" } or { InnerException.Message: "target_not_public" } ? "target_not_public"
                        : ex is SmtpException s ? $"smtp_{Snake.ToSnake(s.StatusCode.ToString())}" : "unreachable";
                }
            }
            if (error is null) { d.Status = DeliveryStatus.Delivered; d.DeliveredAt = clock.GetUtcNow(); }
            else
            {
                d.LastError = error;
                d.LastErrorAt = clock.GetUtcNow();
                if (d.Attempts >= AlertDeliveries.MaxAttempts || !c.Enabled) d.Status = DeliveryStatus.Dead;
            }
            await db.SaveChangesAsync(ct);
        }
    }

    internal sealed record Mail(string Subject, string Text, JsonObject? Alert, string Organisation);

    /// <summary>Type, severity, device reference and time only. Details (and never a position) stay in the console.</summary>
    private static Mail Message(string org, SecurityEvent? e, string? asset)
    {
        if (e is null) return new Mail("Devisafe Everywhere: test message", $"This is a test of alert delivery for {org}. No action is needed.", null, org);
        var type = Snake.ToSnake(e.Type.ToString());
        var severity = Snake.ToSnake(e.Severity.ToString());
        var words = type.Replace('_', ' ');
        var on = asset is null ? "" : $" on {asset}";
        return new Mail($"[{severity}] {words}{on}",
            string.Create(CultureInfo.InvariantCulture, $"{org}: {words}{on}.\r\nSeverity: {severity}\r\nRaised: {e.CreatedAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC\r\n\r\nOpen the Alerts page in Devisafe Everywhere to see the details and respond. An alert describes what was reported; it does not prove intent."),
            new JsonObject
            {
                ["id"] = e.Id.ToString(), ["type"] = type, ["severity"] = severity, ["device_id"] = e.DeviceId?.ToString(), ["asset_id"] = asset, ["raised_at"] = e.CreatedAt,
            }, org);
    }

    private async Task<string?> EmailAsync(AlertChannel c, Mail m, CancellationToken ct)
    {
        var o = smtp.Value;
        if (!o.Configured) return "email_not_configured";
        using var mail = new MailMessage(new MailAddress(o.From!, "Devisafe Everywhere"), new MailAddress(c.Target))
        {
            // Asset ids are tenant text: a line break would be refused by MailMessage and block the alert, so drop control characters.
            Subject = new string(m.Subject.Where(ch => !char.IsControl(ch)).ToArray()), Body = m.Text,
        };
        using var client = o.PickupDirectory is { Length: > 0 } dir
            ? new SmtpClient { DeliveryMethod = SmtpDeliveryMethod.SpecifiedPickupDirectory, PickupDirectoryLocation = dir }
            : new SmtpClient(o.Host, o.Port) { EnableSsl = o.UseTls, Credentials = o.User is null ? null : new NetworkCredential(o.User, o.Password) };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await client.SendMailAsync(mail, timeout.Token);
        return null;
    }

    private async Task<string?> WebhookAsync(IServiceProvider sp, Guid tenant, AlertChannel c, AlertDelivery d, Mail m, CancellationToken ct)
    {
        if (PublicHttp.Parse(c.Target) is not { } url) return "invalid_target";
        var secret = Encoding.UTF8.GetString(await sp.GetRequiredService<IKms>().DecryptAsync(KeyRef.Tenant(KeyPurpose.SecretWrap, tenant), c.SecretWrapped!, ct));
        // "text" is what chat tools that accept simple incoming webhooks display.
        var body = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["delivery_id"] = d.Id.ToString(), ["kind"] = m.Alert is null ? "test" : "alert", ["organisation"] = m.Organisation, ["text"] = m.Alert is null ? m.Text : m.Subject, ["alert"] = m.Alert,
        }.ToJsonString());
        var ts = clock.GetUtcNow().ToUnixTimeSeconds();
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(body) { Headers = { ContentType = new("application/json") } } };
        req.Headers.Add(ErpSignature.TimestampHeader, ts.ToString(CultureInfo.InvariantCulture));
        req.Headers.Add(ErpSignature.SignatureHeader, ErpSignature.Sign(secret, ts, "POST", url.PathAndQuery, body));
        using var res = await http.CreateClient(PublicHttp.Client).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        return res.IsSuccessStatusCode ? null : $"http_{(int)res.StatusCode}";
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Alert delivery failed")]
    private static partial void LogFailed(ILogger logger, Exception ex);
}

internal static class AlertChannelEndpoints
{
    private const int MaxChannels = 20;

    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/v1/alert-channels").WithTags("Security");
        g.MapGet("", List).Produces<List<AlertChannelDto>>().RequirePermission(Permission.SystemConfig)
            .WithSummary("Where alerts are sent outside the console, with the state of recent deliveries.");
        g.MapPost("", Create).Produces<AlertChannelCreatedDto>(201).ProducesProblem(400).ProducesProblem(409).RequirePermission(Permission.SystemConfig).RequireStepUp()
            .WithSummary("Add an email address or an https webhook. Webhook calls are signed like ERP calls (docs/erp/events.md); the secret is shown once.");
        g.MapPost("/{id:guid}/disable", Disable).Produces<AlertChannelDto>().ProducesProblem(400).ProducesProblem(404).RequirePermission(Permission.SystemConfig);
        g.MapPost("/{id:guid}/test", Test).Produces(202).ProducesProblem(404).ProducesProblem(409).RequirePermission(Permission.SystemConfig)
            .WithSummary("Queue a test message; the result appears in the channel list within about 15 seconds.");
    }

    private static string Shown(AlertChannel c) => c.Kind == "email" ? c.Target : new Uri(c.Target).GetLeftPart(UriPartial.Authority) + "/…";

    private static async Task<AlertChannelDto> DtoAsync(RdcDbContext db, AlertChannel c, CancellationToken ct)
    {
        var d = db.Set<AlertDelivery>().AsNoTracking().Where(x => x.ChannelId == c.Id);
        var lastError = await d.Where(x => x.LastErrorAt != null).OrderByDescending(x => x.LastErrorAt).Select(x => new { x.LastError, x.LastErrorAt }).FirstOrDefaultAsync(ct);
        return new AlertChannelDto(c.Id, c.Kind, c.Name, Shown(c), Snake.ToSnake(c.MinSeverity.ToString()), c.Enabled, c.CreatedAt,
            await d.CountAsync(x => x.Status == DeliveryStatus.Pending, ct), await d.MaxAsync(x => x.DeliveredAt, ct), lastError?.LastError, lastError?.LastErrorAt);
    }

    private static async Task<IResult> List(RdcDbContext db, CancellationToken ct)
    {
        var result = new List<AlertChannelDto>();
        foreach (var c in await db.Set<AlertChannel>().AsNoTracking().OrderByDescending(c => c.Enabled).ThenBy(c => c.CreatedAt).Take(100).ToListAsync(ct))
            result.Add(await DtoAsync(db, c, ct));
        return TypedResults.Ok(result);
    }

    private static async Task<IResult> Create(CreateAlertChannelRequest req, RdcDbContext db, IKms kms, IAuditLog audit, ActorContext actor, TenantContext tenant,
        IOptions<SmtpOptions> smtp, TimeProvider clock, CancellationToken ct)
    {
        if ((req.Reason?.Trim().Length ?? 0) < 10) return Problems.Of(400, "reason_required", "Give a reason of at least 10 characters.");
        if (string.IsNullOrWhiteSpace(req.Name) || req.Name.Length > 100) return Problems.Of(400, "invalid_name");
        if (!Enum.TryParse<Severity>(Snake.ToPascal(req.MinSeverity ?? ""), out var min) || !Enum.IsDefined(min)) return Problems.Of(400, "invalid_severity", "low | medium | high | critical");
        string target;
        switch (req.Kind)
        {
            case "email":
                if (!smtp.Value.Configured) return Problems.Of(409, "email_not_configured", "No mail server is set up on this installation (Smtp settings).");
                if (!MailAddress.TryCreate(req.Target?.Trim(), out var mail) || mail.Address != req.Target!.Trim() || mail.Address.Length > 254)
                    return Problems.Of(400, "invalid_target", "Enter one email address.");
                target = mail.Address;
                break;
            case "webhook":
                if (PublicHttp.Parse(req.Target) is not { } url) return Problems.Of(400, "invalid_target", "Enter a public https:// address with a host name.");
                target = url.AbsoluteUri;
                break;
            default: return Problems.Of(400, "invalid_kind", "email | webhook");
        }
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.Set<AlertChannel>().CountAsync(c => c.Enabled, ct) >= MaxChannels) return Problems.Of(409, "too_many_channels", $"At most {MaxChannels} active channels.");
        var secret = req.Kind == "webhook" ? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)) : null;
        var c = new AlertChannel
        {
            Kind = req.Kind, Name = req.Name.Trim(), Target = target, MinSeverity = min, CreatedBy = actor.UserId ?? Guid.Empty, CreatedAt = clock.GetUtcNow(),
            SecretWrapped = secret is null ? null : await kms.EncryptAsync(KeyRef.Tenant(KeyPurpose.SecretWrap, tenant.Required), Encoding.UTF8.GetBytes(secret), ct),
        };
        db.Set<AlertChannel>().Add(c);
        await db.SaveChangesAsync(ct);
        await audit.AppendAsync(new AuditEntry("alert_channel.created", "alert_channel", c.Id.ToString(),
            After: new JsonObject { ["kind"] = c.Kind, ["name"] = c.Name, ["target"] = Shown(c), ["min_severity"] = Snake.ToSnake(min.ToString()) }, Reason: req.Reason!.Trim()), ct);
        await tx.CommitAsync(ct);
        return TypedResults.Created($"/v1/alert-channels/{c.Id}", new AlertChannelCreatedDto(await DtoAsync(db, c, ct), secret));
    }

    private static async Task<IResult> Disable(Guid id, AlertChannelActionRequest req, RdcDbContext db, IAuditLog audit, CancellationToken ct)
    {
        if ((req.Reason?.Trim().Length ?? 0) < 10) return Problems.Of(400, "reason_required", "Give a reason of at least 10 characters.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var c = await db.Set<AlertChannel>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (c is null) return Problems.Of(404, "alert_channel_not_found");
        if (c.Enabled)
        {
            c.Enabled = false;
            await db.SaveChangesAsync(ct);
            await audit.AppendAsync(new AuditEntry("alert_channel.disabled", "alert_channel", id.ToString(), Reason: req.Reason!.Trim()), ct);
        }
        await tx.CommitAsync(ct);
        return TypedResults.Ok(await DtoAsync(db, c, ct));
    }

    private static async Task<IResult> Test(Guid id, RdcDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var c = await db.Set<AlertChannel>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (c is null) return Problems.Of(404, "alert_channel_not_found");
        if (!c.Enabled) return Problems.Of(409, "alert_channel_disabled");
        var now = clock.GetUtcNow();
        if (await db.Set<AlertDelivery>().AnyAsync(d => d.ChannelId == id && d.SecurityEventId == null && d.Status == DeliveryStatus.Pending, ct))
            return Problems.Of(409, "test_pending", "A test message is already on its way.");
        db.Set<AlertDelivery>().Add(new AlertDelivery { ChannelId = id, CreatedAt = now, NextAttemptAt = now });
        await db.SaveChangesAsync(ct);
        return TypedResults.Accepted((string?)null);
    }
}
