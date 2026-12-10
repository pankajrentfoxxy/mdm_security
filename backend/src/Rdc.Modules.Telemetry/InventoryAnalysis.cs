using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Rdc.Modules.Telemetry;

/// <summary>One alert the inventory implies. Type is a security_events type (snake_case); details are codes and hardware ids only.</summary>
internal sealed record Finding(string Type, JsonObject Details, string DedupeKey);

/// <summary>A component as compared: class (disk, memory, battery, baseboard, nic), a stable key and a human label.</summary>
internal sealed record ComponentKey(string Class, string Key, string Label);

internal sealed record ComponentChange(string Class, string Change, string Label);

/// <summary>
/// Pure comparison of an inventory v2 payload against the component baseline and the previous snapshot (ADR-0018). Detection only:
/// nothing here, or anything that consumes it, ever queues a command.
/// </summary>
internal static class InventoryAnalysis
{
    /// <summary>Normalised components. Items without a serial fall back to model/size or slot/capacity, which still catches most swaps.</summary>
    public static List<ComponentKey> Keys(JsonNode? components)
    {
        var list = new List<ComponentKey>();
        if (components is not JsonObject c) return list;
        foreach (var d in Items(c, "disks"))
        {
            var size = Gb(d["size_bytes"]);
            list.Add(Str(d, "serial") is { } s
                ? new("disk", "disk:" + s.ToUpperInvariant(), $"{Str(d, "model") ?? "Disk"} {size} (serial {s})")
                : new("disk", $"disk:?{Str(d, "model")}|{d["size_bytes"]}", $"{Str(d, "model") ?? "Disk"} {size} (no serial)"));
        }
        foreach (var m in Items(c, "memory"))
        {
            var size = Gb(m["capacity_bytes"]);
            list.Add(Str(m, "serial") is { } s
                ? new("memory", "memory:" + s.ToUpperInvariant(), $"{size} RAM in {Str(m, "slot") ?? "slot ?"} (serial {s})")
                : new("memory", $"memory:?{Str(m, "slot")}|{m["capacity_bytes"]}", $"{size} RAM in {Str(m, "slot") ?? "slot ?"} (no serial)"));
        }
        foreach (var b in Items(c, "batteries"))
            list.Add(Str(b, "serial") is { } s
                ? new("battery", "battery:" + s.ToUpperInvariant(), $"Battery (serial {s})")
                : new("battery", $"battery:?{b["design_capacity_mwh"]}", $"Battery {b["design_capacity_mwh"]} mWh (no serial)"));
        if (c["baseboard"] is JsonObject bb && Str(bb, "serial") is { } bs)
            list.Add(new("baseboard", "baseboard:" + bs.ToUpperInvariant(), $"Motherboard {Str(bb, "product")} (serial {bs})"));
        foreach (var n in c["nic_ids"]?.AsArray() ?? [])
            if (n?.GetValue<string>() is { } id) list.Add(new("nic", "nic:" + id, $"Built-in network adapter {id[..8]}"));
        return list;
    }

    public static List<ComponentChange> Diff(JsonNode? baseline, JsonNode? current)
    {
        var before = Keys(baseline).GroupBy(k => k.Key).ToDictionary(g => g.Key, g => g.First());
        var after = Keys(current).GroupBy(k => k.Key).ToDictionary(g => g.Key, g => g.First());
        // A class missing entirely from this report was not read (e.g. battery data not ready just after boot), not removed.
        // ponytail: so removing the only battery goes unreported; a swap still shows as removed + added.
        var reported = after.Values.Select(a => a.Class).ToHashSet();
        return before.Where(b => !after.ContainsKey(b.Key) && reported.Contains(b.Value.Class)).Select(b => new ComponentChange(b.Value.Class, "removed", b.Value.Label))
            .Concat(after.Where(a => !before.ContainsKey(a.Key)).Select(a => new ComponentChange(a.Value.Class, "added", a.Value.Label)))
            .OrderBy(x => x.Class, StringComparer.Ordinal).ThenBy(x => x.Change, StringComparer.Ordinal).ThenBy(x => x.Label, StringComparer.Ordinal).ToList();
    }

    /// <summary>Same set of changes → same hash, so a lasting change alerts once, not on every inventory.</summary>
    public static string DiffHash(IEnumerable<ComponentChange> changes) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', changes.Select(c => $"{c.Class}|{c.Change}|{c.Label}")))));

    /// <summary>Posture and health transitions between the previous snapshot (v1 or v2) and the current one. A first snapshot raises nothing.</summary>
    public static List<Finding> Transitions(JsonNode? previous, JsonNode current)
    {
        var found = new List<Finding>();
        if (previous is null) return found;

        var wasOn = Volumes(previous).Where(v => v.Value == "on").Select(v => v.Key).ToHashSet();
        foreach (var (mount, state) in Volumes(current))
            if (state == "off" && wasOn.Contains(mount))
                found.Add(new("bitlocker_off", new JsonObject { ["mount_point"] = mount, ["before"] = "on", ["after"] = "off" }, $"bitlocker:{mount}"));

        if (Str(previous, "secure_boot") == "enabled" && Str(current, "secure_boot") == "disabled")
            found.Add(new("secure_boot_off", new JsonObject { ["before"] = "enabled", ["after"] = "disabled" }, "secure_boot"));

        Toggle(found, previous, current, "defender_realtime", "defender_off");
        Toggle(found, previous, current, "firewall", "firewall_off");

        foreach (var field in new[] { "domain_joined", "entra_joined", "mdm_enrolled" })
        {
            var b = previous[field]?.ToString();
            var a = current[field]?.ToString();
            if (b is not null && a is not null && b != a)
                found.Add(new("join_state_changed", new JsonObject { ["field"] = field, ["before"] = b, ["after"] = a }, $"{field}:{a}"));
        }

        // Health: only when it becomes failing, so a worn battery alerts once.
        var failingBefore = FailingDisks(previous);
        foreach (var (key, label) in FailingDisks(current))
            if (!failingBefore.ContainsKey(key))
                found.Add(new("disk_health_failing", new JsonObject { ["disk"] = label }, "disk_health:" + key));
        var wornBefore = WornBatteries(previous);
        foreach (var (key, pct) in WornBatteries(current))
            if (!wornBefore.ContainsKey(key))
                found.Add(new("battery_health_failing", new JsonObject { ["battery"] = key, ["capacity_percent"] = pct }, "battery_health:" + key));
        return found;
    }

    /// <summary>Full charge below this share of design capacity counts as worn (common laptop battery replacement threshold).</summary>
    internal const double WornBatteryRatio = 0.5;

    private static void Toggle(List<Finding> found, JsonNode previous, JsonNode current, string field, string type)
    {
        if (previous["posture"]?[field]?.GetValue<string>() == "on" && current["posture"]?[field]?.GetValue<string>() == "off")
            found.Add(new(type, new JsonObject { ["before"] = "on", ["after"] = "off" }, field));
    }

    private static Dictionary<string, string> Volumes(JsonNode inv) =>
        (inv["bitlocker_volumes"]?.AsArray() ?? []).OfType<JsonObject>()
            .Where(v => Str(v, "mount_point") is not null).GroupBy(v => Str(v, "mount_point")!)
            .ToDictionary(g => g.Key, g => Str(g.First(), "protection") ?? "unknown");

    private static Dictionary<string, string> FailingDisks(JsonNode inv) =>
        Items(inv["components"] as JsonObject, "disks").Where(d => Str(d, "health") is "warning" or "unhealthy")
            .GroupBy(d => Str(d, "serial") ?? $"{Str(d, "model")}|{d["size_bytes"]}")
            .ToDictionary(g => g.Key, g => $"{Str(g.First(), "model") ?? "Disk"} ({Str(g.First(), "health")})");

    private static Dictionary<string, int> WornBatteries(JsonNode inv)
    {
        var worn = new Dictionary<string, int>();
        foreach (var b in Items(inv["components"] as JsonObject, "batteries"))
        {
            if (b["design_capacity_mwh"]?.GetValue<int>() is not { } design || design <= 0 || b["full_charge_capacity_mwh"]?.GetValue<int>() is not { } full) continue;
            if (full < design * WornBatteryRatio) worn[Str(b, "serial") ?? "battery"] = (int)Math.Round(100.0 * full / design);
        }
        return worn;
    }

    private static IEnumerable<JsonObject> Items(JsonObject? c, string name) => (c?[name]?.AsArray() ?? []).OfType<JsonObject>();

    private static string? Str(JsonNode? o, string name) =>
        o?[name] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static string Gb(JsonNode? bytes) =>
        bytes is JsonValue v && v.TryGetValue<long>(out var b) ? (b / 1e9).ToString(b >= 100e9 ? "0" : "0.#", CultureInfo.InvariantCulture) + " GB" : "? GB";
}
