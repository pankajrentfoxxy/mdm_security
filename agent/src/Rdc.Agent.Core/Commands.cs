using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rdc.Platform.Crypto;

namespace Rdc.Agent.Core;

/// <summary>Why the agent refused a command. Each maps to the security_event type it reports (shared/protocol/security-event.v1).</summary>
public enum Rejection
{
    None,
    SignatureMismatch,
    WrongDeviceRejected,
    ClockSkew,
    ExpiredRejected,
    ReplayRejected,
    UnknownTypeRejected,
    StalePolicyRejected,
}

/// <summary>A command envelope that passed every check (ADR-0010).</summary>
public sealed record CommandEnvelope(Guid CommandId, Guid CorrelationId, string Type, JsonObject Payload, int PolicyVersion, string Nonce,
    DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt, string KeyId);

public sealed record Verdict(Rejection Rejection, string? Reason, Guid? CommandId, string? KeyId, CommandEnvelope? Command)
{
    public bool Accepted => Rejection == Rejection.None;
}

/// <summary>
/// Validates a signed command before anything else happens (spec "Agent validation"). Order matters: nothing from an unsigned or
/// mis-signed envelope is trusted, so signature comes first; replay is checked against the persisted journal.
/// </summary>
public sealed class CommandValidator(IReadOnlyList<SigningKey> pinnedKeys, Guid deviceId, string certThumbprint, CommandJournal journal,
    TimeProvider clock)
{
    public static readonly IReadOnlySet<string> KnownTypes =
        new HashSet<string>(StringComparer.Ordinal) { "session_lock", "show_notice", "refresh_inventory", "refresh_policy", "collect_health", "rotate_certificate",
            "vendor_lock", "vendor_unlock", "set_checkin_deadline", "lost_mode_on", "lost_mode_off", "locate_now",
            "wipe_return_sanitisation", "wipe_stolen", "wipe_customer_requested" };

    /// <summary>issued_at may be at most this far in the agent's future.</summary>
    public static readonly TimeSpan MaxFutureSkew = TimeSpan.FromMinutes(5);

    public Verdict Validate(JsonObject envelope, int? appliedPolicyVersion)
    {
        string? Str(string n) => envelope[n] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        Guid? commandId = Guid.TryParse(Str("command_id"), out var cid) ? cid : null;
        var keyId = Str("key_id");
        Verdict Reject(Rejection r, string reason) => new(r, reason, commandId, keyId, null);

        // 1. Signature with a pinned key that is valid now.
        var now = clock.GetUtcNow();
        var key = pinnedKeys.FirstOrDefault(k => k.KeyId == keyId && k.NotBefore <= now + MaxFutureSkew && (k.NotAfter is null || k.NotAfter > now));
        if (key is null) return Reject(Rejection.SignatureMismatch, "unknown_key");
        if (!VerifySignature(envelope, key)) return Reject(Rejection.SignatureMismatch, "bad_signature");

        // 2. Signed fields, now trusted for meaning.
        if (commandId is null || !Guid.TryParse(Str("correlation_id"), out var correlationId) || !Guid.TryParse(Str("device_id"), out var target)
            || Str("type") is not { } type || Str("nonce") is not { Length: >= 16 } nonce || Str("cert_thumbprint") is not { } thumb
            || !TryTime(Str("issued_at"), out var issuedAt) || !TryTime(Str("expires_at"), out var expiresAt)
            || envelope["policy_version"] is not JsonValue pv || !pv.TryGetValue<int>(out var policyVersion)
            || envelope["payload"] is not JsonObject payload)
            return Reject(Rejection.SignatureMismatch, "malformed_envelope");

        if (target != deviceId || !string.Equals(thumb, certThumbprint, StringComparison.OrdinalIgnoreCase))
            return Reject(Rejection.WrongDeviceRejected, target != deviceId ? "device_id" : "cert_thumbprint");
        if (issuedAt > now + MaxFutureSkew) return Reject(Rejection.ClockSkew, "issued_in_future");
        if (expiresAt <= now) return Reject(Rejection.ExpiredRejected, "expired");
        if (journal.Seen(commandId.Value, nonce)) return Reject(Rejection.ReplayRejected, "command_or_nonce_seen");
        if (!KnownTypes.Contains(type)) return Reject(Rejection.UnknownTypeRejected, "unknown_type");
        if (appliedPolicyVersion is { } applied && policyVersion < applied) return Reject(Rejection.StalePolicyRejected, "older_policy_version");

        return new Verdict(Rejection.None, null, commandId, keyId,
            new CommandEnvelope(commandId.Value, correlationId, type, payload, policyVersion, nonce, issuedAt, expiresAt, keyId!));
    }

    private static bool TryTime(string? s, out DateTimeOffset t) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out t);

    internal static bool VerifySignature(JsonObject envelope, SigningKey key)
    {
        if (envelope["signature"] is not JsonValue sv || !sv.TryGetValue<string>(out var sigText)) return false;
        try
        {
            var sig = Convert.FromBase64String(sigText);
            var unsigned = envelope.DeepClone().AsObject();
            unsigned.Remove("signature");
            using var ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(key.PublicKeySpki), out _);
            return ec.VerifyData(Encoding.UTF8.GetBytes(Jcs.Canonicalize(unsigned.ToJsonString())), sig, HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception e) when (e is FormatException or CryptographicException or JsonException)
        {
            return false;
        }
    }
}

/// <summary>
/// Persisted replay cache and execute-at-most-once journal. An entry is written before the receipt is sent and kept until a day
/// after the command's expiry (past which the expiry check refuses it anyway). The stored signed result is re-sent until acknowledged.
/// </summary>
public sealed class CommandJournal
{
    public enum Status { Received, Executing, Done }

    public sealed record Entry(Guid CommandId, string Nonce, DateTimeOffset ExpiresAt, Status Status, JsonObject? Result, bool ResultAcked);

    private readonly string _path;
    private readonly TimeProvider _clock;
    private readonly Dictionary<Guid, Entry> _entries;
    private readonly Lock _gate = new();

    public CommandJournal(string path, TimeProvider clock)
    {
        _path = path;
        _clock = clock;
        _entries = File.Exists(path)
            ? (JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path), Wire.Json) ?? []).ToDictionary(e => e.CommandId)
            : [];
    }

    public bool Seen(Guid commandId, string nonce)
    {
        lock (_gate) return _entries.ContainsKey(commandId) || _entries.Values.Any(e => e.Nonce == nonce);
    }

    public Entry? Get(Guid commandId)
    {
        lock (_gate) return _entries.GetValueOrDefault(commandId);
    }

    public IReadOnlyList<Entry> UnackedResults()
    {
        lock (_gate) return _entries.Values.Where(e => e is { Status: Status.Done, ResultAcked: false, Result: not null }).ToList();
    }

    public void Put(Entry e)
    {
        lock (_gate)
        {
            _entries[e.CommandId] = e;
            var cutoff = _clock.GetUtcNow() - TimeSpan.FromDays(1);
            foreach (var old in _entries.Values.Where(x => x.ExpiresAt < cutoff && (x.ResultAcked || x.Status != Status.Done)).ToList())
                _entries.Remove(old.CommandId);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_entries.Values.ToList(), Wire.Json));
            File.Move(tmp, _path, overwrite: true);
        }
    }
}

/// <summary>Outcome of executing one command. Codes: docs/api/failure-codes.md.</summary>
/// <param name="ShownAt">show_notice only: when the notice window appeared on screen.</param>
public sealed record ExecutionResult(bool Executed, string ResultCode, string? Detail = null, DateTimeOffset? ShownAt = null)
{
    public static readonly ExecutionResult Ok = new(true, "ok");
    public static ExecutionResult Fail(string code, string? detail = null) => new(false, code, detail);
}

/// <summary>Builds device-signed messages: signature = device key over JCS of every other field.</summary>
public static class AgentMessages
{
    public static string Time(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public static JsonObject Sign(JsonObject o, Func<byte[], byte[]> sign)
    {
        o.Remove("signature");
        o["signature"] = Convert.ToBase64String(sign(Encoding.UTF8.GetBytes(Jcs.Canonicalize(o.ToJsonString()))));
        return o;
    }

    public static JsonObject Receipt(Guid commandId, Guid deviceId, DateTimeOffset at, Func<byte[], byte[]> sign) => Sign(new JsonObject
    {
        ["command_id"] = commandId.ToString(), ["device_id"] = deviceId.ToString(), ["kind"] = "receipt", ["at"] = Time(at),
    }, sign);

    public static JsonObject Result(Guid commandId, Guid deviceId, ExecutionResult r, DateTimeOffset at, Func<byte[], byte[]> sign)
    {
        var o = new JsonObject
        {
            ["command_id"] = commandId.ToString(), ["device_id"] = deviceId.ToString(), ["kind"] = "result",
            ["outcome"] = r.Executed ? "executed" : "failed", ["result_code"] = r.ResultCode, ["detail"] = r.Detail, ["at"] = Time(at),
        };
        if (r.ShownAt is { } shown) o["shown_at"] = Time(shown);
        return Sign(o, sign);
    }

    public static JsonObject NoticeDismissed(Guid commandId, Guid deviceId, DateTimeOffset at, Func<byte[], byte[]> sign) => Sign(new JsonObject
    {
        ["command_id"] = commandId.ToString(), ["device_id"] = deviceId.ToString(), ["kind"] = "notice_dismissed", ["at"] = Time(at),
    }, sign);

    public static JsonObject SecurityEvent(Guid deviceId, Verdict v, DateTimeOffset at, Func<byte[], byte[]> sign) => Sign(new JsonObject
    {
        ["event_id"] = Guid.NewGuid().ToString(), ["device_id"] = deviceId.ToString(),
        ["type"] = JsonNamingPolicy.SnakeCaseLower.ConvertName(v.Rejection.ToString()), ["occurred_at"] = Time(at),
        ["command_id"] = v.CommandId?.ToString(), ["key_id"] = v.KeyId is { Length: <= 100 } k ? k : null, ["reason"] = v.Reason,
    }, sign);
}

/// <summary>
/// One pass over polled envelopes: validate → journal → signed receipt (409 = do not execute) → execute once → signed result.
/// Refusals are reported as signed security events. Shared by the Windows service and the simulator.
/// </summary>
public sealed class CommandProcessor(RdcClient api, CommandValidator validator, CommandJournal journal, Guid deviceId, Func<byte[], byte[]> sign,
    Func<CommandEnvelope, CancellationToken, Task<ExecutionResult>> execute, TimeProvider clock)
{
    public async Task<IReadOnlyList<Verdict>> ProcessAsync(IReadOnlyList<JsonObject> envelopes, int? appliedPolicyVersion, CancellationToken ct)
    {
        await ResendResultsAsync(ct);
        var verdicts = new List<Verdict>();
        foreach (var env in envelopes)
        {
            var v = validator.Validate(env, appliedPolicyVersion);
            verdicts.Add(v);
            if (!v.Accepted)
            {
                // A receipt that never reached the backend makes it redeliver the same command: retry that receipt, it is not a replay.
                if (v.Rejection == Rejection.ReplayRejected && v.CommandId is { } id && journal.Get(id) is { Status: CommandJournal.Status.Received } pending
                    && env["nonce"]?.GetValue<string>() == pending.Nonce)
                {
                    await DeliverAsync(pending, ct);
                    continue;
                }
                await api.SecurityEventAsync(AgentMessages.SecurityEvent(deviceId, v, clock.GetUtcNow(), sign), ct);
                continue;
            }
            var c = v.Command!;
            var entry = new CommandJournal.Entry(c.CommandId, c.Nonce, c.ExpiresAt, CommandJournal.Status.Received, null, false);
            journal.Put(entry); // before the receipt: from here on this command id can never run twice
            await DeliverAsync(entry, ct, c);
        }
        return verdicts;
    }

    private async Task DeliverAsync(CommandJournal.Entry entry, CancellationToken ct, CommandEnvelope? command = null)
    {
        try
        {
            await api.CommandReceiptAsync(entry.CommandId, AgentMessages.Receipt(entry.CommandId, deviceId, clock.GetUtcNow(), sign), ct);
        }
        catch (RdcApiException e) when (e.Status == 409)
        {
            journal.Put(entry with { Status = CommandJournal.Status.Done, ResultAcked = true }); // cancelled or expired: never execute
            return;
        }
        if (command is null) return; // retried receipt for a command whose envelope we no longer hold: it will expire server-side

        journal.Put(entry with { Status = CommandJournal.Status.Executing });
        ExecutionResult r;
        try { r = await execute(command, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { r = ExecutionResult.Fail("internal_error", e.GetType().Name); }
        var result = AgentMessages.Result(entry.CommandId, deviceId, r, clock.GetUtcNow(), sign);
        journal.Put(entry with { Status = CommandJournal.Status.Done, Result = result });
        await ResendResultsAsync(ct);
    }

    /// <summary>Results not yet acknowledged (offline, crash) are re-sent; the backend treats re-sends idempotently.</summary>
    public async Task ResendResultsAsync(CancellationToken ct)
    {
        foreach (var e in journal.UnackedResults())
        {
            try
            {
                await api.CommandResultAsync(e.CommandId, e.Result!, ct);
            }
            catch (RdcApiException ex) when (ex.Status is >= 400 and < 500 and not 401) { } // backend refused for good (e.g. 404): stop retrying
            journal.Put(e with { ResultAcked = true });
        }
    }
}
