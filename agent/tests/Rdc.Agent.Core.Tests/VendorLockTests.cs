using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Rdc.Agent.Core;
using Rdc.Platform.Crypto;

namespace Rdc.Agent.Core.Tests;

/// <summary>M3 verify list, device logic (ADR-0022). The Windows parts (credential provider, reboot, Safe Mode) are in docs/runbooks/vm-vendor-lock-test.md.</summary>
/// <summary>Like FakeTimeProvider, but it may be set backwards: that is what clock-tamper tests need.</summary>
internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
    public void SetUtcNow(DateTimeOffset t) => _now = t;
}

public sealed class VendorLockTests : IDisposable
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-10T08:00:00Z", CultureInfo.InvariantCulture);
    private readonly ManualClock _clock = new(T0);
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly Guid _lock = Guid.CreateVersion7();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rdc-lock-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static JsonObject Display() => new() { ["vendor_name"] = "Acme Rentals", ["reason_category"] = "non_payment", ["support_contact"] = "+91 80 1234 5678" };

    private LockEngine Locked()
    {
        var e = new LockEngine(_key, _clock);
        e.ApplyVendorLock(_lock, Display());
        return e;
    }

    private string Code(UnlockCodes.Kind kind, int counter, int hours = 0, Guid? lockId = null) =>
        UnlockCodes.Generate(_key, kind, kind == UnlockCodes.Kind.Recovery ? null : lockId ?? _lock, counter, hours);

    [Fact]
    public void Codes_have_a_check_digit_so_typos_are_caught_before_counting_as_a_guess()
    {
        var code = Code(UnlockCodes.Kind.Permanent, 1);
        Assert.Equal(11, code.Length);
        Assert.Equal(code, UnlockCodes.Normalise(UnlockCodes.Display(code)));
        var typo = code[..3] + (char)('0' + (code[3] - '0' + 1) % 10) + code[4..];
        Assert.Null(UnlockCodes.Normalise(typo));
        Assert.Null(UnlockCodes.Normalise("12345"));
    }

    [Fact]
    public void The_correct_code_unlocks_offline_and_used_wrong_device_and_wrong_lock_codes_fail()
    {
        var e = Locked();
        Assert.True(e.IsRestricted(e.Now()));
        Assert.Equal(CodeOutcome.Invalid, e.TryCode(Code(UnlockCodes.Kind.Permanent, 1, lockId: Guid.NewGuid())).Outcome); // wrong lock
        Assert.Equal(CodeOutcome.Invalid, e.TryCode(UnlockCodes.Generate(RandomNumberGenerator.GetBytes(32), UnlockCodes.Kind.Permanent, _lock, 1)).Outcome); // wrong device
        var ok = e.TryCode(UnlockCodes.Display(Code(UnlockCodes.Kind.Permanent, 1)));
        Assert.Equal(CodeOutcome.Unlocked, ok.Outcome);
        Assert.Equal("kind:permanent;counter:1", LockEvents.CodeReason(ok.Match!));
        Assert.False(e.IsRestricted(e.Now()));

        // A new lock: codes issued for the previous one never work for it.
        e.ApplyVendorLock(Guid.CreateVersion7(), Display());
        Assert.Equal(CodeOutcome.Invalid, e.TryCode(Code(UnlockCodes.Kind.Permanent, 1)).Outcome);
    }

    [Fact]
    public void Temporary_codes_expire_and_restriction_returns()
    {
        var e = Locked();
        Assert.Equal(CodeOutcome.TemporarilyUnlocked, e.TryCode(Code(UnlockCodes.Kind.Temporary, 1, 2)).Outcome);
        Assert.False(e.Tick().Restricted);
        _clock.Advance(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(1));
        Assert.True(e.Tick().Restricted);
        Assert.Equal(CodeOutcome.Invalid, e.TryCode(Code(UnlockCodes.Kind.Temporary, 1, 2)).Outcome); // single use
        Assert.Equal(CodeOutcome.Unlocked, e.TryCode(Code(UnlockCodes.Kind.Permanent, 2)).Outcome);
    }

    [Fact]
    public void Five_wrong_codes_back_off_15_minutes_doubling_up_to_24_hours_and_the_clock_cannot_be_wound_back()
    {
        var e = Locked();
        var wrong = Code(UnlockCodes.Kind.Permanent, 1, lockId: Guid.NewGuid());
        for (var i = 0; i < 4; i++) Assert.Equal(CodeOutcome.Invalid, e.TryCode(wrong).Outcome);
        var fifth = e.TryCode(wrong);
        Assert.Equal(CodeOutcome.BackedOff, fifth.Outcome);
        Assert.True(fifth.EnteredBackoff);
        Assert.Equal(T0 + TimeSpan.FromMinutes(15), fifth.RetryAt);
        // Even the right code is refused during back-off.
        Assert.Equal(CodeOutcome.BackedOff, e.TryCode(Code(UnlockCodes.Kind.Permanent, 1)).Outcome);

        // Setting the clock back does not shorten it (high-water mark).
        _clock.Advance(TimeSpan.FromMinutes(10));
        e.Now();
        _clock.SetUtcNow(T0 - TimeSpan.FromDays(1));
        Assert.Equal(CodeOutcome.BackedOff, e.TryCode(Code(UnlockCodes.Kind.Permanent, 1)).Outcome);

        _clock.SetUtcNow(T0 + TimeSpan.FromMinutes(16));
        Assert.Equal(TimeSpan.FromMinutes(30), e.TryCode(wrong).RetryAt - e.Now());
        var expected = new[] { 60, 120, 240, 480, 960, 1440, 1440 };
        foreach (var minutes in expected)
        {
            _clock.Advance(TimeSpan.FromHours(25));
            var r = e.TryCode(wrong);
            Assert.Equal(TimeSpan.FromMinutes(minutes), r.RetryAt - e.Now());
        }
        _clock.Advance(TimeSpan.FromHours(25));
        Assert.Equal(CodeOutcome.Unlocked, e.TryCode(Code(UnlockCodes.Kind.Permanent, 1)).Outcome);
        Assert.Equal(0, e.State.Failures);
    }

    [Fact]
    public void Check_in_deadline_warns_restricts_after_N_days_offline_and_clears_on_reconnect()
    {
        var e = new LockEngine(_key, _clock);
        e.RecordContact(null);
        e.SetCheckinDeadline(7);
        _clock.Advance(TimeSpan.FromDays(4) + TimeSpan.FromHours(1)); // 71 h left
        Assert.Equal(72, e.Tick().WarnHoursLeft);
        Assert.Null(e.Tick().WarnHoursLeft);
        _clock.Advance(TimeSpan.FromDays(2)); // 23 h left
        Assert.Equal(24, e.Tick().WarnHoursLeft);
        _clock.Advance(TimeSpan.FromHours(23) + TimeSpan.FromMinutes(1));
        var t = e.Tick();
        Assert.True(t.Restricted);
        Assert.True(t.CheckinJustRestricted);
        Assert.Equal("checkin_overdue", t.Reason);

        // Winding the clock back does not lift it; reconnecting does.
        _clock.SetUtcNow(T0);
        Assert.True(e.Tick().Restricted);
        e.RecordContact(T0 + TimeSpan.FromDays(7.1));
        Assert.False(e.Tick().Restricted);
    }

    [Fact]
    public void A_vendor_lock_stays_after_reconnecting_and_a_recovery_code_ends_everything()
    {
        var e = Locked();
        e.SetCheckinDeadline(7);
        e.RecordContact(null);
        Assert.True(e.Tick().Restricted); // check-in clears only the check-in restriction
        var rec = e.TryCode(UnlockCodes.Generate(_key, UnlockCodes.Kind.Recovery, null, 1));
        Assert.Equal(CodeOutcome.Unlocked, rec.Outcome);
        Assert.Equal(UnlockCodes.Kind.Recovery, rec.Match!.Kind);
        Assert.False(e.Tick().Restricted);
    }

    [Fact]
    public void State_survives_a_restart_and_an_edited_state_file_is_detected()
    {
        var path = Path.Combine(_dir, "lock.json");
        var e = Locked();
        e.TryCode(Code(UnlockCodes.Kind.Permanent, 9, lockId: Guid.NewGuid()));
        e.Save(path);

        var restarted = new LockEngine(_key, _clock);
        Assert.True(restarted.Load(path));
        Assert.True(restarted.IsRestricted(restarted.Now()));
        Assert.Equal(1, restarted.State.Failures);

        File.WriteAllText(path, File.ReadAllText(path).Replace("\"failures\":1", "\"failures\":0", StringComparison.Ordinal));
        var tampered = new LockEngine(_key, _clock);
        Assert.False(tampered.Load(path));
        tampered.FailClosed("state_tampered");
        Assert.True(tampered.IsRestricted(tampered.Now()));
        Assert.Equal(CodeOutcome.Unlocked, tampered.TryCode(UnlockCodes.Generate(_key, UnlockCodes.Kind.Recovery, null, 1)).Outcome);
    }

    [Fact]
    public void The_kill_switch_needs_a_platform_signature_and_a_newer_sequence()
    {
        using var platform = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var keys = new[] { new SigningKey("plat-1", "ES256", Convert.ToBase64String(platform.ExportSubjectPublicKeyInfo()), T0.AddDays(-1), null) };
        JsonObject Statement(int seq, bool active, ECDsa signer)
        {
            var o = new JsonObject { ["kind"] = "lock_kill_switch", ["seq"] = seq, ["active"] = active, ["issued_at"] = "2026-12-10T08:00:00Z", ["key_id"] = "plat-1" };
            o["signature"] = Convert.ToBase64String(signer.SignData(Encoding.UTF8.GetBytes(Jcs.Canonicalize(o.ToJsonString())), HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence));
            return o;
        }
        var e = Locked();
        using var attacker = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.False(e.ApplyKillSwitch(Statement(1, true, attacker), keys));
        Assert.True(e.IsRestricted(e.Now()));
        Assert.True(e.ApplyKillSwitch(Statement(1, true, platform), keys));
        Assert.False(e.IsRestricted(e.Now()));
        Assert.False(e.ApplyKillSwitch(Statement(1, false, platform), keys)); // replayed sequence
        Assert.True(e.ApplyKillSwitch(Statement(2, false, platform), keys));
        Assert.True(e.IsRestricted(e.Now())); // lock kept while the switch was on, enforced again after
    }
}
