using System.Text.Json.Nodes;
using Rdc.Modules.Devices;
using Rdc.Modules.Telemetry;

namespace Rdc.UnitTests;

public sealed class M2Tests
{
    private static JsonObject Components(string ram = "R1", string disk = "D1") => new()
    {
        ["disks"] = new JsonArray(new JsonObject { ["serial"] = disk, ["model"] = "PM991", ["size_bytes"] = 256L, ["bus"] = "nvme", ["health"] = "healthy" }),
        ["memory"] = new JsonArray(new JsonObject { ["serial"] = ram, ["slot"] = "DIMM 1", ["capacity_bytes"] = 8L }),
        ["batteries"] = new JsonArray(),
        ["baseboard"] = null,
        ["nic_ids"] = new JsonArray(),
    };

    private static JsonObject Snapshot(string bitlocker = "on", string defender = "on", string secureBoot = "enabled", bool domain = false) => new()
    {
        ["secure_boot"] = secureBoot, ["domain_joined"] = domain, ["entra_joined"] = false, ["mdm_enrolled"] = false,
        ["bitlocker_volumes"] = new JsonArray(new JsonObject { ["mount_point"] = "C:", ["protection"] = bitlocker }),
        ["components"] = Components(),
        ["posture"] = new JsonObject { ["defender_realtime"] = defender, ["firewall"] = "on", ["safe_mode"] = false },
    };

    [Fact]
    public void Swapping_a_part_is_one_removal_and_one_addition_and_same_parts_diff_to_nothing()
    {
        Assert.Empty(InventoryAnalysis.Diff(Components(), Components()));
        var d = InventoryAnalysis.Diff(Components(), Components(ram: "R2"));
        Assert.Equal(2, d.Count);
        Assert.Contains(d, c => c.Class == "memory" && c.Change == "added");
        Assert.Contains(d, c => c.Class == "memory" && c.Change == "removed");
        Assert.Equal(InventoryAnalysis.DiffHash(d), InventoryAnalysis.DiffHash(InventoryAnalysis.Diff(Components(), Components(ram: "R2"))));
        Assert.NotEqual(InventoryAnalysis.DiffHash(d), InventoryAnalysis.DiffHash(InventoryAnalysis.Diff(Components(), Components(disk: "D2"))));
    }

    [Fact]
    public void A_part_class_missing_from_a_report_is_unread_not_removed()
    {
        // Real laptop (Phase S): battery data was not ready just after boot and the report listed no batteries.
        var withBattery = Components();
        withBattery["batteries"] = new JsonArray(new JsonObject { ["serial"] = "B1", ["design_capacity_mwh"] = 56047 });
        Assert.Empty(InventoryAnalysis.Diff(withBattery, Components()));
        var swapped = Components();
        swapped["batteries"] = new JsonArray(new JsonObject { ["serial"] = "B2", ["design_capacity_mwh"] = 56047 });
        Assert.Equal(2, InventoryAnalysis.Diff(withBattery, swapped).Count); // a real swap still alerts
    }

    [Fact]
    public void Only_regressions_raise_posture_findings_and_a_first_snapshot_raises_none()
    {
        Assert.Empty(InventoryAnalysis.Transitions(null, Snapshot(bitlocker: "off")));
        Assert.Empty(InventoryAnalysis.Transitions(Snapshot(bitlocker: "off"), Snapshot()));
        var f = InventoryAnalysis.Transitions(Snapshot(), Snapshot(bitlocker: "off", defender: "off", secureBoot: "disabled", domain: true));
        Assert.Equal(["bitlocker_off", "defender_off", "join_state_changed", "secure_boot_off"], f.Select(x => x.Type).Order().ToArray());
    }

    private static AgentRelease R(string v, string ring = "broad", string status = "active", string? rollback = null) =>
        new() { Version = v, Sha256 = "x", ObjectKey = "k", Manifest = "{}", Ring = ring, Status = status, RollbackManifest = rollback };

    [Fact]
    public void Planner_respects_rings_pins_and_kills()
    {
        List<AgentRelease> rs = [R("1.0.0"), R("1.1.0", "pilot"), R("1.2.0", "canary"), R("1.3.0", "broad", "paused")];
        Assert.Null(UpdatePlanner.Pick(rs, "broad", null, "1.0.0"));
        Assert.Equal("1.1.0", UpdatePlanner.Pick(rs, "pilot", null, "1.0.0")!.Value.Release.Version);
        Assert.Equal("1.2.0", UpdatePlanner.Pick(rs, "canary", null, "1.0.0")!.Value.Release.Version);
        Assert.Null(UpdatePlanner.Pick(rs, "canary", null, "not-a-version"));
        // Pinned: exactly that version, never past it, even in canary.
        Assert.Equal("1.1.0", UpdatePlanner.Pick(rs, "canary", "1.1.0", "1.0.0")!.Value.Release.Version);
        Assert.Null(UpdatePlanner.Pick(rs, "canary", "1.1.0", "1.1.0"));
        // A device on a killed build gets its rollback, whatever its ring.
        rs.Add(R("2.0.0", "canary", "killed", rollback: "{}"));
        var back = UpdatePlanner.Pick(rs, "broad", null, "2.0.0")!.Value;
        Assert.Equal(UpdatePlanner.OfferKind.Rollback, back.Kind);
        Assert.Null(UpdatePlanner.Pick(rs, "canary", "2.0.0", "1.0.0"));
    }
}
