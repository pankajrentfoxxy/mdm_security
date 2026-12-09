# ADR-0019: Signed agent updates with rings, pinning, rollback and kill switch

Status: accepted (Phase M2).

## Decision
- **Release = platform row** (`agent_releases`, no tenant) plus the MSI in object storage (`agent-releases/{version}/{sha256}.msi`). Only Platform Owner (`platform_releases_manage`) uploads, promotes, pauses and kills, with step-up. Tenants cannot see the list.
- **Manifest.** At upload, the backend signs `{kind: upgrade, release_id, version, sha256, size_bytes, issued_at, key_id}` with the new platform KMS key `UpdateSigning` (ES256 over JCS, the same scheme as commands). The upload is refused unless it is an OLE compound file (MSI).
- **Trust.** Agents get the `UpdateSigning` public keys in the enrollment and renewal responses and keep them in their state. A manifest signed by any other key is refused. The agent re-checks the package size and SHA-256 before running it.
- **Rings.** A release starts in `canary` and is promoted to `pilot`, then `broad`. A device (default `broad`) is offered the newest active release promoted at least to its ring and newer than what it runs.
- **Pinning.** A device pinned to a version is offered exactly that version (if it is newer and not killed) and nothing past it.
- **Install and rollback (agent).**
  - The service downloads and verifies, then starts `RdcUpdater.exe`, which survives the service stop that msiexec causes.
  - The updater re-verifies, runs `msiexec /i … /qn` (carrying `AGENT_ENDPOINT` over), and waits up to 10 minutes for the service to run and complete a heartbeat.
  - If it does not, the updater reinstalls `last-good.msi` (the last package that installed healthy) and reports `rolled_back`. With no previous package it reports `failed`.
  - A release that failed on a device is never retried there.
- **Reports.** `POST /v1/agents/update/report`: `failed` raises `update_failed`, `rolled_back` raises `update_rolled_back` (medium), once per device and release. **Three distinct devices failing pause the release.**
- **Kill.** A killed release is never offered again. If a previous `broad` release exists, a **signed rollback manifest** is issued (`kind: rollback`, `downgrade_from: <killed version>`). The agent accepts a rollback only when `downgrade_from` equals the version it runs, so an old manifest cannot be replayed to downgrade other devices. An old upgrade manifest can never downgrade.
- **Fleet kill switch.** `POST /v1/platform/agent-releases/halt` pauses every active release.
- **MSI** allows downgrades (`MajorUpgrade AllowDowngrades`) so a rollback is a normal MSI install.

## Deviations
- **Authenticode check on the agent:** not added. The signed manifest plus hash already binds the exact bytes; CI signs the MSI (see the agent-msi job). Revisit when the signing certificate exists (B-items).
- **Packages live in the audit object store** (separate prefix, same WORM retention). A dedicated bucket is a deploy change.
- **Tenant-wide pin:** not built; per-device pin only.
- **First update after a manual MSI install cannot roll back** (no `last-good.msi` yet); it reports `failed` and the release is retried nowhere else on that device.

## Tests
- Unit: `Planner_respects_rings_pins_and_kills`.
- Integration: `Signed_updates_follow_rings_pause_on_failures_and_roll_back_when_killed` (signature verified with enrollment keys, hash of the downloaded package, auto-pause, signed rollback, tenants get 403).
- Agent: `Only_pinned_keys_newer_versions_and_targeted_rollbacks_are_accepted`, `A_broken_update_rolls_back_to_the_last_good_package`, `Healthy_updates_install_and_failures_without_a_previous_package_are_reported`.
- VM: `docs/runbooks/update-rollback-test.md`.
