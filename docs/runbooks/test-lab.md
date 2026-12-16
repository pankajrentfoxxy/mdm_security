# Test lab: every feature on 20+ spare laptops (human run)

The one plan to follow before documentation and legal. It says which laptop does what, in what order, and what counts as a pass.
**Only spare, organisation-owned laptops with nothing on them that anyone needs.** Never a personal laptop. Never one a customer has.

## Before you start
1. **Staging runs this release** (`staging-deploy.md`) and the installer comes from the same commit.
2. **Windows 11 Pro on every laptop** (`winver`). Remote wipe is not supported by Microsoft on Home.
3. **Windows recovery is on:** admin PowerShell, `reagentc /info` says *Enabled*. If not: `reagentc /enable`.
4. **Three people** with accounts: A = Security Admin, B and C = Security Approver. One person cannot play two of them in the wipe test.
5. **One Windows USB installer** and the local administrator password of every laptop. This is the way back if a lock or wipe goes wrong.
6. **A list:** asset ID, serial, model, Windows build, TPM, group. Register them with *Devices → Import* (tests the import too).
7. The test tenant is on the **Recover** plan.
8. **A laptop that already has the agent** keeps its enrollment. Upgrade it in admin PowerShell, without a token:
   `msiexec /i rdc-agent.msi AGENT_ENDPOINT=https://devisafe.devicesure.in:8443/ /qn /l*v devisafe-upgrade.log` (add `LOCKPROVIDER=1` if it was
   installed with it). The device page then shows agent 0.1.0. An older agent refuses Lost mode and wipe.
9. **The agent was uninstalled.** An uninstall keeps the laptop's identity in `C:\ProgramData\RentFoxxy\RDC`.
   - *Same laptop, carry on:* install without a token, as in row 8.
   - *Start again from zero:* device page → Lifecycle → **Record return**, then **Start reimage**. On the laptop, with the agent uninstalled, admin
     PowerShell: `Remove-Item -Recurse -Force C:\ProgramData\RentFoxxy\RDC` (otherwise the old, revoked identity is used and the token is ignored).
     Then **Set up new devices**, a new token, and install with it.

## Groups
Spread Dell, HP and Lenovo over every group.

| Group | Laptops | Used for |
|---|---|---|
| **1 Steady** | 6 | Left running for 7 days. Nobody tests on them. |
| **2 Daily** | 5 | Alerts, notices, screen lock, Lost mode, software list |
| **3 Lock** | 4 | Vendor Lock. Do one laptop fully before the other three. |
| **4 Update** | 3 | Good, broken and withdrawn updates |
| **5 Wipe** | 3 or more | Last. Nothing else is tested on them afterwards. |

## Order
Stop at the first **blocker** row that fails, and fix it before going on.

| # | Test | Group | Follow | Pass means | Blocker |
|---|---|---|---|---|---|
| 1 | Install and enrol | all | `staging-test-laptop.md` §2 | All online within 2 minutes; hardware matches the laptop | Yes |
| 2 | 7 days running | 1 | — | No false "missed reports" while on and online; sleep, restart, Wi-Fi change and Windows Update recover by themselves; the agent is not noticeable (record its memory and CPU on day 1 and day 7) | Yes |
| 3 | Alerts, message, screen lock, BitLocker key | 2 | `staging-test-laptop.md` §3 | Every row as expected | Yes |
| 4 | Alert email and webhook | 2 | *Organisation → Alerts → Send test* | Arrives in a real mailbox | |
| 5 | Lost mode, location, software list | 2 | `lost-mode-test.md` | Every row, above all 5, 6 and 11 | Yes |
| 6 | Offline behaviour | 2 | Wi-Fi off for a day, send a command, Wi-Fi on | Command arrives once, after reconnecting; an expired one never arrives | Yes |
| 7 | Update, rollback, withdrawn release | 4 | `update-rollback-test.md` | A broken build restores the last good one by itself | Yes |
| 8 | Vendor Lock | 3 | `vm-vendor-lock-test.md`. Its VM checkpoint is your way back: without a VM, use one laptop with the USB installer ready | Lock, restart, Safe Mode, offline code, wrong codes, kill switch; files unchanged; normal sign-in after unlock | Yes |
| 9 | Remove the agent | 2 | `staging-test-laptop.md` row 10 | Clean removal, alert in the console | |
| 10 | Remote wipe | 5 | below | All rows | Yes |

## Remote wipe
Nothing can be wiped until a Security Approver allows that one laptop: device page → **Lock and recovery → Remote wipe → Allow wipe…**. It switches
off by itself after 7 days. **Allow only group 5.**

To assign a laptop: **Set up new devices** (test notice, QC sign-off), then device page → **Lifecycle → Assign to a customer…**. The customer needs
*Management disclosed* and *Lock allowed* (Policies and notices → Customer flags).

Put a few dummy files on each laptop, plug it in, and photograph the screen at each step.

| # | Step | Expected |
|---|---|---|
| 1 | Request a wipe for a laptop where wipe is **not** allowed | No *Request wipe* button; the page says wipe is off |
| 2 | Laptop W1 (in stock). A requests *Returned laptop*, typing a wrong asset ID first | The button stays off until it matches |
| 3 | A tries to approve | Not possible |
| 4 | B approves. Wait 5 minutes | Nothing happens on W1; the console waits for a second approver |
| 5 | C approves | W1 restarts into the Windows reset within a few minutes. Console: *Started: not verified*. Note the time it takes |
| 6 | W1 finishes | First Windows setup screen. If it does not start: install Windows from USB and record the model |
| 7 | A tries to verify, then B verifies with a photo number | A cannot; B can: *Erased, verified* |
| 8 | Set W1 up again; look for the dummy files, the old accounts and the agent | All gone. For a stronger check, run a file recovery tool from USB and record what it finds |
| 9 | W2: dispatch it to a test customer whose contract discloses management. A requests *The customer asked for it*; B and C approve while someone is signed in | Message on screen; the wipe starts 5 minutes later |
| 10 | W3: dispatched, switched **off**. A requests *Stolen laptop* with an override; B and C approve. Mark W3 as returned in the console, then switch it on | **Not** wiped. Console: cancelled, the device changed hands |
| 11 | W3: dispatch again, repeat the request, switch it on, and pull the plug once during the reset | The reset continues by itself after power returns |
| 12 | Request a wipe, then choose *Stop allowing wipe* before the second approval | The second approval does not send it: rejected, `wipe_not_enabled` |

If step 5 answers *failed: wipe_not_supported*, record the detail shown in the console (the Windows edition or a WMI code) and stop.

## Result
For each row record: tester, date, model, Windows build, pass or fail, photo. Keep it in `docs/evidence/lab/` and mask serial numbers (first 4 characters).
**A feature is ready only for the models it passed on.** Go on to documentation and legal when every blocker row passes on at least one Dell, one HP and one Lenovo.
