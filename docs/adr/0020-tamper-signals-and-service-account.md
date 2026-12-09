# ADR-0020: Tamper signals, watchdog and the service account

Status: accepted (Phase M2). Amends ADR-0007 (the LocalSystem split is deferred again, see below).

## Decision
Supported Windows mechanisms only. None of this stops an administrator; it makes their action visible to the vendor.
- **Signed tamper events** (device key, same format as command refusals): `service_stopped`, `watchdog_restart`, `safe_mode_boot`, `agent_uninstalled`. Severity high, forwarded to the ERP as `device.tamper_alert`.
- **Pending queue.** Events are kept on disk (`pending-events.json`, at most 200, oldest dropped) until the backend accepts them, so a device in Safe Mode or offline reports later with the original time.
- **Stop.** A custom service lifetime records an SCM stop as a marker. A Windows shutdown is not tamper, and neither is a stop during an agent update. The next run sends the event.
- **Watchdog.**
  - At every start the service (re)creates the scheduled task `RentFoxxy\RDC Watchdog` (SYSTEM, every 5 minutes): `RdcAgent.exe --watchdog`.
  - If the service is stopped or paused, it starts it again. If it was disabled, it is set back to automatic first. A marker makes the service report `watchdog_restart` with the reason.
  - The MSI's SCM recovery (restart ×3) stays in place for crashes.
- **Safe Mode.** The MSI registers the service under `SafeBoot\Minimal` and `SafeBoot\Network`. A Safe Mode boot is reported once per boot.
- **Uninstall.** A deferred MSI custom action on removal (not on upgrade) runs `--report-uninstall`. It sends `agent_uninstalled` and removes the watchdog task, and never blocks the uninstall (`Return="ignore"`).
- **Backend.** A device silent for longer than the tenant's `offline_alert_days` gets `agent_missing` (ADR-0018). This covers a deleted service, a removed disk or a device kept offline.

## Service account: split deferred (again)
The prompt asks to move the service off LocalSystem. It is **not done in M2**:
- The agent needs the TPM machine key (Microsoft Platform Crypto Provider), the LocalMachine certificate store, the WMI security classes (BitLocker, Defender, Secure Boot) and `WTSQueryUserToken` to start the session host. All of these need SYSTEM or a privileged helper.
- A virtual account plus a helper is a second privileged process with its own IPC to secure. It can only be tested on a VM, which this build machine does not have.
- **Plan (M3/M4):** a helper service as SYSTEM that does only key operations and session-host launch over a pipe ACL'd to the virtual account, and the main service as `NT SERVICE\RdcAgent`. This ADR will be superseded then. P1-10 stays open.

## Not done
- **A deleted service is not recreated** by the watchdog (it would need the MSI's files and settings). The uninstall report and the offline alert cover it.
- **The watchdog task can be deleted** by an administrator. The service recreates it at its next start.

## Tests
- Agent: `Tamper_events_validate_against_the_shared_schema_and_survive_on_disk`.
- Backend: agent event intake accepts the new types (shared schema).
- VM: `docs/runbooks/vm-tamper-test.md` (stop, disable, Safe Mode, uninstall, disk and RAM swap).

## Amendment (Phase M3): watchdog modes
Decided with the product owner.
- **Restore mode** for devices in the warehouse or with an `rdc_only` customer. The watchdog restarts and re-enables the service as above.
- **Alert-only mode** for `co_managed` and `customer_mdm` customers. The watchdog does not touch the service. It writes a `service_stopped`
  marker and sends the signed event itself, once per stop, so the customer's own IT stays in control and the vendor still sees it.
- The mode comes from the server in each heartbeat response (`watchdog_restore`; default restore). Supersedes assumption M2-9.
