# Phase M2 report: tamper, lifecycle, updates, hardening

## Built

### Telemetry v2, component baselines, posture alerts (ADR-0018)
- **Inventory v2** (`shared/telemetry/inventory.v2.schema.json`). The backend accepts v1 and v2; unknown fields are still rejected.
  - Components: disks (serial, bus, Windows health; USB left out), memory modules, batteries (design and full-charge capacity, cycles), baseboard.
  - Network cards: keyed hashes only. The MAC never leaves the device.
  - Posture: Defender real-time, firewall (all profiles), last Windows update, local-admin yes/no, last boot, Safe Mode.
- **Baseline.** The first v2 inventory becomes the baseline. A person with `lifecycle_manage` can accept a new one, with a reason; this is audited.
- **Change alert.** `component_changed` is raised once per distinct difference, and resets when the original parts come back.
- **Posture regression alerts:** `bitlocker_off`, `secure_boot_off`, `defender_off`, `firewall_off`, `join_state_changed`, `disk_health_failing`, `battery_health_failing`.
- **Alert workflow.** Open → acknowledged → resolved; resolving needs a note. List filters: status and minimum severity. Alerts never queue commands.
- **Offline too long.** Per-tenant `offline_alert_days` (default 3) raises one `agent_missing` per offline period.

### Tamper signals (ADR-0020)
- **Signed agent events:** `service_stopped` (an SCM stop; not a shutdown, not an update), `watchdog_restart`, `safe_mode_boot`, `agent_uninstalled`.
  - They are kept in an on-disk queue until the backend accepts them, so Safe Mode and offline periods are reported later with the original time.
- **Watchdog.** The service recreates the scheduled task `RentFoxxy\RDC Watchdog` (SYSTEM, every 5 min) at every start. The task starts a stopped service and re-enables a disabled one.
- **MSI:**
  - Safe Mode registration (Minimal and Network).
  - An uninstall custom action that reports `agent_uninstalled` and removes the task; it never blocks the uninstall.
  - Downgrades allowed, so rollback works.

### Lifecycle (ADR-0021)
- **Return:** dispatched → returned; closes the assignment.
- **Reimage:** revokes the certificate and cancels open commands. Re-enroll uses a new token.
- **Decommission:** a request (reason, sanitisation method, evidence reference), then verification by a different person with step-up.
  - The requester verifying gets 403 `same_person`; the DB check backs this.
  - Approval revokes the certificate, cancels commands, sets `decommissioned` and emits `device.decommissioned` to the ERP.
  - The verifier can send it back instead.

### Signed updater (ADR-0019)
- **Platform releases.**
  - Upload the MSI: the server checks it is an MSI, computes SHA-256, stores it and signs the manifest with the new KMS key `UpdateSigning`.
  - Rings canary → pilot → broad; pause and resume.
  - Kill: issues a signed rollback to the previous broad release.
  - Fleet halt pauses all updates.
  - Auto-pause after 3 failing devices.
- **Per device:** ring and pinned version.
- **Agent.**
  - Gets the update keys at enrollment and renewal.
  - Verifies the signature, the version rule (a rollback is accepted only for the exact version it replaces) and the package hash.
  - Hands off to `RdcUpdater.exe`: msiexec, a 10-minute health check (service running plus a fresh heartbeat), reinstall of the last good package, and a report.
  - Never retries a release that failed on that device.

### Hardening
- **Rate limits** (keyed on the verified tenant, device or IP), 429 `rate_limited` with `Retry-After`:
  - 600 admin writes and 120 command requests per tenant per minute;
  - 60 per device;
  - 120 public requests per IP.
- **Mass-action alert** (critical): 10 or more sensitive commands by one person within an hour.
- **Backup/restore runbook** and a new `RdcApi --verify-audit` CLI that recomputes every tenant's hash chain. The drill was run on the dev DB.

### Admin UI
- **Alerts page:** filters, acknowledge, resolve with note.
- **Device page:**
  - protection checklist (BitLocker, Secure Boot, TPM, Defender, firewall, local admin, Safe Mode), with text plus icon and never colour alone;
  - hardware baseline with the diff and *Accept current parts*;
  - lifecycle actions and the decommission request/verify panel;
  - agent update ring and pin.
- **Platform *Agent releases*:** upload, promote, pause, resume, kill, halt all.
- **Organisation:** offline alert days.

## Verified

| Check | Result | Evidence |
|---|---|---|
| Stopping or uninstalling the service raises an alert | Pass for the logic: events are signed, valid against the shared schema, survive on disk and are accepted by the backend (high, forwarded as tamper). **On Windows: pending** (VM human run) | Agent `Tamper_events_validate_against_the_shared_schema_and_survive_on_disk`; `docs/runbooks/vm-tamper-test.md` steps 3, 9 |
| Watchdog restores a stopped service | Built (task registration, start, re-enable, marker → `watchdog_restart`). **Not run on Windows here**: installing the service on this laptop is out of bounds | `vm-tamper-test.md` steps 3–4 |
| Swapped disk or RAM raises a component change alert | Pass through the API with a v2 inventory: one alert per distinct difference, not repeated; accepting a baseline clears it. **VM run pending** | `Swapped_ram_raises_one_component_alert_until_the_baseline_is_accepted`; unit diff tests; `vm-tamper-test.md` step 8 |
| A broken update rolls back | Pass. Installer whose new build never becomes healthy → last good package reinstalled → `rolled_back`. Hash mismatch → nothing installed. Server: 3 rollbacks pause the release; kill issues a signed rollback that verifies with the enrollment keys. **VM run pending** | Agent `A_broken_update_rolls_back_to_the_last_good_package`, `Healthy_updates_install_and_failures_without_a_previous_package_are_reported`; `Signed_updates_follow_rings_pause_on_failures_and_roll_back_when_killed`; `update-rollback-test.md` |
| Decommissioned certificates are refused | Pass. After verification the device's mTLS calls get 401; enrollment is refused (`device_not_enrollable`); ERP event emitted. Reimage also revokes | `Decommission_needs_a_second_person_and_its_certificate_is_refused_afterwards`, `Return_reimage_revokes_the_certificate_and_allows_re_enrollment` |
| Posture regressions alert; alert workflow | Pass. BitLocker off and Defender off raise one alert each; acknowledge, then resolve needs a note; a resolved alert cannot be re-acknowledged (409) | `Posture_regressions_raise_alerts_that_can_be_acknowledged_and_resolved`; unit `Only_regressions_raise_posture_findings_and_a_first_snapshot_raises_none` |
| Rate limits | Pass. A third command request in a minute with limit 2 → 429 `rate_limited` with `Retry-After` | `Command_requests_are_rate_limited_per_tenant` |
| Mass action | Pass. 11 sensitive requests → exactly one critical `mass_action` | `Ten_sensitive_requests_in_an_hour_raise_a_mass_action_alert` |
| Update rules | Pass. Rings, pinning, paused and killed releases, rollback only for its version, old upgrade manifest cannot downgrade, unknown key and tampered manifest refused | Unit `Planner_respects_rings_pins_and_kills`; agent `Only_pinned_keys_newer_versions_and_targeted_rollbacks_are_accepted` |
| Tenant isolation stays a release blocker | Pass. The cross-tenant 404 sweep covers the new id routes; `component_baselines` has forced RLS; `agent_releases` is a reviewed platform table (pinned list updated), and `rdc_app` cannot delete from it; tenants get 403 on releases | `TenancyTests` (all), architecture tests, dev-DB catalog check |
| Backup and restore with audit check | Pass on the dev DB. Restore preserves owners and grants; counts identical on 36 tables; 31 forced-RLS tables; both tenant chains verify (exit 0). A tampered row in the drill copy → `BROKEN … seq 3131: hash_mismatch`, exit 1 | `docs/runbooks/backup-restore.md` (drill section) |
| M2 migration on real data | Pass. Dry run counts matched; applied to the dev DB; old decommission rows get a status | `--migrate --dry-run`, `--migrate` |
| Simulator on the migrated dev DB | Pass. 50 devices: 296 heartbeats, 0 errors, p95 68 ms. With commands: 100/100 delivered, receipt p95 0.15 s, 6/6 forged envelopes refused, no 429s | `rdc-sim --devices 50 --minutes 2`; `--minutes 3 --commands 100` |
| Real collector on this laptop | Pass. v2 inventory: NVMe disk healthy, 2 memory modules, battery, HP baseboard, 2 NIC hashes, Defender on, firewall on, local admin yes, not Safe Mode | `RdcAgent.exe --collect` (published build) |
| Suites | Pass. Backend unit 50/50, architecture 8/8, integration 76/76, agent 38/38, admin-ui 3/3, crm-module 4/4. Release builds: 0 warnings. `npm audit`: 0. MSI builds | Local runs on the final commit |
| Admin UI | Typecheck, tests and build pass; client regenerated. **Not visually checked:** the Chrome extension is still not connected | `npm run build` |

## Assumptions used and superseded ADRs
- New assumptions M2-1 to M2-10 in `docs/decisions/ASSUMPTIONS.md`. They cover:
  - baseline acceptance and the battery threshold;
  - offline days;
  - mass-action and rate-limit defaults;
  - auto-pause and the health window;
  - default ring;
  - sanitisation methods;
  - the watchdog re-enabling a disabled service;
  - NIC hashing.
- New ADRs:
  - ADR-0018: telemetry v2 and alerts.
  - ADR-0019: updater.
  - ADR-0020: tamper and the service account.
  - ADR-0021: lifecycle and rate limits.
- Amended ADRs: ADR-0009 (extended by v2) and ADR-0007 (split deferred again). Each is marked in its Status line.
- Privacy: `docs/privacy/data-inventory.md` has rows for components, NIC ids (pseudonymous, not anonymous), posture and tamper events.
- New runbooks: `vm-tamper-test.md`, `update-rollback-test.md`, `backup-restore.md`.
- Traceability: RDC-009 and RDC-011 are now done, plus rows for updates and hardening.

## Deviations from the prompt
1. **Service account split from LocalSystem: not done** (ADR-0020). TPM machine keys, the LocalMachine store, WMI security classes and session-host launch need SYSTEM. A virtual account plus helper is a second privileged process that can only be tested on a VM. It is planned for M3/M4; P1-10 stays open.
2. **VM checks are runbooks, not runs.** Stop, watchdog, Safe Mode, uninstall, disk/RAM swap and update rollback were not run on Windows: the agent must not be installed on this laptop. The logic behind each is unit or integration tested.
3. **No raw SMART:** Windows' disk health status is used. **Windows Update age** comes from the newest hotfix date.
4. **Watchdog does not recreate a deleted service.** The uninstall report and the offline alert cover it.
5. **Updater:**
   - No Authenticode check on the agent (the signed manifest and hash bind the bytes).
   - Packages share the audit object store under their own prefix.
   - No tenant-wide pin.
   - The first update after a manual install cannot roll back.
6. **Rate limits are per API instance** (in memory). A shared store comes with the M5 deployment.

## Risks and questions for the founder
- **Watchdog re-enabling a disabled service (M2-9).** It is disclosed and the device is vendor-owned, but a customer's IT team may see it as hostile. Keep it, or only alert?
- **Sanitisation evidence.** Is a wipe-report reference enough for now, or must the DeviceSure wipe certificate be attached (M6)?
- **Who may decommission?** Today Operations can request and verify (two different people), and Security Approver can verify. Should Finance or the Tenant Owner be required for write-offs?
- **Update signing.** The `UpdateSigning` key sits with the platform root (B1/B4 custodians and KMS still open). The MSI code-signing certificate is still to be bought; until then MSIs are unsigned in dev.
- **VM time.** The two VM runbooks need about 2 hours on a Hyper-V VM with a checkpoint. Can someone at RentFoxxy run them, or should we set up a VM host?
- **Risk:** MAC hashes are pseudonymous, not anonymous; legal should confirm that this is acceptable.
- **Still open:** B1–B8 from the M0 report.

## Next phase plan: M3 (M0 plan §7)
- **Vendor Lock:**
  - per-device unlock keys from the tenant's `UnlockRoot`;
  - offline unlock codes;
  - the lock screen with a support contact;
  - two-person approval and expiry;
  - no punitive automation from payment events.
- **Service-account split** (virtual account + SYSTEM helper), if a VM host is available, closing P1-10.
- **VM evidence for M2** (tamper and update runbooks), if a VM host is available.
- **Per-tenant notice and lock policies** on top of the M2 alert catalogue.

Waiting for "start the next phase".
