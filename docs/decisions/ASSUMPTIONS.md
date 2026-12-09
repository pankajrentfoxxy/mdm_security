# Assumptions and open-decision defaults

Every default below is configurable. "Phase" = first phase whose code depends on it.

## PRD open decisions (D1–D6)

| # | Default built on | Where it is configurable | Phase |
|---|---|---|---|
| D1 | Win 10 22H2, Win 11 23H2+, Pro/Enterprise x64; Home = heartbeat + lock only. Agent reports edition/build. | Minimum-build list + "unsupported OS" flag (Phase 1 config) | 1 |
| D2 | Customers may have local admin and Entra/AD/Intune. RDC never changes join state, accounts, GPO or MDM; reports them as inventory. | `customers.management_model` (`rdc_only`, `co_managed`, `customer_mdm`) | 0 (schema) |
| D3 | Mixed TPM 2.0 / 1.2 / none. TPM 2.0 → Platform Crypto Provider; else DPAPI machine software key. | `enrollments.key_protection`, shown in UI (ADR-0004) | 0 (schema) |
| D4 | Customer flags `management_disclosed`, `notices_allowed`, `lock_allowed`, default **false** (deny). Optional per-contract overrides. | `customers.*`, `rental_contracts.notices_allowed/lock_allowed` | 0 (schema) |
| D5 | Cloud-agnostic containers; Azure reference (PostgreSQL Flexible Server, Key Vault, Blob immutable), AWS documented; India region. | `IKms`, `IObjectStore`, `ObjectStore:Region` (default `ap-south-1`) | 0 |
| D6 | Wipe out of MVP; each future wipe purpose is its own command type. | Command catalogue (Phase 2) | 0 (arch test) |

## Additional assumptions (A1–A5 from the build prompt)

| # | Assumption | Phase |
|---|---|---|
| A1 | OIDC (Entra default) via generic JWT bearer validation; MFA checked from a configurable claim (`Auth:MfaClaim`, default `amr` contains `mfa`). | 0 |
| A2 | ERP = RentFoxxy CRM (Express + PostgreSQL); integration only via adapter, never shared DB. | 0 (schema), 3 |
| A3 | Heartbeat 10 min ±30% (5–15 configurable); stale after 3 missed, offline after 24 h. | 1 |
| A4 | Expiry: lock 24 h, notice 7 days. | 2 |
| A5 | Display IST (`Asia/Kolkata`); store UTC `timestamptz`. | 0 |

## Assumptions introduced in Phase 0

| # | Assumption | Impact if reversed |
|---|---|---|
| P0-1 | **Entra v2 access tokens may lack `amr` and `auth_time`.** The API uses `auth_time`, falling back to `iat`, for session age and step-up; MFA claim is configurable (e.g. `acrs` = an Entra authentication-context ID). Step-up = UI forces `prompt=login, max_age=0`, producing a new token with fresh `iat`. | Low: config change. Must be validated against the real Entra tenant before pilot. |
| P0-2 | Roles live in RDC (`role_assignments`), not in IdP groups. The IdP proves identity + MFA only. "Separate IdP group for admin vs finance" is enforced by the Entra app assignment, not RDC code. | Medium: mapping IdP groups → roles would add a sync job. |
| P0-3 | Users are auto-provisioned on first valid MFA sign-in **with no roles** (→ 403 everywhere). First Platform Admin(s) come from `Identity:BootstrapPlatformAdmins`, only while no active Platform Admin exists. | Low. |
| P0-4 | Role grant/revoke requires step-up and a reason; self-grant is refused (API + DB check). The two-Platform-Admin rule for elevated grants arrives in Phase 3 with the full role matrix. | Low. |
| P0-5 | `Idempotency-Key` is required on **admin** writes (stored per actor, replayed on retry, 422 on reuse with a different body). Agent writes are idempotent by `command_id`/`message_id` instead. | Low. |
| P0-6 | Customer flags are changed by **Security Approver** (with step-up). | Low: one matrix line. |
| P0-7 | Policy and notice-template publisher must differ from the author (DB check constraint). | Low. |
| P0-8 | Every new token with a later `auth_time`/`iat` is audited as `auth.login` (or `auth.step_up` within an 8 h session). | Low. |
| P0-9 | Finance has no `device_read` (data minimisation); recovery cases will show asset ID only. | Low. |
| P0-10 | Audit chain writes are serialised with one PostgreSQL advisory lock. Adequate for admin-rate traffic; revisit if agent security events become high-volume. | Low. |
| P0-11 | Dev ports avoid common clashes: PostgreSQL 15433, MinIO 9100/9101, OIDC 8081, API 5080, UI 5173. | None. |

## Assumptions introduced in Phase 1

| # | Assumption | Impact if reversed |
|---|---|---|
| P1-1 | Device client certs: 90 days, renewed by the agent when < 30 days remain (new key each time). CA key in KMS (`KeyPurpose.DeviceCa`). Revocation = enrollment status, no CRL/OCSP. | Low. |
| P1-2 | CSR keys accepted: ECDSA P-256 or RSA ≥ 2048 (what TPM 2.0 supports). | Low. |
| P1-3 | Enrollment tokens: 32 random bytes, SHA-256 stored, 24 h, single use; generating a new one invalidates older unused ones; the device moves `in_stock/returned/reimaging → provisioning`. A serial mismatch does **not** consume the token. | Low. |
| P1-4 | A second enrollment of an asset with an active enrollment returns 409 `asset_conflict`; re-enroll arrives with the Phase 4 lifecycle flows. | Low. |
| P1-5 | QC sign-off requires certificate OK + a heartbeat since enrollment. "Test notice OK" is shown as *Phase 3* (notices do not exist yet). Moves `provisioning → qc_passed`. | Low. |
| P1-6 | Presence: `online` on each heartbeat; job every 60 s marks `stale` after 3 × interval, `offline` after 24 h. Presence uses server receive time only. | Low. |
| P1-7 | Queued heartbeats (≤ 24 h, ≤ 300 per flush) are stored at agent clock clamped to the last 24 h and never change presence. | Low. |
| P1-8 | Inventory serial ≠ enrolled serial → 409 + `cert_invalid` (high) security event, nothing stored. | Low. |
| P1-9 | Unsupported OS = below Windows 10 22H2 (19045) or Windows 11 23H2 (22631), configurable (`OsSupport`). Flag only, never blocks. | Low. |
| P1-10 | Agent runs as LocalSystem in Phase 1 (ADR-0007). | Medium: Phase 4 split. |
| P1-11 | WiX **5** is used for the MSI. WiX 6+ requires accepting the Open Source Maintenance Fee EULA — a licensing decision for RentFoxxy. | Low: upgrade is mechanical. |
| P1-12 | Agent and admin APIs are separated by port (`AgentAuth:AgentPort`); behind a TLS-terminating gateway the forwarded cert header is trusted only with the gateway shared secret (ADR-0008). | Medium. |
| P1-13 | API JSON number handling is strict (numbers sent as strings are rejected). | Low. |
