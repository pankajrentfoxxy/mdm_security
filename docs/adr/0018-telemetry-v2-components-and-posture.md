# ADR-0018: Telemetry v2: components, posture and change alerts

Status: accepted (Phase M2). Extends ADR-0009 (v1 stays accepted; the backend takes v1 and v2). **Privacy review sign-off required before pilot.**

## Decision
- **Schema.** `shared/telemetry/inventory.v2.schema.json` = v1 plus two required objects. Unknown fields are still rejected.
  - `components`:
    - `disks`: serial, model, size, bus (nvme, sata, sas, other, unknown), health (healthy, warning, unhealthy, unknown). USB disks are left out: they come and go.
    - `memory`: serial, slot, capacity, manufacturer, part number.
    - `batteries`: serial, design and full-charge capacity, cycle count.
    - `baseboard`: manufacturer, product, serial.
    - `nic_ids`: HMAC-SHA256 of each physical PCI adapter's MAC, keyed with the device id. **The MAC itself never leaves the device**, and the same NIC gives different ids on different devices. This is pseudonymisation, not anonymisation: the backend knows the key, so a MAC could be brute-forced from its vendor prefix.
  - `posture`: Defender real-time (on, off, unknown), firewall (on only if every profile is on, GPO first), last Windows update installed, whether the signed-in user is a local admin (yes/no, never the name), last boot, Safe Mode.
  - Placeholder serials ("To Be Filled By O.E.M.", all zeros, "Default string") become null. A part without a serial is keyed by model + size or slot + capacity.
- **Baseline** (`component_baselines`, one per device, tenant table with RLS):
  - Taken from the first v2 inventory (`source = first_inventory`).
  - Replaced only by a person with `lifecycle_manage`, with a reason of at least 10 characters (`source = accepted`, audited `device.component_baseline_accepted`).
- **Change alerts.**
  - Each changed inventory is diffed against the baseline: parts added and removed per class.
  - `component_changed` (high) is raised **once per distinct difference** (hash of the diff kept in `last_alert_hash`). If the original parts come back, the hash resets.
- **Posture alerts** (previous snapshot → current, never on the first snapshot, only on a regression):
  - `bitlocker_off` per volume, `secure_boot_off`, `defender_off`, `firewall_off`: high.
  - `join_state_changed` (domain, Entra, other MDM): medium.
  - `disk_health_failing`, `battery_health_failing` (full charge < 50 % of design): low.
- **Alert workflow.** Alerts are open → acknowledged → resolved. Resolving needs a note of at least 10 characters. Both steps are audited. **An alert never queues a command**; it is a prompt for a person.
- **Offline too long.** Per-tenant `offline_alert_days` (default 3, 1–90). One `agent_missing` alert per offline period (dedupe key = last-seen time).

## Deviations
- **SMART attributes:** not collected. The agent reports Windows' own disk health (MSFT_PhysicalDisk HealthStatus), which is derived from SMART and needs no vendor tools.
- **Windows Update age:** taken from the newest installed hotfix date, not from the Update Agent API, so a pending reboot is not visible.

## Tests
- Unit: `Swapping_a_part_is_one_removal_and_one_addition_and_same_parts_diff_to_nothing`, `Only_regressions_raise_posture_findings_and_a_first_snapshot_raises_none`.
- Integration: `Swapped_ram_raises_one_component_alert_until_the_baseline_is_accepted`, `Posture_regressions_raise_alerts_that_can_be_acknowledged_and_resolved`.
- Agent: v2 schema validity, desktop without battery, NIC ids are keyed hashes, placeholder serials.
