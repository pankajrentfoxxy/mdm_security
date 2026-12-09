using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rdc.Platform.Crypto;

namespace Rdc.Agent.Core;

/// <summary>
/// Restricted-mode state (ADR-0022). Kept in an ACL'd file under the data folder and MACed with K_dev, so an edited file is detected;
/// a missing or broken file while the registry says "restricted" stays restricted (fail closed for the lock, never for sign-in itself:
/// the credential provider's own failure falls back to normal sign-in and the agent re-locks).
/// </summary>
public sealed record LockState
{
    public Guid? LockId { get; init; }
    public JsonObject? Display { get; init; }
    public DateTimeOffset? AppliedAt { get; init; }
    /// <summary>Temporary unlock code: restriction suspended until then.</summary>
    public DateTimeOffset? TemporaryUntil { get; init; }
    public int LastUnlockCounter { get; init; }
    public int LastRecoveryCounter { get; init; }
    public int Failures { get; init; }
    public int BackoffLevel { get; init; }
    public DateTimeOffset? BackoffUntil { get; init; }

    public int? CheckinDeadlineDays { get; init; }
    /// <summary>Last successful server contact, in server-corrected time.</summary>
    public DateTimeOffset? LastContact { get; init; }
    /// <summary>Server time minus local time at the last contact.</summary>
    public TimeSpan ServerOffset { get; init; }
    public bool Warned72 { get; init; }
    public bool Warned24 { get; init; }
    public bool CheckinRestricted { get; init; }

    /// <summary>Highest time ever observed: a clock set backwards never shortens a deadline or a back-off.</summary>
    public DateTimeOffset HighWater { get; init; }

    public int KillSwitchSeq { get; init; }
    public bool KillSwitchActive { get; init; }

    public string? Mac { get; init; }
}

public enum CodeOutcome { Unlocked, TemporarilyUnlocked, Invalid, Typo, BackedOff, NotRestricted }

public sealed record CodeResult(CodeOutcome Outcome, UnlockCodes.Match? Match = null, DateTimeOffset? RetryAt = null, bool EnteredBackoff = false);

/// <summary>Warnings and transitions a check produced; the service turns them into notices, registry state and signed events.</summary>
public sealed record LockTick(bool Restricted, string? Reason, int? WarnHoursLeft, bool CheckinJustRestricted);

public sealed class LockEngine(byte[] deviceKey, TimeProvider clock)
{
    public const int FreeAttempts = 5;
    public static readonly TimeSpan FirstBackoff = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(24);

    public LockState State { get; private set; } = new();

    /// <summary>Clock-tamper-resistant now: server-corrected, never earlier than the high-water mark. Advances the mark.</summary>
    public DateTimeOffset Now()
    {
        var t = clock.GetUtcNow() + State.ServerOffset;
        if (t < State.HighWater) t = State.HighWater;
        State = State with { HighWater = t };
        return t;
    }

    public bool VendorLocked => State.LockId is not null;

    public bool IsRestricted(DateTimeOffset now) =>
        !State.KillSwitchActive && (VendorLocked || State.CheckinRestricted) && !(State.TemporaryUntil > now);

    public string? Reason => State.LockId is not null ? State.Display?["reason_category"]?.GetValue<string>() ?? "vendor_lock"
        : State.CheckinRestricted ? "checkin_overdue" : null;

    public void ApplyVendorLock(Guid lockId, JsonObject display)
    {
        var now = Now();
        if (State.LockId == lockId) return; // re-delivered
        State = State with
        {
            LockId = lockId, Display = display.DeepClone().AsObject(), AppliedAt = now, TemporaryUntil = null, LastUnlockCounter = 0,
            Failures = 0, BackoffLevel = 0, BackoffUntil = null,
        };
    }

    /// <summary>Online unlock (signed vendor_unlock). Only for the current lock; a check-in restriction stays until the device checks in.</summary>
    public bool EndVendorLock(Guid lockId)
    {
        if (State.LockId != lockId) return false;
        State = State with { LockId = null, Display = null, AppliedAt = null, TemporaryUntil = null };
        return true;
    }

    /// <summary>An unlock or recovery code typed on the lock tile. 5 wrong codes → 15 min back-off, doubling up to 24 h; success resets.</summary>
    public CodeResult TryCode(string input)
    {
        var now = Now();
        if (!VendorLocked && !State.CheckinRestricted) return new CodeResult(CodeOutcome.NotRestricted);
        if (State.BackoffUntil > now) return new CodeResult(CodeOutcome.BackedOff, RetryAt: State.BackoffUntil);
        var code = UnlockCodes.Normalise(input);
        var match = code is null ? null : UnlockCodes.Verify(deviceKey, code, State.LockId, State.LastUnlockCounter, State.LastRecoveryCounter);
        if (match is null)
        {
            var failures = State.Failures + 1;
            if (failures < FreeAttempts)
            {
                State = State with { Failures = failures };
                return new CodeResult(code is null ? CodeOutcome.Typo : CodeOutcome.Invalid);
            }
            var level = State.BackoffLevel + 1;
            var wait = TimeSpan.FromTicks(Math.Min(MaxBackoff.Ticks, FirstBackoff.Ticks * (1L << Math.Min(level - 1, 20))));
            State = State with { Failures = failures, BackoffLevel = level, BackoffUntil = now + wait };
            return new CodeResult(CodeOutcome.BackedOff, RetryAt: now + wait, EnteredBackoff: true);
        }
        var reset = State with { Failures = 0, BackoffLevel = 0, BackoffUntil = null };
        switch (match.Kind)
        {
            case UnlockCodes.Kind.Recovery:
                // Ends any restriction; the check-in clock restarts so the device is not restricted again straight away.
                State = reset with
                {
                    LastRecoveryCounter = match.Counter, LockId = null, Display = null, AppliedAt = null, TemporaryUntil = null,
                    CheckinRestricted = false, LastContact = now, Warned72 = false, Warned24 = false,
                };
                return new CodeResult(CodeOutcome.Unlocked, match);
            case UnlockCodes.Kind.Permanent:
                State = reset with { LastUnlockCounter = match.Counter, LockId = null, Display = null, AppliedAt = null, TemporaryUntil = null };
                return new CodeResult(CodeOutcome.Unlocked, match);
            default:
                State = reset with { LastUnlockCounter = match.Counter, TemporaryUntil = now + TimeSpan.FromHours(match.ValidHours) };
                return new CodeResult(CodeOutcome.TemporarilyUnlocked, match);
        }
    }

    public void SetCheckinDeadline(int? days) =>
        State = State with { CheckinDeadlineDays = days, Warned72 = false, Warned24 = false, CheckinRestricted = days is not null && State.CheckinRestricted };

    /// <summary>A successful check-in: records server time (if the response had one) and clears a check-in restriction.</summary>
    public void RecordContact(DateTimeOffset? serverTime)
    {
        var local = clock.GetUtcNow();
        var offset = serverTime is { } s && (s - local).Duration() > TimeSpan.FromMinutes(5) ? s - local : TimeSpan.Zero;
        State = State with { ServerOffset = offset };
        var now = Now();
        State = State with { LastContact = now, Warned72 = false, Warned24 = false, CheckinRestricted = false };
    }

    /// <summary>Run every minute or so. Warns at 72 h and 24 h before the deadline, then restricts with reason checkin_overdue.</summary>
    public LockTick Tick()
    {
        var now = Now();
        int? warn = null;
        var justRestricted = false;
        if (State.CheckinDeadlineDays is { } days && State.LastContact is { } last && !State.CheckinRestricted)
        {
            var left = last + TimeSpan.FromDays(days) - now;
            if (left <= TimeSpan.Zero)
            {
                State = State with { CheckinRestricted = true };
                justRestricted = true;
            }
            else if (left <= TimeSpan.FromHours(24) && !State.Warned24) { State = State with { Warned24 = true, Warned72 = true }; warn = 24; }
            else if (left <= TimeSpan.FromHours(72) && !State.Warned72) { State = State with { Warned72 = true }; warn = 72; }
        }
        if (State.TemporaryUntil is { } until && until <= now) State = State with { TemporaryUntil = null };
        return new LockTick(IsRestricted(now), Reason, warn, justRestricted);
    }

    /// <summary>Platform-signed kill-switch statement from the heartbeat. Only a newer sequence number with a valid signature counts.</summary>
    public bool ApplyKillSwitch(JsonObject? statement, IReadOnlyList<SigningKey>? platformKeys)
    {
        if (statement is null || platformKeys is null) return false;
        if (statement["kind"]?.GetValue<string>() != "lock_kill_switch" || statement["seq"] is not JsonValue sv || !sv.TryGetValue<int>(out var seq)
            || statement["active"] is not JsonValue av || !av.TryGetValue<bool>(out var active) || seq <= State.KillSwitchSeq) return false;
        var key = platformKeys.FirstOrDefault(k => k.KeyId == statement["key_id"]?.GetValue<string>());
        if (key is null || !CommandValidator.VerifySignature(statement, key)) return false;
        State = State with { KillSwitchSeq = seq, KillSwitchActive = active };
        return true;
    }

    // ---- persistence ----

    private string ComputeMac(LockState s) =>
        Convert.ToBase64String(HMACSHA256.HashData(deviceKey, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(s with { Mac = null }, Wire.Json))));

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(State with { Mac = ComputeMac(State) }, Wire.Json));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>False if the file exists but was edited or is unreadable: the caller treats that as tampering.</summary>
    public bool Load(string path)
    {
        if (!File.Exists(path)) return true;
        try
        {
            var s = JsonSerializer.Deserialize<LockState>(File.ReadAllText(path), Wire.Json);
            if (s is null || s.Mac is null || !CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(s.Mac), Convert.FromBase64String(ComputeMac(s))))
                return false;
            State = s with { Mac = null };
            return true;
        }
        catch (Exception e) when (e is JsonException or FormatException or IOException) { return false; }
    }

    /// <summary>Tampered state: keep a lock in place with no way to unlock but a recovery code (or an online unlock of a new lock).</summary>
    public void FailClosed(string reason) =>
        State = State with { LockId = State.LockId ?? Guid.Empty, Display = State.Display ?? new JsonObject { ["reason_category"] = reason } };
}

public static class LockEvents
{
    /// <summary>Signed lock event; command_id carries the lock id (shared/protocol/security-event.v1).</summary>
    public static JsonObject Create(Guid deviceId, string type, Guid? lockId, string reason, DateTimeOffset at, Func<byte[], byte[]> sign) =>
        AgentMessages.Sign(new JsonObject
        {
            ["event_id"] = Guid.NewGuid().ToString(), ["device_id"] = deviceId.ToString(), ["type"] = type, ["occurred_at"] = AgentMessages.Time(at),
            ["command_id"] = lockId is { } l && l != Guid.Empty ? l.ToString() : null, ["key_id"] = null, ["reason"] = reason.Length <= 200 ? reason : reason[..200],
        }, sign);

    public static string CodeReason(UnlockCodes.Match m) =>
        $"kind:{m.Kind.ToString().ToLowerInvariant()};counter:{m.Counter}" + (m.Kind == UnlockCodes.Kind.Temporary ? $";hours:{m.ValidHours}" : "");
}
