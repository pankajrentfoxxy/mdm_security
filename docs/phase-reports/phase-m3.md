# Phase M3 report: Vendor Lock and persistence layers (and the rename to Devisafe Everywhere)

## Built

### Rename and logo
- The product is now **Devisafe Everywhere**.
- **Logo** (`docs/brand/logo/`):
  - The mark is a teal shield "D" with a keyhole, and an orange orbit with a satellite dot standing for "everywhere".
  - The wordmark is "devi" in teal and "safe" in ink, with EVERYWHERE below.
  - Variants: endorsed, mark, mono mark, favicon.
- **Renamed:** admin UI, brand docs, the device CA name, and the agent display name. "Devisafe Everywhere Agent" is what Services and
  Programs and Features show, and the MSI disclosure text now names Vendor Lock and BitLocker key escrow.
- **Kept on purpose:** the internal service name `RdcAgent`, the token issuer `urn:device-secure:built-in` (changing it would sign everyone out),
  and historical ADRs and reports.

### Your four M2 questions, answered and built
1. **Watchdog: restore or alert-only?** There were three options: always restore, always alert-only, or restore by management model.
   **Chosen: by management model.**
   - Warehouse and `rdc_only` devices are restored (RentFoxxy is the only manager).
   - `co_managed` and `customer_mdm` devices get alert-only: the agent reports `service_stopped` itself and does not fight the customer's IT.
   - The server sends the mode in every heartbeat (ADR-0020 amendment).
2. **Decommission evidence: the Devisafe wipe certificate.**
   - The completed decommission yields a signed `devisafe.wipe_certificate.v1`: device, method, evidence reference, requester, verifier and
     times, signed ES256 with a platform key.
   - Anyone can verify it with `GET /v1/certificate-keys`, and a changed byte fails.
   - The wipe report itself stays a reference until DeviceSure reports are linked in M6 (ADR-0021 amendment).
3. **Who verifies a decommission?** Only a **Security Approver**, never the requester:
   - Operations or a technician wipes and requests.
   - A Security Approver checks the evidence and verifies.
   - Operations lost `decommission_verify`. The API and DB still refuse the same person.
4. **VM host: you are right.** Use a dedicated Hyper-V host (Windows 11 Pro or Server) with Generation 2 VMs, vTPM, Secure Boot and
   checkpoints.
   - It is the only way to watch the lock screen, the credential provider and Safe Mode safely and repeatably.
   - Your laptop runs Windows 11 Home, which has no Hyper-V, and must stay clean anyway.
   - Fallback: an Azure Trusted Launch VM.
   - Still needed: one pilot laptop per OEM model (Dell, HP, Lenovo) for BIOS passwords and real firmware. See `docs/runbooks/vm-host.md`.

### Vendor Lock (ADR-0022)
- **Commands:**
  - `vendor_lock` is sensitive and needs an independent approver. It takes a reason category, an optional evidence reference (never sent to
    the device) and a reason of at least 20 characters.
  - `vendor_unlock` ends a lock online.
  - `set_checkin_deadline` sets an offline deadline of 7–60 days.
- **Policy, re-checked at approval:**
  - Protect plan.
  - Disclosure in the contract.
  - One open lock per device.
  - A payment or administrative notice at least 72 h earlier. Lost and stolen are exempt.
  - The lock-screen text comes from server data only.
- **Offline codes:**
  - Per-device key `K_dev` (HKDF from the tenant's UnlockRoot), sent at enrollment and renewal.
  - 11-digit HMAC codes with a Luhn check digit: permanent, temporary (1–72 h), or recovery (device-bound, Security Approver only).
  - Each code works once (counter window 20) and is shown once. The server never stores a code.
  - Back-off: 5 free attempts, then 15 min doubling to 24 h.
- **Agent:**
  - `LockEngine` keeps state (HMAC'd and fail-closed), the clock high-water mark, check-in warnings at 72 h and 24 h, and kill-switch
    verification.
  - `LockHost`:
    - 5-minute warning, then lock.
    - Every 30 s, re-locks an unlocked session while restricted, and raises `lock_bypass_suspected` if it had to.
    - The registry state for the tile.
    - A SYSTEM-only code pipe.
  - Signed events: `vendor_lock_applied`, `unlock_code_used`, `unlock_code_failed`, `unlock_backoff`, `lock_bypass_suspected`,
    `checkin_restricted`.
- **Credential provider and filter** (`agent/credprov`, C++, documented interfaces only):
  - While restricted, it shows one tile (vendor, reason, device, contact, code field) and hides the other providers.
  - It fails open on any error and never handles Windows credentials.
  - CI builds it with `/W4 /WX /guard:cf` and signs it when the key exists.
  - The MSI registers it **only with `LOCKPROVIDER=1`**, which is off by default. It was compiled here and never registered.
- **Kill switch:** a Platform Owner (with step-up) sets a signed, sequenced statement that rides every heartbeat. While it is on, agents stop
  enforcing and the tile stops filtering.
- **Escrow:**
  - The agent reads BitLocker recovery passwords daily and read-only.
  - The server generates BIOS supervisor passwords (Dell, HP, Lenovo); a technician sets them with the OEM tool (`runbooks/bios-password.md`).
  - Both are wrapped by the tenant KMS key. A reveal is Security Approver only, with step-up and a reason, and is audited.
- **Admin UI** (`VendorLock.tsx`):
  - Lock request with a plain warning of what happens.
  - Approver warning on the command page.
  - Locks list, unlock-code and recovery-code dialogs (codes shown once), online unlock and check-in deadline.
  - Escrow list, reveal and BIOS generation.
  - Platform kill-switch page.
- **Roles:**
  - Finance can request locks and issue codes, but not approve them (supersedes ADR-0017 cells).
  - Security Approver can issue recovery codes and reveal escrow.
  - Platform Owner holds the kill switch.

## Verified

| Check | Result | Evidence |
|---|---|---|
| Lock needs Protect, disclosure, notice period and an independent approver | Pass. Track plan → 422; no 72 h notice → 422; lost is exempt; the requester cannot approve | `M3Tests` (notice, Track plan, lock flow) |
| Offline codes work once, are shown once, and the server never stores them | Pass. Generated server-side and verified by the agent engine; a reused code is refused; a wrong lock id is refused; the DB has metadata only | `M3Tests` lock flow; agent `VendorLockTests` |
| Brute-force back-off | Pass. 5 free attempts, then 15 min, doubling, capped at 24 h, with events | `VendorLockTests` |
| Check-in deadline and clock rollback | Pass. Warnings at 72 h and 24 h, then restricted; moving the clock back does not undo it; reconnecting clears it (a recovery code also does, offline) | `VendorLockTests`; `M3Tests` co_managed + deadline |
| Tampered lock state fails closed | Pass | `VendorLockTests` |
| Kill switch | Pass. The signed statement is in the heartbeat; the agent rejects a bad signature or an older seq; enforcement stops | `M3Tests` kill switch; `VendorLockTests` |
| Watchdog modes | Pass for the server: `co_managed` gets alert-only, `rdc_only` and no contract get restore. **On Windows: VM run pending** | `M3Tests`; `vm-tamper-test.md` |
| Wipe certificate | Pass. Signed, verifies with the published key, a tampered copy fails; Operations gets 403 on verify; the same person gets `same_person` | `M2Tests` decommission (updated) |
| Escrow | Pass. Metadata-only list; reveal needs step-up and is audited; BIOS regeneration supersedes; BitLocker input validated | `M3Tests` escrow |
| Lock screen, tile, Safe Mode, offline unlock on real Windows | **Not run.** This needs the VM host; nothing was installed or registered on this laptop | `docs/runbooks/vm-vendor-lock-test.md` (17 steps, including reboot, Safe Mode, network loss, provider crash and a user-file hash check) |
| Credential provider builds | Pass. `/W4 /WX /guard:cf`, exports only `DllGetClassObject` and `DllCanUnloadNow`; the MSI contains the component with condition `LOCKPROVIDER = "1"` (MSI tables read, not installed) | `build.cmd`, `dumpbin /exports`, MSI Component table |
| Tenant isolation stays a release blocker | Pass. `vendor_locks`, `unlock_codes` and `escrowed_secrets` have forced RLS and tenant FKs; the cross-tenant 404 sweep covers the new routes (`/locks` of a foreign device → 404); `lock_kill_switch` is a pinned, append-only platform table | `TenancyTests`, architecture tests |
| M3 migration | Applied to the dev DB | `--migrate` |
| Suites | Pass. Backend unit 48/48 (2 RBAC cells removed with the Finance change), architecture 8/8, integration 82/82, agent 46/46, admin-ui 3/3, crm-module 4/4. Release builds: 0 warnings. `npm audit`: 0. MSI builds | Local runs |
| Admin UI | Typecheck, tests and build pass; client regenerated. **Not visually checked** | `npm run build` |

## Assumptions used and superseded ADRs
- **New assumptions** M3-1 to M3-9 cover:
  - the 72 h notice period;
  - code format and window;
  - back-off;
  - DPAPI for K_dev;
  - Finance requesting locks;
  - the check-in deadline range;
  - the provider being off by default;
  - watchdog modes;
  - the decommission verifier.
- **Superseded:**
  - M2-9 by M3-8;
  - ADR-0017's Finance cells by ADR-0022;
  - ADR-0020 and ADR-0021 are amended.

## Deviations
- **Credential provider off by default.** Until `LOCKPROVIDER=1` is enabled for a model after its VM run, the device cannot take an offline
  code. Online unlock, the kill switch and recovery after reconnecting all work, and the session re-lock enforces the lock. This keeps "sign-in
  always works" true until the tile has been proven.
- **No TPM sealing of K_dev.** It is DPAPI LocalMachine for now; sealing is M5.
- **No SMS or WhatsApp delivery** of codes (M4), and **no dispute check** before a lock (M5).
- **BitLocker escrow sends only numerical-password protectors.** TPM-only volumes without one have nothing to escrow and are not changed.

## Risks and questions
1. **Legal review of Vendor Lock wording and the 72 h notice period** (M3-1), before any pilot. Who signs this off at RentFoxxy?
2. **Should Finance be able to request a lock?** It is built that way (M3-5). Approval still needs a Security Approver.
3. **The VM host needs buying or allocating**, plus one pilot laptop per OEM model. Until then, Vendor Lock stays in the dev tenant.
4. **A user with local admin can always reinstall Windows.** The BIOS supervisor password and the `agent_missing` alert make that slower and
   visible. It cannot be prevented, and we never claim it can.

## Next phase plan (M4: Vendor SaaS)
- **Self-serve vendor sign-up and KYC review.** KYC is a document check by a RentFoxxy operator.
- **Plans and billing:**
  - Plans, subscriptions and metering with Razorpay, in test mode until you supply live keys.
  - Feature flags gate commands by plan; going over quota blocks only new enrollments.
- **Device-side disclosure:** tenant branding, a first sign-in disclosure, and a tray app on the device.
- **Alerts:**
  - Alert rules and channels: email, SMS, WhatsApp and webhooks. This also enables sending unlock codes to the named customer contact.
  - Alerts still never queue commands.
- **Data in and out:**
  - CSV device import.
  - A public REST API with API keys scoped to their tenant.
  - The RentFoxxy CRM connector moved behind the connector interface (ends M1-4).
- **Operator console:** tenants, suspensions (which freeze commands) and cross-tenant serial alerts.
- **Questions to settle before M4:**
  - Which SMS/WhatsApp provider?
  - Who reviews KYC at RentFoxxy?
  - The Razorpay test-account details, entered by you, never committed.

Waiting for 'start the next phase'.
