# Phase 1 Report — Enrollment, identity, heartbeat, inventory (RDC-001..004)

## Built
- **Device registry** (RDC-001): register / edit (reason ≥ 10 chars, audited) / list (presence, lifecycle, serial-or-asset search, cursor) /
  Device Detail aggregate (identity, latest heartbeat, inventory, hardware revision, open alerts, QC status, unsupported-OS flag).
- **Enrollment** (RDC-001/002): single-use 24 h tokens (hash stored, shown once, older tokens invalidated); `POST /v1/devices/enroll`
  validates token + BIOS serial, issues a 90-day client certificate from the agent's CSR, returns CA + command-signing public keys +
  heartbeat config; certificate renewal; everything audited (enrollment as actor `agent`).
- **Private device CA** backed by the KMS (`KeyPurpose.DeviceCa`; the KMS now has separate keys for command signing, device CA and
  audit digests). Dev CA self-bootstraps; production CA is a human ceremony (`docs/runbooks/device-ca.md`).
- **Agent authentication** (ADR-0008): separate agent port with TLS client certificates, or gateway-forwarded cert + shared secret;
  chain to RDC CA + active enrollment by thumbprint; unknown/revoked → 401 + security event. Admin tokens are not device identities.
- **Telemetry allow-list v1** (RDC-003/004, ADR-0009): JSON Schemas in `shared/telemetry/` used byte-for-byte by backend and agent tests;
  unknown field → 400 `unknown_field`, nothing stored. Heartbeats into the monthly-partitioned table; inventory stored only on change;
  hardware revisions upserted; serial mismatch → 409 + high security event; queued-heartbeat backlog endpoint.
- **Presence job** (missed heartbeats only) and heartbeat partition job. `GET /v1/security-events`.
- **Windows agent**: WMI/registry collectors (read-only), TPM 2.0 key via Platform Crypto Provider else non-exportable software key,
  CSR + enrollment, cert in the Windows store, mTLS heartbeat with jitter, capped exponential back-off, 24 h gzip heartbeat queue with
  flush, daily inventory, auto-renewal, `--collect` and dev `--dev-user-scope` modes.
- **MSI** (WiX 5): disclosed LocalSystem service, restart ×3, `AGENT_ENDPOINT` / hidden `ENROLL_TOKEN`, settings key and data folder
  ACL'd to SYSTEM + Administrators. CI builds it and signs exe + MSI only when humans add the signing secrets.
- **Simulator v1** (`rdc-sim`): registers, enrolls (own keys/CSRs) and heartbeats N fake agents over real mTLS; reports p50/p95/p99.
- **Admin UI**: Devices list + register form, Device Detail v1 with a 48-hour heartbeat timeline (light/dark, hover, table view),
  Enrollment and QC screen (token shown once with the msiexec line, live checks, sign-off).
- Docs: ADR-0007/0008/0009, device-CA and physical-test runbooks, evidence script, threat model T18–T21, assumptions P1-1..13.

## Verified
| Check | Result |
|---|---|
| Release build (backend + simulator, agent) | 0 warnings, 0 errors |
| Backend unit / architecture / integration | 44 / 6 / 36 passed (Testcontainers PostgreSQL 16) |
| Agent core tests (incl. payloads vs shared schemas, jitter, back-off, 24 h queue) | 15 passed |
| Duplicate serial / duplicate asset ID rejected | `Serial_and_asset_conflicts_are_rejected` |
| Telemetry from unenrolled, revoked or foreign cert rejected and logged | `Unknown_revoked_or_missing_certificates_get_401_and_a_security_event` |
| Unknown telemetry fields rejected, nothing stored | `Unknown_telemetry_fields_are_rejected_and_not_stored` (+ backlog test) |
| Stale and offline purely from missed heartbeats | `Presence_comes_only_from_missed_heartbeats` |
| Physical laptop: HP | Enrolled with **TPM** key over real mTLS, heartbeat + inventory, QC passed — `docs/evidence/phase-1/hp-victus-16.md` (dev user-scope, not MSI) |
| Physical laptop: Dell, Lenovo | **Not done** — needs your hardware (runbook ready) |
| Port separation (live) | admin route on agent port → 404; agent route on admin port → 404 |
| Simulator: 50 devices, 1.5 min, 20 s interval | 50/50 enrolled in 1.4 s; 223 heartbeats, 0 errors; p50 21 ms, p95 46 ms, p99 54 ms |
| MSI | Builds (31 MB, unsigned); ServiceInstall LocalSystem, `ENROLL_TOKEN` in MsiHiddenProperties, SDDL ACLs present (table inspection). Not installed: no admin rights in this session |
| Heartbeat chart | Rendered in headless Edge, light and dark, checked by eye; colour validated |
| NuGet / npm vulnerability scans | none |
| Phase 0 CI on GitHub | ci + CodeQL green |

## Assumptions used
P1-1 … P1-13 in `docs/decisions/ASSUMPTIONS.md` (cert lifetime/renewal, CSR key types, token rules, QC rules, presence thresholds,
backlog semantics, unsupported-OS builds, LocalSystem, WiX 5, port separation, strict JSON numbers).

## Deviations
1. **Agent runs as LocalSystem** (spec/threat model said virtual account) — ADR-0007; split planned for Phase 4.
2. **"Test notice OK" in QC** is shown as "Phase 3" — notices do not exist yet.
3. **WiX 5 instead of the latest WiX** — WiX 6+ needs a maintenance-fee EULA acceptance (your decision).
4. **Re-enroll** of an already-enrolled asset returns 409 until the Phase 4 lifecycle flows.
5. Physical evidence so far covers **HP only**, in dev user-scope mode, not an MSI install.

## Risks and open questions
- Please run the physical test on a Dell and a Lenovo, and the MSI install on any one laptop (elevated).
- Residual risk for no-TPM / TPM 1.2 units (software key can be extracted by a local admin): accept or not?
- Privacy sign-off on telemetry allow-list v1 (ADR-0009) is needed before the pilot.
- The GitHub repository is **public**; make it private before more internal detail lands there.
- Gateway choice (Azure Application Gateway mTLS vs direct Kestrel) for production — ADR-0008 supports both.
- Security-event flood from a broken agent (T21) — de-duplication in Phase 4.

## Next phase plan (Phase 2 — RDC-005, RDC-007)
Command state machine and policy engine with customer flags; KMS ES256 signing over JCS; outbox → RabbitMQ; agent long-poll;
agent-side validation (signature, device binding, nonce replay cache, expiry, skew) with security events; receipt and result messages;
session host with the 60-second warning and normal Windows lock; expiry scheduler; Command Center, Fleet Overview v1, Policy Manager v1.
