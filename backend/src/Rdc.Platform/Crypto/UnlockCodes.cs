using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Rdc.Platform.Crypto;

/// <summary>
/// Vendor Lock unlock codes (ADR-0022). One implementation, compiled into the backend (issuer) and the agent (offline verifier).
/// <list type="bullet">
/// <item>K_dev = HKDF-SHA256(tenant UnlockRoot, info = <see cref="DeviceKeyInfo"/>), 32 bytes, sent to the agent over mTLS at enrollment.</item>
/// <item>code = 10 digits of HMAC-SHA256(K_dev, message) + 1 Luhn check digit. The message binds kind, lock id, counter and validity.</item>
/// <item>Single use: the agent accepts a counter only above the last one it used, within <see cref="CounterWindow"/>.</item>
/// <item>Recovery codes (technician) are bound to the device, not a lock, and end any restriction.</item>
/// </list>
/// </summary>
public static class UnlockCodes
{
    public enum Kind { Permanent, Temporary, Recovery }

    public const int MaxTemporaryHours = 72;
    /// <summary>How many unused codes may be issued ahead of the last used one and still be accepted offline.</summary>
    public const int CounterWindow = 20;
    public const int KeyLength = 32;

    public static byte[] DeviceKeyInfo(Guid deviceId) => Encoding.UTF8.GetBytes("rdc-unlock-v1:" + deviceId.ToString("D"));

    private static string Message(Kind kind, Guid? lockId, int counter, int validHours) => kind switch
    {
        Kind.Recovery => string.Create(CultureInfo.InvariantCulture, $"rdc-recovery-v1|{counter}"),
        Kind.Permanent => string.Create(CultureInfo.InvariantCulture, $"rdc-unlock-v1|{lockId:D}|{counter}|p|0"),
        _ => string.Create(CultureInfo.InvariantCulture, $"rdc-unlock-v1|{lockId:D}|{counter}|t|{validHours}"),
    };

    /// <summary>11 digits. <paramref name="lockId"/> is required except for recovery codes; validHours 1–72 for temporary codes only.</summary>
    public static string Generate(byte[] deviceKey, Kind kind, Guid? lockId, int counter, int validHours = 0)
    {
        if (kind != Kind.Recovery && lockId is null) throw new ArgumentException("lockId required", nameof(lockId));
        if (kind == Kind.Temporary && validHours is < 1 or > MaxTemporaryHours) throw new ArgumentOutOfRangeException(nameof(validHours));
        if (counter < 1) throw new ArgumentOutOfRangeException(nameof(counter));
        var mac = HMACSHA256.HashData(deviceKey, Encoding.UTF8.GetBytes(Message(kind, lockId, counter, kind == Kind.Temporary ? validHours : 0)));
        // 2^64 / 10^10: modulo bias below 1e-9.
        var digits = (BinaryPrimitives.ReadUInt64BigEndian(mac) % 10_000_000_000UL).ToString("D10", CultureInfo.InvariantCulture);
        return digits + Luhn(digits);
    }

    /// <summary>"1234 5678 901": how codes are shown and read out.</summary>
    public static string Display(string code) => $"{code[..4]} {code[4..8]} {code[8..]}";

    /// <summary>Digits only, 11 long, valid check digit; anything else is null (a typo, not a guess).</summary>
    public static string? Normalise(string? input)
    {
        if (input is null) return null;
        var d = new string(input.Where(c => c is not (' ' or '-')).ToArray());
        if (d.Length != 11 || !d.All(char.IsAsciiDigit)) return null;
        return Luhn(d[..10]) == d[10] ? d : null;
    }

    public sealed record Match(Kind Kind, int Counter, int ValidHours);

    /// <summary>
    /// Offline check. Tries unlock counters above <paramref name="lastUnlockCounter"/> for the current lock and recovery counters above
    /// <paramref name="lastRecoveryCounter"/>, each within the window. Constant-time compare per candidate.
    /// </summary>
    public static Match? Verify(byte[] deviceKey, string normalisedCode, Guid? lockId, int lastUnlockCounter, int lastRecoveryCounter)
    {
        var given = Encoding.ASCII.GetBytes(normalisedCode);
        bool Eq(string candidate) => CryptographicOperations.FixedTimeEquals(given, Encoding.ASCII.GetBytes(candidate));
        Match? found = null;
        if (lockId is { } id)
            for (var c = lastUnlockCounter + 1; c <= lastUnlockCounter + CounterWindow; c++)
            {
                if (Eq(Generate(deviceKey, Kind.Permanent, id, c))) found ??= new Match(Kind.Permanent, c, 0);
                for (var h = 1; h <= MaxTemporaryHours; h++)
                    if (Eq(Generate(deviceKey, Kind.Temporary, id, c, h))) found ??= new Match(Kind.Temporary, c, h);
            }
        for (var c = lastRecoveryCounter + 1; c <= lastRecoveryCounter + CounterWindow; c++)
            if (Eq(Generate(deviceKey, Kind.Recovery, null, c))) found ??= new Match(Kind.Recovery, c, 0);
        return found;
    }

    private static char Luhn(string digits)
    {
        var sum = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var d = digits[digits.Length - 1 - i] - '0';
            if (i % 2 == 0) { d *= 2; if (d > 9) d -= 9; }
            sum += d;
        }
        return (char)('0' + (10 - sum % 10) % 10);
    }
}
