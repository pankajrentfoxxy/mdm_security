# Phase 2 Report — Command pipeline and remote session lock (RDC-005, RDC-007)

## Built
**Backend**
- **Command state machine** (`CommandMachine`, ADR-0006). States: REQUESTED → POLICY_CHECKED → AWAITING_APPROVAL → APPROVED → QUEUED → DELIVERED → EXECUTED | FAILED, plus EXPIRED, REJECTED and CANCELLED.
  - Every move writes an append-only transition and an audit event that carries the command's correlation ID.
  - Illegal moves throw; terminal rows stay immutable (DB guard).
- **Catalogue**:
  - `session_lock`: sensitive, one independent Security Approver, 24 h.
  - `refresh_inventory`, `refresh_policy`, `collect_health`, `rotate_certificate`: standard, no approval.
  - `show_notice`: 501 until Phase 3. `wipe_*`: 501 `not_supported`.
  - Only a signed-in human can request a command (`automation_not_allowed`).
- **Synchronous policy check**, run at request and again at approval:
  - the device is enrolled and active
  - for lock: the device is dispatched on an active contract
  - customer or contract `lock_allowed` (default deny)
  - no published policy disables lock
  - business-critical devices need an acknowledgement

  A refusal is recorded as REJECTED and answered with 422 `policy_denied`.
- **Approvals**: step-up MFA, the approver must not be the requester (403 `self_approval`, plus the DB trigger), one decision per approver (409). The MFA time is stored as evidence.
- **Signing**: KMS ES256 over the RFC 8785 JCS envelope `{command_id, correlation_id, device_id, cert_thumbprint, type, payload, policy_version, issued_at, expires_at, nonce, key_id}` (ADR-0010).
- **Delivery**:
  - Transactional outbox → RabbitMQ topic exchange `rdc.events` with publisher confirms. The consumer on each instance wakes long-polls (`EventBus`, ADR-0002).
  - `GET /v1/agents/commands?wait≤30` long-poll.
  - Signed **receipt** (→ DELIVERED; 409 = do not execute) and signed **result** (→ EXECUTED/FAILED with stable codes, `docs/api/failure-codes.md`).
- **Expiry job** (30 s): `not_delivered_before_expiry` / `no_result_before_expiry`.
- Heartbeat now returns `pending_commands`, the effective interval and the policy version.
- **Agent security events**: `POST /v1/security-events`, device-signed and idempotent by `event_id`. A validly signed refusal fails the command as `agent_rejected`; an invalid signature raises `signature_mismatch`.
- **Policy engine**: policy version = global epoch. Merge order device > customer > global; settings: heartbeat interval and lock allowed. Endpoints: draft, edit draft, publish (step-up, publisher ≠ author, supersedes the policy for the same scope) and retire.
- **Interim CRM entry**: customers, contracts, consent flags (step-up, audited) and dispatch (`POST /v1/devices/{id}/assignments`). Device detail now shows the assignment.
- `GET /v1/fleet/summary`.

**Agent**
- `Rdc.Agent.Core`:
  - `CommandValidator`: the 7 rules, in order, with signature first.
  - `CommandJournal`: persisted replay cache and stored signed results.
  - `CommandProcessor`: validate → journal → signed receipt → execute once → signed result, re-sent until acknowledged; refusals become signed security events.
  - The backend's `Jcs.cs` is compiled in as linked source.
- Service:
  - `CommandWorker`: 25 s long-poll, back-off.
  - `SessionBridge`: named pipe `rdc-session-host` with an ACL (deny NETWORK; client session taken from the OS); starts the host on demand via `CreateProcessAsUser` (ADR-0011).
  - The heartbeat reports the applied policy version.
- `RdcSessionHost`: shows "Your administrator has requested this device be locked. Save your work.", a 60-second countdown and *Lock now*, then calls `LockWorkStation()`. It reports `session_already_locked` if the session is already locked.
- MSI / CI: the session host is published into the agent folder and signed with it.

**Simulator**: `--commands N` makes every simulated device long-poll through the agent's own `CommandProcessor`. The run reports receipt latency, then replays forged envelopes.

**Admin UI**
- **Command Center**: p50/p95 delivery latency, state filter, correlation ID on every row.
- **Command detail**:
  - correlation ID on every history entry
  - receipt and result times shown separately
  - success only on *Executed (signed result received)*
  - offline message "queued until the device reconnects or the command expires at …"
  - approver panel: disabled for the requester, step-up prompt
  - cancel
- **Lock request safety UX** on the device page:
  - device and customer context
  - consent flag
  - plain-language explanation of what will happen
  - typed reason
  - acknowledgement tick, plus a second tick for business-critical devices
- **Fleet Overview v1** and **Policy Manager v1** (the two-person publish is shown in the UI).

**Docs**:
- ADR-0010 (envelope and validation), ADR-0011 (session host and IPC), ADR-0002 updated (RabbitMQ decision with measurements)
- `failure-codes.md`, Phase 2 problem codes
- ASSUMPTIONS P2-1..P2-11
- threat model T2/T3/T4/T7 updated, T22–T26 added
- traceability RDC-005/007
- `physical-lock-test.md`, local-dev steps 7–8

## Verified
| Check | Result |
|---|---|
| Release build (backend + simulator, agent incl. session host) | 0 warnings, 0 errors |
| Backend unit / architecture / integration | 44 / 6 / **44** passed (8 new `CommandPipelineTests`) |
| Agent core tests | **27** passed (12 new `CommandTests`) |
| Agent rejects **wrong-device, replayed, expired, bad-signature, unknown-type** (plus unknown key, key not yet valid, unsigned, clock skew, stale policy) — automated | `CommandTests`: each rule; replay also survives a journal reload |
| Same, **e2e with the simulator** (real signed envelopes over mTLS) | wrong device → `WrongDeviceRejected`; replay → `ReplayRejected`; tampered / re-addressed / forged unknown type → `SignatureMismatch`; expired (device clock past expiry) → `ExpiredRejected`. Signed security events stored (`source=agent`, `signature_valid=true`) |
| Receipt and execution recorded separately | `delivered_at` + signed receipt vs `executed_at` + signed result; test asserts DELIVERED with `executed_at = null`, then EXECUTED |
| Offline device gets a queued lock only after reconnect and only before expiry | `Offline_device_receives_a_queued_command_only_after_reconnect_and_only_before_expiry`: heartbeat hints pending, expired command never delivered, its receipt → 409 (agent does not execute) |
| Independent approval; success only on signed result; one correlation ID | `Lock_needs_an_independent_approver_and_succeeds_only_on_the_signed_result`: self-approval 403, envelope verified against the pinned key, 7 transitions, 7 audit events with the same correlation ID |
| Consent / business-critical / catalogue / roles | REJECTED + 422 without `lock_allowed`; business-critical without ack refused, with ack accepted; IT Support cannot lock, Operations cannot request, wipe/notice 501, unknown type 400, unknown field 400 |
| Forged acks | Tampered receipt → `bad_signature` + `signature_mismatch`; another device cannot ack (404) |
| Long-poll wake-up | Poll returns within the test bound after a dispatch (no RabbitMQ in tests: in-process relay) |
| **p95 receipt latency < 60 s (simulator)** | 50 devices, 3 min, 100 commands over live RabbitMQ: 100/100 delivered, **p50 0.10 s, p95 0.15 s**, max 1.34 s (server `delivered_at − queued_at` p95 0.07 s); 296 heartbeats, 0 errors |
| Real laptop (HP, TPM key, dev user scope) | `refresh_inventory` queued → TPM-signed receipt in 0.23 s → executed with signed result 11 s later (WMI inventory) |
| Session host pipe on real Windows | Host connected; service read session 1 from the OS, which matches the process session |
| **User unlocks normally (physical lock)** | **Not run.** It would lock your screen during my session. Runbook: `docs/runbooks/physical-lock-test.md` (human) |
| Admin UI | Type-check + production build pass. **Not visually checked** (OIDC sign-in cannot be scripted in headless Edge here) |
| NuGet / npm vulnerability scans | none |

## Assumptions used
P2-1..P2-11 in `docs/decisions/ASSUMPTIONS.md`. Key ones:
- one approver for lock
- lock only for dispatched devices with customer consent (default deny)
- policy check repeated at approval
- the global policy epoch invalidates commands signed before a publish
- interim manual entry of customers and contracts until the CRM sync
- the 60 s warning cannot be postponed; only the console session is locked

## Deviations
- **Session host start**: on demand via `CreateProcessAsUser` (the Phase 0 scaffold said the same). No Run key at logon (ADR-0011).
- **No customer/contract UI.** Interim entry is API-only. The real source is the CRM sync in Phase 3.
- **Rollout rings** are stored but not staged; every published policy applies fleet-wide (P2-6).
- **`unknown_type` e2e** can only be shown as a forged envelope, which fails the signature first: the backend cannot sign an unknown type by construction. The unknown-type rule itself is covered by unit tests.

## Risks and open questions
1. **Physical lock and unlock** must be run by you (runbook). Same for Dell and Lenovo.
2. **Policy publish invalidates queued commands** (`stale_policy_rejected`). This is intended, but operators need to know. Confirm you are happy with it.
3. **Lock UX decisions for you**: 60 s fixed, no postpone, "Lock now" offered, and only the console session is locked (RDP out of scope).
4. **T25**: a local user could impersonate the session host for their own session and report `ok` without locking. Accepted for the MVP; the host-binary check is planned for Phase 4.
5. Not yet load-tested at 10k held long-polls (Phase 4).
6. Carried over from Phase 1: make the repo private, MSI elevated install, privacy sign-off, residual-risk decision for no-TPM units.

## Next phase plan (Phase 3 — RDC-006, RDC-008)
- Customer notices: templates (author ≠ publisher), `show_notice` through the same signed pipeline, the session host's branded notice window, 7-day expiry.
- ERP integration with the CRM: inbox/outbox, idempotent sync of customers, contracts and flags. Retire the interim manual entry. Prove that an overdue event produces **zero** commands.
- Recovery case notes (append-only) and ERP case references.
- UI: notice templates, customer flags view, contract and assignment view from the sync.
