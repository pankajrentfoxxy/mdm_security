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

## Assumptions introduced in Phase 2

| # | Assumption | Impact if reversed |
|---|---|---|
| P2-1 | Lock expires after 24 h (A4); standard commands default 24 h, max 7 days; minimum 5 min. Notice (7 days) lands in Phase 3. | Low: catalogue constants. |
| P2-2 | `session_lock` needs exactly **one** independent Security Approver; standard commands (refresh inventory/policy, collect health, rotate certificate) need none. | Low. |
| P2-3 | Lock is allowed only for a **dispatched** device on an **active** contract whose customer (or contract override) has `lock_allowed = true`; default deny (D4). A policy may disable lock, never enable it beyond consent. | Medium: product decision. |
| P2-4 | Policy check runs at request **and again at approval** (flags may change meanwhile). | Low. |
| P2-5 | Customers, contracts and dispatch are entered manually through the API until the CRM sync (Phase 3). `Erp:ManualEntry=false` switches it off. No UI for it in Phase 2. | Low. |
| P2-6 | Policy version = global epoch bumped by every publish/retire; commands signed under an older epoch are refused by the agent (ADR-0010). Rollout rings are recorded but all published policies apply fleet-wide until ring staging (Phase 4). | Medium. |
| P2-7 | Policy scopes merge device > customer > global; settings v1 = heartbeat interval (5–15 min) and lock allowed. | Low. |
| P2-8 | The lock warning is fixed at 60 s and cannot be postponed; "Lock now" is offered. Only the console session is locked (ADR-0011). | Medium: UX decision. |
| P2-9 | Wake-up via RabbitMQ topic exchange `rdc.events`; long-polls re-read the DB, so broker loss degrades latency (≤ 30 s), not correctness. | Low. |
| P2-10 | Agent long-poll holds 25 s (HttpClient timeout 40 s); server caps `wait` at 30 s. | Low. |
| P2-11 | A crash mid-execution is not retried (at-most-once); the command expires with `no_result_before_expiry`. | Low. |

## Assumptions introduced in Phase 3

| # | Assumption | Impact if reversed |
|---|---|---|
| P3-1 | The CRM has no contract table; the **sales order** (`sales_order_number`) behind the delivery challan is the RDC rental contract (docs/erp/mapping.md). | Medium: re-key contracts. |
| P3-2 | "On rental" = CRM `rented` or `on_demo`. Dispatch is sent on `in_transit → rented/on_demo`; return on `* → returned`. `on_demo → rented` sends nothing (open question). | Medium. |
| P3-3 | The CRM has no overdue-case record, so no overdue events are sent today. RDC stores overdue references only and never acts on them. | Low: the emitter is ready. |
| P3-4 | Consent flags are not in the CRM; they stay in RDC, default deny, set by Security Approvers with step-up. | Low. |
| P3-5 | HMAC-SHA256 webhooks, ±5 min, rotation by several secrets, separate secret per direction (ADR-0013). | Low. |
| P3-6 | Inbox retries 5× (30 s × 2ⁿ, cap 1 h) then dead-letters; outbox 10×; 4xx except 408/429 dead-letters at once. | Low: config. |
| P3-7 | Reconciliation every 60 min, read-only, never auto-corrects. | Low. |
| P3-8 | Presence events to the CRM: at most one per device per 15 min; an undelivered one is replaced by the newer state. | Low. |
| P3-9 | Notice placeholders: `{asset_id}` `{customer_name}` `{contract_id}` `{support_contact}`; ≤ 1,000 chars; notices expire after 7 days; payment notices need one independent approver, administrative none. | Medium: product decision. |
| P3-10 | Support contact = customer's `support_contact`, else `Notices:DefaultSupportContact`. | Low. |
| P3-11 | QC test notice is fixed RDC text; QC sign-off requires its signed result (replaces P1-5's "Phase 3" placeholder). | Low. |
| P3-12 | Break-glass: sealed IdP accounts listed in config, two-admin activation, 4 h, critical security event (ADR-0014). | Medium. |
| P3-13 | Audit export ≤ 50,000 rows, step-up and reason, logged with filters, row count, SHA-256 and seq range before the file is returned. CSV cells starting `= + - @` are prefixed with `'`. | Low. |
| P3-14 | Recovery cases are records only: opening, noting or closing one never sends anything to a device. Notes are append-only. | Low. |

## Assumptions introduced in Phase M0 (multi-tenant prompt)

| # | Assumption | Impact if reversed |
|---|---|---|
| M0-1 | Product display name is **Device Secure** (F1, founder). Code name stays RDC (projects, headers, settings). Display name comes from configuration. | Low: config. |
| M0-2 | Device Secure is a member of the DeviceSure brand family: same palette and font. Endorsed as "by DeviceSure" where both products appear. Merge naming (keep "Device Secure", or "DeviceSure Protect") is left to the founder. | Low: assets support both. |
| M0-3 | DeviceSure device link key = BIOS serial + manufacturer. The DeviceSure fingerprint is confirmation only, because it changes on part swaps. | Medium: M6 matching rule. |
| M0-4 | Tenant #1 (RentFoxxy) uses RentFoxxy's DeviceSure `Organization.id` if it is known before M1. Otherwise it gets a new UUID, linked later through `devicesure_org_id`. | Low. |


## Assumptions introduced in Phase M1

| # | Assumption | Impact if reversed |
|---|---|---|
| M1-1 | RentFoxxy's DeviceSure `Organization.id` was not known before M1, so tenant #1 has the fixed id `0194f3a2-7c1e-7b4d-9a61-5e2f8c0d1b01`. It is linked later through `tenants.devicesure_org_id` (M0-4). | Low: a link column, not the key. |
| M1-2 | The platform tenant has the fixed id `00000000-0000-4000-8000-000000000001` (slug `platform`). It owns no devices. | Low. |
| M1-3 | The existing static IdP (`Auth:Issuer`) belongs to RentFoxxy (`Auth:TenantId`). Other vendors use built-in accounts or their own OIDC issuer. | Low: config. |
| M1-4 | ERP/CRM sync stays single-tenant (RentFoxxy, `Erp:TenantId`) until per-tenant connectors in M4. Reconcile for other tenants answers 409 `erp_not_connected`. | Medium: M4 connector design. |
| M1-5 | Support grants are read-only (role Support) and last 4 h. There is no write-capable support mode. | Low: a new role if a write mode is ever needed. |
| M1-6 | The organisation slug is entered at sign-in rather than discovered from the email, so the same email can exist in two vendors without an enumeration oracle. | Low: UX. |
| M1-7 | The same BIOS serial in two tenants is flagged to the operator for review only and is never blocked: devices are resold between vendors. | Low. |

## Assumptions introduced in Phase M2

| # | Assumption | Impact if reversed |
|---|---|---|
| M2-1 | A component baseline is taken from the first inventory that lists parts. A person accepts a new one with a reason; the system never accepts one on its own. | Low. |
| M2-2 | A battery is "failing" when its full charge is under 50 % of design capacity. | Low: one constant (`InventoryAnalysis.WornBatteryRatio`). |
| M2-3 | Default offline alert after 3 days, settable per tenant (1–90). | Low: tenant setting. |
| M2-4 | Mass action = 10 or more sensitive or destructive command requests by one person within an hour. It alerts, it does not block. | Low: one constant. |
| M2-5 | Rate-limit defaults: 600 admin writes and 120 command requests per tenant per minute, 60 requests per device per minute, 120 public requests per IP per minute. | Low: config. |
| M2-6 | A release pauses itself after 3 devices report a failed or rolled-back install. The health window after an install is 10 minutes. | Low: constants. |
| M2-7 | New devices are in the `broad` update ring. Canary and pilot devices are chosen by hand. | Low. |
| M2-8 | Sanitisation methods: NIST 800-88 clear and purge, cryptographic erase, physical destruction, DeviceSure certified wipe. The evidence is a reference (e.g. a wipe report id), not a file. | Medium: M6 links DeviceSure wipe reports. |
| M2-9 | The watchdog runs every 5 minutes as SYSTEM and re-enables a disabled agent service. This is acceptable because the device is vendor-owned and the agent is disclosed. | Medium: product/legal decision. |
| M2-10 | NIC ids are HMAC-SHA256 of the MAC keyed with the device id; the MAC is never sent. | Low. |

## Assumptions introduced in Phase M3

| # | Assumption | Impact if reversed |
|---|---|---|
| M3-1 | The notice period before a Vendor Lock is 72 hours after an executed payment or administrative notice. Lost and stolen are exempt. | Medium: legal review; one constant (`VendorLocks.NoticePeriod`). |
| M3-2 | Unlock codes are 11 digits (10 plus a Luhn check digit), accepted within a counter window of 20. Temporary codes last 1–72 h. | Low. |
| M3-3 | 5 free code attempts, then a back-off from 15 minutes doubling to 24 hours. | Low: constants. |
| M3-4 | K_dev is DPAPI LocalMachine protected, not TPM-sealed, in M3. | Medium: M5 hardening. |
| M3-5 | Finance may request Vendor Locks and issue unlock codes, but never approve them. | Medium: a product decision; RBAC cells. |
| M3-6 | The check-in deadline is optional per device, 7–60 days, with warnings at 72 h and 24 h. | Low. |
| M3-7 | The credential provider ships but is off by default (`LOCKPROVIDER`) until the VM runbook passes. Until then, offline codes cannot be entered on the device. | High for offline unlock: enable per model after the runbook. |
| M3-8 | The watchdog restores only for warehouse and `rdc_only` devices, and is alert-only for co-managed and customer-MDM devices. Supersedes M2-9. | Low. |
| M3-9 | Only a Security Approver verifies a decommission. The Devisafe wipe certificate is signed with a platform key, not the tenant's. | Low. |

## Assumptions introduced in Phase U

| ID | Assumption | Risk if wrong |
|---|---|---|
| U-1 | A business customer differs from a vendor only in wording; features and guardrails are identical (ADR-0023). | Low: one mapping file. |
| U-2 | Business customers send employees and assignments through the existing CRM events, not a separate HR connector. | Medium: an HR connector in M4 if buyers ask. |
| U-3 | The device notice shows the tenant's display name as the sender. | Low. |
| U-4 | Times in the console are shown in IST for every tenant. | Medium: per-tenant time zone before selling outside India (M4). |
| U-5 | The demo data (`rdc-sim --demo`) uses fictional companies and is for local and staging use only. | Low. |


## Assumptions introduced in Phase S

| ID | Assumption | Risk if wrong |
|---|---|---|
| S-1 | Staging may share the VPS with the live DeviceSure site, isolated by Docker and its own nginx site (ADR-0024). | Medium: a separate VPS if load or risk grows. |
| S-2 | Staging uses DEV-labelled, server-generated keys and CA; they never become production keys. | Low. |
| S-3 | The test laptop installer is unsigned until a code-signing certificate exists. | Low for a test laptop; blocker for customers. |
| S-4 | MinIO 2025-09 (last official image) is acceptable for staging object storage. | Low; production uses managed S3. |

## Assumptions introduced in Phase T1

| ID | Assumption | Risk if wrong |
|---|---|---|
| T-1 | Windows lets a LocalSystem service read the location when the user has location on. | Medium: the reading moves to the session host (`lost-mode-test.md`). |
| T-2 | A customer contract that discloses management also covers Lost mode and the software list. | High: legal must confirm or the disclosure needs its own flag. |
| T-3 | 90 days is the right period for positions. | Low: one constant. |
| T-4 | Alerts may go by email without device owner or customer names. | Low. |

## Assumptions introduced with remote wipe (ADR-0026)

| ID | Assumption | Risk if wrong |
|---|---|---|
| W-1 | A LocalSystem service can start `doWipeProtectedMethod` on a Pro laptop that is not enrolled in another MDM. | High: proven only by `test-lab.md`. |
| W-2 | The contract flag "management disclosed" also covers wipe. | High: legal must confirm before customer use. |
| W-3 | Two hours is long enough for the last reports before the reset. | Low: one constant. |
