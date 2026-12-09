using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using Rdc.Agent.Core;

namespace Rdc.Agent.Service;

/// <summary>
/// Vendor Lock on the device (ADR-0022). Owns the <see cref="LockEngine"/>, mirrors its state into HKLM\SOFTWARE\RentFoxxy\RDC\Lock for the
/// credential provider filter, answers unlock codes from the lock tile over a SYSTEM-only pipe, re-locks a session that is open while
/// restricted (raising lock_bypass_suspected), and shows check-in deadline warnings. Never touches user files.
/// </summary>
internal sealed partial class LockHost(AgentSettings settings, SessionBridge session, TimeProvider clock, ILogger<LockHost> log) : BackgroundService
{
    public const string LockKey = AgentSettings.RegistryPath + @"\Lock";
    public const string PipeName = "rdc-unlock";
    private const int VendorWarningSeconds = 300;

    private readonly Lock _gate = new();
    private LockEngine? _engine;
    private bool _enforced;
    private DateTimeOffset _lastBypassEvent;

    private string StatePath => Path.Combine(settings.DataDir, "lock.json");

    // ---- key and engine ----

    public static string ProtectKey(byte[] key, bool machineScope) =>
        Convert.ToBase64String(ProtectedData.Protect(key, null, machineScope ? DataProtectionScope.LocalMachine : DataProtectionScope.CurrentUser));

    private LockEngine? Engine()
    {
        lock (_gate)
        {
            if (_engine is not null) return _engine;
            if (AgentState.Load(settings.StatePath)?.UnlockKeyProtected is not { } p) return null;
            var key = ProtectedData.Unprotect(Convert.FromBase64String(p), null,
                settings.MachineScope ? DataProtectionScope.LocalMachine : DataProtectionScope.CurrentUser);
            var e = new LockEngine(key, clock);
            if (!e.Load(StatePath))
            {
                // Edited or unreadable state: stay restricted; only a recovery code (or an online unlock of a new lock) ends it.
                e.FailClosed("state_tampered");
                Raise("lock_bypass_suspected", null, "lock_state_tampered");
            }
            _engine = e;
            return e;
        }
    }

    private void Persist(LockEngine e)
    {
        e.Save(StatePath);
        WriteRegistry(e);
    }

    /// <summary>What the credential provider filter reads. Restricted=0 or a missing key means normal sign-in.</summary>
    private void WriteRegistry(LockEngine e)
    {
        if (!settings.MachineScope) return;
        using var k = Registry.LocalMachine.CreateSubKey(LockKey, writable: true);
        var now = e.Now();
        k.SetValue("Restricted", e.IsRestricted(now) ? 1 : 0, RegistryValueKind.DWord);
        k.SetValue("KillSwitch", e.State.KillSwitchActive ? 1 : 0, RegistryValueKind.DWord);
        var display = e.State.Display?.DeepClone().AsObject() ?? new JsonObject();
        display["reason_category"] ??= e.Reason;
        k.SetValue("Display", display.ToJsonString(), RegistryValueKind.String);
    }

    private void Raise(string type, Guid? lockId, string reason)
    {
        var state = AgentState.Load(settings.StatePath);
        if (state is null) return;
        try
        {
            using var key = DeviceKey.Open(state.KeyName, state.KeyProtection, settings.MachineScope);
            new PendingEvents(settings.PendingEventsPath).Add(LockEvents.Create(state.DeviceId, type, lockId, reason, clock.GetUtcNow(),
                d => key.SignData(d, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)));
        }
        catch (CryptographicException e) { LogEventFailed(log, type, e.Message); }
    }

    // ---- called by the heartbeat and command workers ----

    public void OnContact(JsonObject? killSwitch, IReadOnlyList<SigningKey>? platformKeys)
    {
        if (Engine() is not { } e) return;
        lock (_gate)
        {
            e.RecordContact(null);
            e.ApplyKillSwitch(killSwitch, platformKeys);
            Persist(e);
        }
    }

    public async Task<ExecutionResult> VendorLockAsync(CommandEnvelope c, CancellationToken ct)
    {
        if (!Guid.TryParse(c.Payload["lock_id"]?.GetValue<string>(), out var lockId) || lockId != c.CommandId
            || c.Payload["display"] is not JsonObject display)
            return ExecutionResult.Fail("invalid_payload");
        if (Engine() is not { } e) return ExecutionResult.Fail("unlock_key_missing", "Renew the certificate to receive the unlock key.");
        var vendor = display["vendor_name"]?.GetValue<string>() ?? "your vendor";
        // Prompt step 6: 5-minute warning to the signed-in user, then lock. No user signed in: restrict straight away.
        await session.LockAsync(c.CommandId, ct, VendorWarningSeconds, $"Save your work. This laptop will be restricted by {vendor}.");
        lock (_gate)
        {
            e.ApplyVendorLock(lockId, display);
            Persist(e);
        }
        _enforced = true;
        Raise("vendor_lock_applied", lockId, "applied");
        return ExecutionResult.Ok;
    }

    public ExecutionResult VendorUnlock(CommandEnvelope c)
    {
        if (!Guid.TryParse(c.Payload["lock_id"]?.GetValue<string>(), out var lockId)) return ExecutionResult.Fail("invalid_payload");
        if (Engine() is not { } e) return ExecutionResult.Fail("unlock_key_missing");
        lock (_gate)
        {
            var ended = e.EndVendorLock(lockId);
            Persist(e);
            return ended ? ExecutionResult.Ok : ExecutionResult.Ok with { Detail = "not_the_current_lock" };
        }
    }

    public ExecutionResult SetCheckinDeadline(CommandEnvelope c)
    {
        int? days = c.Payload["checkin_deadline_days"] is JsonValue v && v.TryGetValue<int>(out var d) ? d : null;
        if (days is not (null or (>= 7 and <= 60))) return ExecutionResult.Fail("invalid_payload");
        if (Engine() is not { } e) return ExecutionResult.Fail("unlock_key_missing");
        lock (_gate)
        {
            e.SetCheckinDeadline(days);
            e.RecordContact(null);
            Persist(e);
        }
        return ExecutionResult.Ok;
    }

    // ---- background: ticks, enforcement, unlock pipe ----

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var pipe = settings.MachineScope ? ServePipeAsync(ct) : Task.CompletedTask;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), clock);
        do
        {
            try { await TickAsync(ct); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException) { LogTickFailed(log, e.Message); }
        } while (await timer.WaitForNextTickAsync(ct));
        await pipe;
    }

    private async Task TickAsync(CancellationToken ct)
    {
        if (Engine() is not { } e) return;
        LockTick t;
        lock (_gate)
        {
            t = e.Tick();
            Persist(e);
        }
        if (t.CheckinJustRestricted) Raise("checkin_restricted", null, "checkin_overdue");
        if (t.WarnHoursLeft is { } h)
            await session.ShowNoticeAsync(Guid.NewGuid(),
                $"This laptop has not reached its vendor for a while. Connect it to the internet within {h} hours, or it will be restricted until it does.",
                e.State.Display?["support_contact"]?.GetValue<string>() ?? "your vendor", e.State.Display?["vendor_name"]?.GetValue<string>(), ct);
        if (!t.Restricted) { _enforced = false; return; }
        if (!settings.MachineScope || !ConsoleSessionUnlocked()) return;
        if (_enforced && clock.GetUtcNow() - _lastBypassEvent > TimeSpan.FromMinutes(10))
        {
            // Restricted, already enforced, and still someone is signed in and unlocked: the tile was bypassed or failed to load.
            _lastBypassEvent = clock.GetUtcNow();
            Raise("lock_bypass_suspected", e.State.LockId, "session_unlocked_while_restricted");
        }
        await session.LockAsync(Guid.NewGuid(), ct, _enforced ? 0 : 60, "This laptop is restricted by its vendor. Save your work.");
        _enforced = true;
    }

    private async Task ServePipeAsync(CancellationToken ct)
    {
        var security = new PipeSecurity();
        // LogonUI (and so the credential provider) runs as SYSTEM. Nobody else may try codes, so the back-off cannot be sidestepped.
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        while (!ct.IsCancellationRequested)
        {
            await using var pipe = NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
                1024, 1024, security);
            try
            {
                await pipe.WaitForConnectionAsync(ct);
                using var reader = new StreamReader(pipe, leaveOpen: true);
                await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                var line = await reader.ReadLineAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
                var code = line is null ? null : JsonNode.Parse(line)?["code"]?.GetValue<string>();
                await writer.WriteLineAsync(Answer(code ?? "").ToJsonString());
            }
            catch (Exception e) when (e is IOException or TimeoutException or System.Text.Json.JsonException) { LogPipe(log, e.Message); }
        }
    }

    internal JsonObject Answer(string input)
    {
        if (Engine() is not { } e) return Reply(false, "This laptop cannot check codes right now. Contact your vendor.");
        CodeResult r;
        Guid? lockId;
        lock (_gate)
        {
            lockId = e.State.LockId;
            r = e.TryCode(input);
            Persist(e);
        }
        string Local(DateTimeOffset t) => t.ToLocalTime().ToString("HH:mm", CultureInfo.CurrentCulture);
        switch (r.Outcome)
        {
            case CodeOutcome.Unlocked:
            case CodeOutcome.TemporarilyUnlocked:
                Raise("unlock_code_used", lockId, LockEvents.CodeReason(r.Match!));
                _enforced = false;
                return Reply(true, r.Outcome == CodeOutcome.Unlocked ? "Unlocked. You can sign in as usual."
                    : $"Unlocked until {Local(e.State.TemporaryUntil!.Value)}. You can sign in as usual.");
            case CodeOutcome.Typo:
                return Reply(false, "Check the code: it has 11 digits.");
            case CodeOutcome.BackedOff:
                if (r.EnteredBackoff) Raise("unlock_backoff", lockId, $"failures:{e.State.Failures};level:{e.State.BackoffLevel}");
                return Reply(false, $"Too many wrong codes. Try again after {Local(r.RetryAt!.Value)}.");
            case CodeOutcome.NotRestricted:
                return Reply(true, "This laptop is not restricted.");
            default:
                Raise("unlock_code_failed", lockId, $"failures:{e.State.Failures}");
                return Reply(false, $"That code is not valid for this laptop. {LockEngine.FreeAttempts - e.State.Failures % LockEngine.FreeAttempts} tries left before a wait.");
        }
    }

    private static JsonObject Reply(bool ok, string message) => new() { ["ok"] = ok, ["message"] = message };

    // ---- console session state ----

    private static bool ConsoleSessionUnlocked()
    {
        var session = WTSGetActiveConsoleSessionId();
        if (session == 0xFFFFFFFF) return false;
        if (!WTSQuerySessionInformationW(IntPtr.Zero, session, 25 /* WTSSessionInfoEx */, out var buf, out _)) return false;
        try
        {
            // WTSINFOEXW: DWORD Level; then the union (8-byte aligned: it holds LARGE_INTEGERs) WTSINFOEX_LEVEL1_W
            // { ULONG SessionId @8; WTS_CONNECTSTATE_CLASS SessionState @12; LONG SessionFlags @16; WCHAR WinStationName[33] @20; WCHAR UserName[21] @86 }
            var state = Marshal.ReadInt32(buf, 12);
            var flags = Marshal.ReadInt32(buf, 16);
            const int WTSActive = 0, WTS_SESSIONSTATE_UNLOCK = 1;
            var user = Marshal.PtrToStringUni(buf + 20 + 2 * 33);
            return state == WTSActive && flags == WTS_SESSIONSTATE_UNLOCK && !string.IsNullOrEmpty(user);
        }
        finally { WTSFreeMemory(buf); }
    }

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint WTSGetActiveConsoleSessionId();

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSQuerySessionInformationW(IntPtr server, uint sessionId, int infoClass, out IntPtr buffer, out int bytes);

    [LibraryImport("wtsapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial void WTSFreeMemory(IntPtr memory);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Lock tick failed: {Reason}")]
    private static partial void LogTickFailed(ILogger l, string reason);
    [LoggerMessage(Level = LogLevel.Warning, Message = "Unlock pipe: {Reason}")]
    private static partial void LogPipe(ILogger l, string reason);
    [LoggerMessage(Level = LogLevel.Error, Message = "Could not sign lock event {Type}: {Reason}")]
    private static partial void LogEventFailed(ILogger l, string type, string reason);
}
