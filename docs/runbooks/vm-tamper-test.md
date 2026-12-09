# VM tamper test (human run)

Proves on a disposable Windows 11 VM what the unit and integration tests cannot: the service, watchdog, Safe Mode registration and
uninstall report behave on a real Windows install. **Use a VM, never your own laptop** (it installs the MSI as a service).

Prerequisites: Hyper-V or VMware VM with Windows 11 Pro, a vTPM (optional) and a checkpoint taken before you start. Local dev stack and API
reachable from the VM. An enrollment token for a registered test device. The MSI from `dotnet build agent/installer` (see `local-dev.md`).

| # | Step | Expected |
|---|---|---|
| 1 | `msiexec /i rdc-agent.msi AGENT_ENDPOINT=https://<host>:5443/ ENROLL_TOKEN=<token> /qn` | Service *RentFoxxy Device Control Agent* running. Task Scheduler shows `RentFoxxy\RDC Watchdog` (SYSTEM, every 5 min). Device enrolls; first inventory creates the baseline (device page → *Hardware baseline*). |
| 2 | `reg query HKLM\SYSTEM\CurrentControlSet\Control\SafeBoot\Minimal\RdcAgent` and `…\Network\RdcAgent` | Both exist, default value `Service`. |
| 3 | As admin: `sc stop RdcAgent` | Within 5 min the watchdog starts it again. *Alerts* shows `service_stopped` (reason `scm_stop`) and `watchdog_restart` (`watchdog_started_service`), both signed, high. |
| 4 | `sc config RdcAgent start= disabled` then `sc stop RdcAgent` | Within 5 min start type is automatic again and the service runs. Alert `watchdog_restart` with `watchdog_reenabled_service`. |
| 5 | Restart Windows normally | No `service_stopped` alert (a shutdown is not tamper). |
| 6 | `bcdedit /set {current} safeboot network`, restart | Service runs in Safe Mode. After `bcdedit /deletevalue {current} safeboot` and a normal restart, alert `safe_mode_boot` arrives with the Safe Mode time. |
| 7 | Turn off Defender real-time protection (Windows Security) and wait for the next daily inventory, or request *refresh inventory* | Alert `defender_off`. Turn it back on. Defender, BitLocker and Secure Boot settings are never changed by the agent. |
| 8 | Shut down the VM, **add a second virtual disk** (or change the RAM size: a VM module often has no real serial, so it is keyed by slot and capacity, and the new capacity is a new part), start it, request *refresh inventory* | One `component_changed` alert listing the added disk / changed memory. Device page shows the diff. *Accept current parts* with a reason clears it. Sending another inventory does not raise a second alert. |
| 9 | Programs and Features → uninstall | Uninstall completes. Alert `agent_uninstalled` (reason `msi_uninstall`). The watchdog task is gone. Nothing else on the VM changed. |
| 10 | Leave the VM off for longer than the tenant's offline alert days (or set it to 1) | One `agent_missing` alert for the period. |

Record each result with a screenshot of the alert and the VM, in `docs/evidence/m2/`. Revert the VM to the checkpoint afterwards.
