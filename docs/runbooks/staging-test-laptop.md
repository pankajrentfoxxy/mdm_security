# Staging: add the spare test laptop and run the Phase S checks

For the person holding the spare laptop. About 1–2 hours. Use only an **organisation-owned spare laptop**: never a personal laptop, and never
this guide's tests on a laptop someone is working on. The agent is disclosed: it shows in Services and in Apps as "Devisafe Everywhere Agent".

Console: https://devisafe.devicesure.in · Agent endpoint: `https://devisafe.devicesure.in:8443/`

## 1. Prepare (in the console)
1. Sign in with your Devisafe account (password + authenticator app).
2. **Devices → Add a device**: asset ID (e.g. `RF-TEST-001`), the serial number and make/model. On the laptop, get the serial in PowerShell:
   `(Get-CimInstance Win32_BIOS).SerialNumber`.
3. **Set up new devices → Generate an enrollment token** for that device. Copy it; it is shown once and is valid for 24 hours.

## 2. Install the agent (on the laptop)
1. Download the installer `rdc-agent.msi` (the `rdc-agent-msi` artifact of the latest green CI run, or the copy you were sent).
   Until a code-signing certificate is in place it is **unsigned**: Windows SmartScreen may warn. Choose *More info → Run anyway* only for this
   file from this source.
2. Open **PowerShell as Administrator** in the download folder and run (one line):
   `msiexec /i rdc-agent.msi AGENT_ENDPOINT=https://devisafe.devicesure.in:8443/ ENROLL_TOKEN=<token> /qn /l*v devisafe-install.log`
3. Wait one minute. In the console the device shows **Online**, the agent **Installed**, and *Set up new devices* shows Certificate OK and
   Report OK.

## 3. Checks
Write the time of each step; screenshots of the console help. "Expected" is what should appear in the console.

| # | Do this on the laptop | Expected in the console | Undo |
|---|---|---|---|
| 1 | Nothing (after install) | Device page → Hardware: processor, memory, disk, BIOS, TPM, Secure Boot, BitLocker match the laptop | — |
| 2 | Wait 30 minutes | Overview chart shows ~3 reports; still Online | — |
| 3 | Security tab | Checklist matches reality. Lock and recovery → Escrowed secrets shows a BitLocker recovery key within a day (only if BitLocker is on). Reveal it (needs a reason) and compare with `manage-bde -protectors -get C:` | — |
| 4 | Admin PowerShell: `Stop-Service RdcAgent` | The service restarts itself within a minute (warehouse / Devisafe-only device); an alert "Agent service was stopped" may appear | `Start-Service RdcAgent` if still stopped |
| 5 | Windows Security → Virus protection → turn **Real-time protection** off | Console: Request command → **Refresh hardware details**. Alert "Antivirus protection turned off" within a few minutes (without the command: within 24 hours) | Turn it back **on** straight away |
| 6 | Admin PowerShell: `Suspend-BitLocker -MountPoint C: -RebootCount 0` | Refresh hardware details again. Alert "Disk encryption (BitLocker) turned off" within a few minutes | `Resume-BitLocker -MountPoint C:` straight away |
| 7 | Console: Request command → **Show a message on screen** (second person approves if asked) | On the laptop a window names your organisation ("This laptop is managed by …") with the approved text; Commands shows *Executed* and the shown/closed times | Close the window |
| 8 | Console: Request command → **Lock the screen** | The laptop goes to the Windows lock screen; sign in normally | — |
| 9 | Update and rollback | Follow `update-rollback-test.md` (needs three builds; we prepare them) | — |
| 10 | Uninstall: *Settings → Apps → Devisafe Everywhere Agent → Uninstall* | The agent is removed; the device stops reporting and the alert "Agent was uninstalled" appears | Re-install with a new token if needed |

Not in this phase: Vendor Lock on the lock screen (M3-HW, separate 17-step script), Lost mode and wipe (M5).

## 4. Report back
Send the times, what you saw for each row, any differences, and `devisafe-install.log` if the install failed. Mask the serial number in
anything shared (first 4 characters only).
