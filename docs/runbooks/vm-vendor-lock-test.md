# VM Vendor Lock test (human run)

Proves on a disposable Windows 11 VM what tests cannot: the lock, the credential provider tile, offline codes, the check-in deadline and the
kill switch on real Windows. **Use a VM, never your own laptop.** It installs the agent and a credential provider. Only enable
`LOCKPROVIDER=1` for a device model in production after every row below has passed on that model.

Prerequisites:
- The VM host from `vm-host.md`, with a Windows 11 Pro VM (vTPM, Secure Boot) and a **checkpoint taken before you start**.
- A local admin account on the VM you know the password for.
- The dev stack reachable from the VM.
- A test tenant on the **Protect** plan, with a contract that discloses Vendor Lock, and a device token.
- The MSI built by CI (it contains `RdcCredentialProvider.dll`).

| # | Step | Expected |
|---|---|---|
| 1 | `msiexec /i rdc-agent.msi AGENT_ENDPOINT=… ENROLL_TOKEN=… LOCKPROVIDER=1 /qn` | Service *Devisafe Everywhere Agent* running. `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\{6129C36C-…}` exists. The normal sign-in still works (not restricted). |
| 2 | Console: request **Vendor Lock** (non_payment) without a prior notice | Refused: notice period. |
| 3 | Send an approved payment notice. Wait 72 h, or set the command's `executed_at` back in the dev DB. Request the lock again; approve as a second person | The user sees a 5-minute warning, then the session locks. The lock screen shows **one tile**: vendor, device reference, support contact, an unlock-code field. Other sign-in options are hidden. Alert `vendor_lock_applied`. |
| 4 | Sign out and restart the VM | After the restart the same tile shows (logon scenario). |
| 5 | Enter a wrong code 5 times, then a 6th | The 6th answers with a wait time (15 min). Alerts `unlock_code_failed` and `unlock_backoff`. |
| 6 | Disconnect the VM network. In the console issue a **temporary 1 h** code; enter it | The tile says unlocked. Esc shows normal sign-in; sign in works. After 1 h the device is restricted again. |
| 7 | Enter the same code again | Refused (single use). |
| 8 | Reconnect; **Unlock online** | Within a heartbeat the restriction ends; lock state *unlocked*. |
| 9 | Set a check-in deadline of 7 days; disconnect; move the VM clock forward 5 then 6.5 then 7.1 days | Warnings at 72 h and 24 h; then restricted (`checkin_overdue`). Moving the clock back does not undo it. Reconnecting the network clears it at the next heartbeat; offline, a **recovery code** clears it. |
| 10 | Lock again; Platform Owner turns **kill switch on** | At the next heartbeat the normal sign-in returns; no re-lock. Turning it off restores the lock. |
| 11 | Lock again; boot to **Safe Mode** | The agent runs in Safe Mode, re-locks the session and raises `lock_bypass_suspected`. The tile appears if LogonUI loads providers in that mode (record which). |
| 12 | Lock again; as admin delete `RdcCredentialProvider.dll`'s registration keys and sign in | Sign-in works (fail-open), the agent re-locks within 30 s and raises `lock_bypass_suspected`. |
| 12b | Provider crash: lock again, then (admin) replace `RdcCredentialProvider.dll` with a 0-byte file and restart | LogonUI shows the normal sign-in (fails open). After sign-in the agent re-locks and raises `lock_bypass_suspected`. Restore the DLL. |
| 13 | Corrupt `C:\ProgramData\RentFoxxy\RDC\lock-state.json` and restart the service | The device is restricted (`state_tampered`). A recovery code clears it. |
| 14 | Escrow: with BitLocker on, wait for the daily inventory or request *refresh inventory* | The device page shows a BitLocker recovery key entry. **Reveal** (Security Approver, MFA) matches `manage-bde -protectors -get C:`. |
| 14b | User files: before step 3, create `C:\Users\<user>\Documents\locktest\` with a few files and run `Get-FileHash -Algorithm SHA256 *` there; repeat after step 13 | Hashes identical. |
| 15 | Uninstall the agent | The credential provider keys are gone and the normal sign-in is unchanged. |

**If any step leaves the VM with no way to sign in**, stop. Revert the checkpoint and file it as a release blocker. The fix comes before any
pilot. Record screenshots in `docs/evidence/m3/`.
