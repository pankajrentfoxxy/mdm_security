using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rdc.Agent.Core;

/// <summary>Signed manifest from GET /v1/agents/update (ADR-0019). Trusted only after <see cref="UpdateVerifier.Check"/>.</summary>
public sealed record UpdateManifest(string Kind, Guid ReleaseId, string Version, string Sha256, long SizeBytes, string? DowngradeFrom);

public sealed record UpdateOffer(JsonObject Manifest, string PackagePath);

public sealed record UpdateReport(Guid ReleaseId, string Outcome, string? FromVersion, string? Detail);

public static class UpdateVerifier
{
    /// <summary>
    /// Signature by a pinned update key (from enrollment), then the version rule: an upgrade must be newer; a rollback is accepted only
    /// when it names the exact version this device runs (so an old signed manifest cannot be replayed to downgrade anyone else).
    /// </summary>
    public static (UpdateManifest? Manifest, string? Reason) Check(JsonObject m, IReadOnlyList<SigningKey>? keys, string currentVersion)
    {
        if (keys is not { Count: > 0 }) return (null, "no_update_keys");
        if (m["key_id"] is not JsonValue kv || !kv.TryGetValue<string>(out var keyId) || keys.FirstOrDefault(k => k.KeyId == keyId) is not { } key)
            return (null, "unknown_key");
        if (!CommandValidator.VerifySignature(m, key)) return (null, "bad_signature");
        string? S(string n) => m[n] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        if (S("kind") is not ("upgrade" or "rollback") || !Guid.TryParse(S("release_id"), out var id) || S("sha256") is not { Length: 64 } sha
            || m["size_bytes"] is not JsonValue sz || !sz.TryGetValue<long>(out var size) || !Version.TryParse(S("version"), out var v)
            || !Version.TryParse(currentVersion, out var current))
            return (null, "malformed_manifest");
        var manifest = new UpdateManifest(S("kind")!, id, S("version")!, sha, size, S("downgrade_from"));
        if (manifest.Kind == "upgrade" && v <= current) return (null, "not_newer");
        if (manifest.Kind == "rollback" && (manifest.DowngradeFrom != currentVersion || v >= current)) return (null, "rollback_not_for_this_version");
        return (manifest, null);
    }

    public static bool PackageMatches(UpdateManifest m, byte[] package) =>
        package.LongLength == m.SizeBytes && Convert.ToHexStringLower(SHA256.HashData(package)) == m.Sha256;
}

/// <summary>Installs a package and decides whether the agent came back healthy. Real: msiexec + service checks; tests: fakes.</summary>
public interface IInstaller
{
    /// <summary>Exit code 0 (or 3010, reboot required) = installed.</summary>
    int Install(string packagePath);
    /// <summary>Waits (up to the health window) for the service to run and heartbeat successfully after <paramref name="since"/>.</summary>
    bool Healthy(DateTimeOffset since);
}

public static class UpdateRunner
{
    /// <summary>
    /// install → health check → on failure, reinstall the last good package. Outcomes: installed, failed (nothing to roll back to, or the
    /// rollback failed too) or rolled_back. A package that does not match its manifest is never run.
    /// </summary>
    public static UpdateReport Apply(IInstaller installer, UpdateManifest m, string package, string? lastGood, string fromVersion, TimeProvider clock)
    {
        if (!UpdateVerifier.PackageMatches(m, File.ReadAllBytes(package)))
            return new UpdateReport(m.ReleaseId, "failed", fromVersion, "package hash mismatch");
        var started = clock.GetUtcNow();
        var code = installer.Install(package);
        if (code is 0 or 3010 && installer.Healthy(started)) return new UpdateReport(m.ReleaseId, "installed", fromVersion, null);
        var why = code is 0 or 3010 ? "agent unhealthy after install" : $"msiexec exit {code}";
        if (lastGood is null || !File.Exists(lastGood)) return new UpdateReport(m.ReleaseId, "failed", fromVersion, why + "; no previous package to roll back to");
        var back = clock.GetUtcNow();
        var rc = installer.Install(lastGood);
        return rc is 0 or 3010 && installer.Healthy(back)
            ? new UpdateReport(m.ReleaseId, "rolled_back", fromVersion, why)
            : new UpdateReport(m.ReleaseId, "failed", fromVersion, why + $"; rollback failed (exit {rc})");
    }
}

/// <summary>
/// Signed tamper events (service_stopped, watchdog_restart, safe_mode_boot, agent_uninstalled, ...) kept on disk until the backend accepts
/// them: a device in Safe Mode or offline reports later, with the original time.
/// </summary>
public sealed class PendingEvents(string path)
{
    public void Add(JsonObject signedEvent)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var all = Load();
        if (all.Count >= 200) all.RemoveAt(0); // bounded: oldest dropped first
        all.Add(signedEvent);
        Save(all);
    }

    public List<JsonObject> Load()
    {
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<List<JsonObject>>(File.ReadAllText(path)) ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>Sends in order; stops at the first network failure. A 4xx is dropped (the backend will never accept it).</summary>
    public async Task<int> FlushAsync(RdcClient api, CancellationToken ct)
    {
        var all = Load();
        var sent = 0;
        foreach (var e in all.ToList())
        {
            try { await api.SecurityEventAsync(e, ct); }
            catch (RdcApiException x) when (x.Status is >= 400 and < 500 && x.Status != 401) { }
            all.Remove(e);
            sent++;
            Save(all);
        }
        return sent;
    }

    private void Save(List<JsonObject> all)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(all));
        File.Move(tmp, path, overwrite: true);
    }
}

public static class TamperEvents
{
    public static JsonObject Create(Guid deviceId, string type, string reason, DateTimeOffset at, Func<byte[], byte[]> sign)
    {
        return AgentMessages.Sign(new JsonObject
        {
            ["event_id"] = Guid.NewGuid().ToString(), ["device_id"] = deviceId.ToString(), ["type"] = type, ["occurred_at"] = AgentMessages.Time(at),
            ["command_id"] = null, ["key_id"] = null, ["reason"] = reason.Length <= 200 ? reason : reason[..200],
        }, sign);
    }
}

/// <summary>Hand-off from the service to RdcUpdater.exe, and the file names both sides use under the data folder.</summary>
public sealed record PendingUpdate(JsonObject Manifest, string Package, string FromVersion)
{
    public const string StateFile = "state.json";
    public const string HeartbeatOkFile = "heartbeat-ok.txt";
    public const string UpdateFolder = "updates";
    public const string PendingFile = "pending.json";
    public const string ResultFile = "result.json";
    public const string LastGoodFile = "last-good.msi";
}
