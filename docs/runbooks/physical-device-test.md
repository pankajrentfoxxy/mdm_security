# Runbook: Phase 1 physical device test (Dell, HP, Lenovo)

Goal: show enrollment and heartbeat on at least one physical Dell, HP and Lenovo laptop, with evidence.

## Before you start
- RDC dev stack running (`docs/runbooks/local-dev.md`) or a test environment reachable from the laptop.
- An Operations user in RDC. The laptop's BIOS serial: `(Get-CimInstance Win32_BIOS).SerialNumber`.

## Steps
1. **Register** the asset in *Devices → Register device* (asset ID, the BIOS serial, manufacturer, model).
2. **Token**: *Enrollment and QC → Generate an enrollment token for* the asset. Copy it (shown once, valid 24 h).
3. **Install** (elevated PowerShell on the laptop):
   `msiexec /i rdc-agent.msi AGENT_ENDPOINT=https://<agent-host>/ ENROLL_TOKEN=<token> /qn /l*v rdc-install.log`
   (dev without admin rights: `RdcAgent.exe --dev-user-scope --endpoint https://localhost:5443/ --enroll-token <token> --insecure-dev-tls`)
4. **Wait** about 30 seconds. In *Enrollment and QC* the row should show Certificate OK and Heartbeat OK.
5. **Evidence**: run `scripts/collect-evidence.ps1 -DeviceId <id from the UI>` on the laptop and save its output, plus screenshots
   of the QC row and the Device Detail page.
6. **Sign off QC** with notes about the physical checks you did.
7. **Negative check**: in the evidence file note that `msiexec /x` removes the service and that Services shows
   "RentFoxxy Device Control Agent" (disclosed, not hidden).

## Record in `docs/evidence/phase-1/<make>-<model>.md`
Make/model, BIOS version, TPM present/version, key protection shown in RDC (`tpm`/`software_dpapi`), enrollment time,
first heartbeat time, QC sign-off time, tester. **Mask the serial in the committed file** (keep the first 4 characters).
