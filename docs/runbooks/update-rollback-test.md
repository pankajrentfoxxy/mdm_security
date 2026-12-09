# Update and rollback test (human run, VM)

Proves the signed updater on a real install: a good build installs, a broken build rolls back by itself, and a killed build is
withdrawn. **VM only.** The broken build is deliberately broken; never offer it to real devices (keep test devices in `canary`).

Prerequisites: `vm-tamper-test.md` step 1 done (agent installed and enrolled, version A). A Platform Owner account. Three MSIs built from
the same commit with `-p:ProductVersion=`:
- **A** = installed version (e.g. `1.2.0`).
- **B** = good (`1.2.1`).
- **C** = broken (`1.2.2`): build it with `AgentEndpoint` hard-coded to an unreachable host in `AgentSettings.From` (the service runs but never heartbeats), on a throwaway branch.

| # | Step | Expected |
|---|---|---|
| 1 | Upload **A** and promote it to `broad` (*Agent releases*) | Needed so a later kill has a rollback target. |
| 2 | Device page → *Agent updates* → ring `canary`. Upload **B**. | B is offered at the next check (≤ 6 h; restart the service to check now). `updates\` in `%ProgramData%\RentFoxxy\RDC` gets `1.2.1.msi`; Programs and Features shows 1.2.1; heartbeats show agent 1.2.1; `last-good.msi` = B. |
| 3 | Upload **C** (canary) | Updater installs C; no heartbeat for 10 min; it reinstalls `last-good.msi` (B). Alert `update_rolled_back` (detail `agent unhealthy after install`). Release C shows 1 failure. Agent never retries C on this VM. |
| 4 | Repeat step 3 on two more canary VMs (or note the auto-pause from the integration test) | After 3 failures C is `paused` and offered to nobody. |
| 5 | Pin the VM to `1.2.1`, upload a good **D** `1.2.3` | Not offered to the pinned VM. Remove the pin: D installs. |
| 6 | Kill **D** with a reason | D shows *rollback signed*. The VM on D is offered a rollback to the newest `broad` release (A), installs it (downgrade) and reports. A manifest for A replayed to a VM on another version is refused (`rollback_not_for_this_version`). |
| 7 | *Halt all updates* | Every active release is paused; nothing is offered until one is resumed. |
| 8 | Tamper check: replace `updates\1.2.x.msi` after download and before the updater runs (pause the updater with a debugger, or edit `pending.json` to point at another file) | Updater reports `failed: package hash mismatch` and installs nothing. |

Evidence (msiexec logs in `updates\*.log`, alerts, release table) goes in `docs/evidence/m2/`.
