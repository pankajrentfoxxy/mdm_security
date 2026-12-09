# Phase M0 Report: audit and gap report

Prompt: *RDC Final Build Prompt — Multi-tenant Vendor Device Protection* (Dec 9, 2026). This prompt replaces the MVP prompt. M0 contains no feature code. It adds the audit, the plan, the UI/UX plan, the test process and the brand (`docs/brand/`).

**Product name (F1, answered by the founder): Device Secure.** "RDC" stays the code name (projects, namespaces, headers such as `RDC-Signature`, and the `rdc.tenant_id` setting). Every user-facing surface shows "Device Secure", and the platform display name is configurable. The product is planned to move under **DeviceSure** later; §8 describes the brand architecture that makes that move a relabel, not a redesign.

## Phase Report (prompt format)

### Built
- **Audit and gap report:** this file. Every prompt section is mapped to exists, change or new (§4), with the superseded ADRs, assumptions, docs and tests (§5), the DeviceSure facts (§6), and the refined M1–M7 slices (§7). No feature code.
- **UI/UX plan:** §8, covering surfaces, information architecture and the rules for dangerous actions.
- **Test process:** §9, covering layers, the lab, the evidence format and the S1–S22 coverage map.
- **Brand: Device Secure** (F1).
  - `docs/brand/README.md`: architecture, logo rules, contrast-checked palette and type.
  - `docs/brand/logo/*.svg`: mark, lockup, endorsed lockup, mono mark, favicon.
  - `docs/brand/tokens.css`, `docs/brand/voice.md` (customer-surface copy rules and templates) and `docs/brand/preview.html`.
- **Assumptions:** `M0-1` to `M0-4` in `docs/decisions/ASSUMPTIONS.md`.

### Verified
| Check | Result | Evidence |
|---|---|---|
| Existing suites pass | ✅ unit 47, architecture 6, integration 59, agent 28, crm-module 4, UI 3 | §3; CI run 48250187208 |
| Simulator | ✅ 100/100 delivered, p95 0.13 s, forged envelopes refused | §3 |
| Gap map covers every prompt section | ✅ | §4 (each row references its prompt section) |
| Brand colours meet WCAG AA for text | ✅ text/action shades ≥ 5.2:1; logo-only shades marked "not for text" | `docs/brand/README.md` colour table |
| No feature code changed | ✅ | The commit touches `docs/` only |

### Assumptions used / superseded ADRs
`M0-1` to `M0-4` and defaults F2–F13 (§10). Superseded and amended items are in §5. They take effect in the phase that changes the behaviour.

### Deviations from the prompt
- **Device linking.** DeviceSure devices are linked by **BIOS serial + manufacturer**, with the fingerprint as confirmation only, because DeviceSure's fingerprint changes on SSD, battery or Wi-Fi swaps (§6.1).
- **QC events.** DeviceSure has no `qc.completed` event. M6 consumes `certificate.issued` until DeviceSure adds it.

### Risks and questions for the founder
See §11 and the blockers in §2.

### Next phase plan
See §12. On "Start the next phase", M1 multi-tenancy begins with the tenancy kernel.

## 1. Guardrails confirmed

Device Secure is for **vendor-owned laptops only**. Every enrolled device carries an ownership-proof reference, and personal devices are never enrolled.

**The agent is always disclosed:** tray icon, Programs and Features entry, and a first sign-in disclosure. **Content is never collected**: no screenshots, recording, keystrokes, clipboard, camera, microphone, browser history, files, messages or passwords, on any plan.

**Humans decide.**
- A payment, overdue or ERP event can create a reminder or a case, but never a lock or wipe.
- Every lock needs a named requester, a reason, and approval by a different person. Every wipe needs approval by two different people plus a legal authorisation record.
- A single-user tenant cannot turn on Protect or Recover until it adds a second approver.
- The only automatic restriction is the **check-in deadline**, which the vendor assigns per device and which is disclosed in the contract, with warnings first.

**Vendor Lock never deletes, encrypts or alters customer data.** The lock screen states facts (vendor, reason category, support, how to pay or dispute) and never threatens or shames.

**We never weaken security.** Defender, BitLocker, Secure Boot, firewall and Windows Update are never switched off.

**Location is optional.** It is collected only when the tenant enables it, the contract permits it and the device shows a disclosure. Precise location is used only in Lost or Recovery mode, with a visible banner.

**Tenancy guarantees:**
- **Isolation is a release blocker.** Every tenant row is enforced twice, by the application filter and by PostgreSQL RLS.
- **Keys are per tenant.** Each tenant has its own signing key, device CA and unlock root.
- **The operator can stop abuse.** It can suspend a tenant, freeze its commands and release its devices, and every operator action is visible to the tenant.
- **Tenant exit releases every device**, and **a vendor's unpaid bill never locks an end customer's device**.

**Audit** stays append-only and hash-chained, with one chain per tenant.

**Only documented mechanisms are used.**
- Credential Provider and Filter COM interfaces.
- `MDM_RemoteWipe` through the WMI Bridge.
- OEM BIOS tools (Dell Command | Configure, HP BCU, Lenovo WMI).
- The Windows Location API and Microsoft Graph.

No kernel drivers, exploits or undocumented firmware writes are used, and the agent is never hidden.

**No claim of "cannot be bypassed".** Every surface states which layer protects against what. Where a convenience or test conflicts with these rules, the guardrail wins.

## 2. Blockers

**M0 has no blockers.** The founder or a human must resolve these before the phase that needs them:

| # | Blocker | Needed by | Owner |
|---|---|---|---|
| B1 | **Platform root key custody (F3):** two named people, KMS admin split, and the runbook signed | End of M1 | Founder |
| B2 | **Code-signing certificate (EV/OV)** for the agent, the **C++ credential provider** and the MSI. Windows refuses unsigned credential providers in real use. | M2 (updater), M3 | Founder |
| B3 | **Test lab:** this dev machine runs **Windows 11 Home, which has no Hyper-V**. M3 needs VMs with snapshots (Hyper-V on a Pro/Enterprise host, or VirtualBox/VMware) plus one physical unit each of Dell, HP and Lenovo pilot models. Wipe tests need a **dedicated unit**. | M2 VMs; M3 and M5 physical | Founder / IT |
| B4 | **Hosting subscription** (F2 default: Azure Central India) for KMS (Key Vault Managed HSM or Premium), PostgreSQL and the service bus | M1 (key design), M7 (production) | Founder |
| B5 | **Provider accounts:** Razorpay (F10), an SMS/WhatsApp provider, and transactional email | M4 | Founder |
| B6 | **Legal:** terms of service, acceptable use policy, the vendor "device management and restriction clause", privacy notice, DPDP Act 2023 and Rules, IT Act, consumer protection | Draft in M4/M5; signed before M7 go-live | Founder + counsel |
| B7 | **Shared IdP choice for DeviceSure (F11)** | M6 | Founder |
| B8 | **RentFoxxy CRM overdue flag (F12)** and applying the Phase 3 hook | M4 (connector) | Founder |

## 3. Current state (verified)

| Check | Result | Evidence |
|---|---|---|
| Backend build, 0 warnings | ✅ | commit `3783931` |
| Unit / Architecture / Integration | 47 / 6 / 59, 0 failed | Local run on `3783931` today; CI run 48250187208 green (backend, agent, admin-ui, crm-module, sbom). CodeQL green. |
| Agent core tests | 28, 0 failed | Same commit |
| CRM module / admin UI tests | 4 / 3, 0 failed | Same commit |
| Simulator: 50 devices, 3 min, 100 commands | 296 heartbeats, 0 errors; 100/100 delivered, p95 0.13 s; 6/6 forged envelopes refused | Same commit |

**M0 changed no code**, so these results stand for M0.

**Size of the M1 retrofit:**
- **29 tables**, of which **27 are tenant-owned**. The exceptions are `idempotency_records` (keyed by actor, but gains `tenant_id`) and `outbox_messages` (gains `tenant_id`). `heartbeats` is **partitioned**, and RLS has to be applied per partition through the parent.
- **71 mapped endpoints in 15 files.**
- `audit_events` has **one global hash chain**. It becomes tenant #1's chain, and a separate chain starts for platform events.

## 4. Gap map: every section of the prompt

Legend: **E** = exists and is kept, **C** = exists but changes, **N** = new. *Phase* = the phase that delivers it.

| Prompt section | Item | State | Phase | Notes and existing code |
|---|---|---|---|---|
| Product vision / plans | Track / Protect / Recover plans, per-device billing, feature flags per command | N | M4 (flag gating in M1) | The `Catalogue` in `CommandService.cs` gets a `PlanFeature` per command type |
| Actors | Platform operator, vendor admin, ops/technician, finance, security approver, end customer | C | M1 | Today: 7 single-company roles (`Rbac.cs`). These become 9 tenant roles plus 3 platform roles. |
| Vendor journey 1–2 | Sign-up, KYC, plan, tenant keys and CA | N | M4 (keys and CA in M1) | |
| Vendor journey 3 | Silent MSI with a tenant enrollment token; first sign-in disclosure | C / N | M1 token, M4 disclosure | Enrollment tokens exist (P1-3) and gain tenant scope |
| Vendor journey 4 | Link device to customer and contract: by hand, CSV, API, connector | C / N | M4 | Manual entry and the CRM exist (P2-5, Phase 3) |
| Vendor journey 5–6 | Tracking, alerts, Lock with reason and approval | C / N | M2 alerts, M3 lock | Approvals exist (Phase 2) |
| Vendor journey 7 | Return → DeviceSure QC → release or re-enroll | N | M2 lifecycle, M6 QC | |
| Guardrails: changes | Vendor Lock; wipe; location; check-in deadline | N | M3, M5, M5, M3 | Superseding ADRs (§5) |
| Guardrails: kept | Ownership proof per device | N | M1 field, M4 UI | `devices.ownership_proof_ref`, `ownership_type` |
| | Disclosed agent: tray, Programs and Features, disclosure | C / N | M4 | The MSI already shows in Programs and Features (WiX). Tray and disclosure are new. |
| | Never-collected list | E / C | M2 | Allow-list (ADR-0009). v2 adds component serials, posture and location under a superseding ADR. |
| | Payment event never locks; requester ≠ approver; wipe needs 2 approvers; single-user tenant blocked | E / C / N | M1, M3, M5 | `Overdue_event_produces_zero_commands_and_zero_notices`, `self_approval` and the DB trigger exist |
| | Lock never alters data | N | M3 | Test hashes a folder before and after |
| | Lock-screen fairness | N | M3 | Copy rules in `docs/brand/voice.md` |
| | Never weaken security | E | — | Code-review rule plus posture read-only |
| | Operator suspend, freeze, release; operator actions visible | N | M4 / M5 | |
| | Tenant exit releases devices | N | M5 | |
| | Append-only audit, chain per tenant | C | M1 | Chain is global today |
| | Legal review, clause template | N | M4 draft, M7 sign-off | |
| Scenario matrix S1–S22 | Detection, response and a test for each | mostly N | M2–M5 | See §7.3 |
| Multi-tenancy | `tenant_id` everywhere, composite FKs, RLS, `rdc.tenant_id` per transaction, non-BYPASSRLS app role, audited operator views | N | M1 | `RdcDbContext` already sets roles; `rdc_app` exists (non-owner) |
| | Tenant id only from token or certificate; mismatch rejected and audited | N | M1 | Actor model in `Rdc.Platform` |
| | Per-tenant uniques plus cross-tenant serial alert | C | M1 | `devices.serial_number` unique today |
| | Tenant id on messages, outbox, storage paths, logs | N | M1 | RabbitMQ `rdc.events` routing keys gain tenant |
| | Arch test: no query bypasses the tenant filter; cross-tenant 404 suite | N | M1 | Extends `ArchitectureTests` and the role-matrix test |
| | RentFoxxy back-fill migration (dry-run, row counts) | N | M1 | |
| | Id compatible with DeviceSure `Organization.id` | N | M1 | See §6 |
| Keys per tenant | Signing key, CA intermediate, unlock root, rotation, compromise runbook | C | M1 | Today: one platform signing key (ADR-0003) and one device CA (ADR-0008) |
| Identity | Built-in accounts: email, password, TOTP or passkey | N | M1 | Today: OIDC only (mock IdP in dev) |
| | Per-tenant SSO (OIDC; SAML later) | N | M1 OIDC, M4 SAML | |
| | Per-tenant roles, step-up, break-glass | C | M1 | ADR-0014 |
| | Support grants (4 h, tenant-approved, flagged) | N | M1 | Same pattern as break-glass |
| Onboarding | Sign-up → verify email → KYC → review → plan → keys → token; suspension | N | M4 (suspension in M1) | |
| Vendor Lock | Request flow (reason category, 20-char reason, evidence, notice period, dispute check, approver override) | N | M3 | Uses the existing approval pipeline |
| | 5-min warning; restricted mode; credential provider and filter (C++); state store; Safe Mode | N | M3 | The session host already shows warnings (ADR-0011) |
| | Fail-safe, kill switch, technician recovery code | N | M3 | |
| | Unlock codes: HKDF device key, 10+1 digits, offline verify, single use, permanent or temporary, back-off | N | M3 | |
| | Check-in deadline with warnings, monotonic time, `clock_tamper` | N | M3 | |
| | `session_lock` and `show_notice` stay | E | — | |
| Wipe | `MDM_RemoteWipe`, Graph alternative, 3 purposes, 2 approvers, legal record, safeguard, `WIPE_SENT_UNVERIFIED` | N | M5 | Removes `No_wipe_capability_exists_in_the_mvp`; ADR-0006 gains a state |
| Persistence | Watchdog, service recovery, Safe Mode registration | N | M2 | |
| | Standard-user check | N | M2 | Inventory field `local_admin_signed_in` |
| | BIOS supervisor password (Dell, HP, Lenovo), escrow | N | M3 | |
| | BitLocker key escrow | N | M3 | |
| | Autopilot check (Graph) | N | M5 (P1) | |
| | OEM persistence partner (interface and matrix only, F9) | N | M5 | |
| | Protection-layer checklist on the device page | N | M3 | |
| Tracking | Component serials, SMART, battery, posture, admin present, optional username and software list | C | M2 | Telemetry schema v2 plus ADR |
| | Coarse IP location, precise in Lost mode, 90-day retention, audited views, geofence | N | M5 | |
| Alerts | Catalogue, rules, statuses, owners | C | M2 catalogue, M4 rules and channels | `security_events` exists; alerts become the vendor-facing layer |
| | Channels: in-app, email, SMS, WhatsApp, webhooks, digests, quiet hours | N | M4 | |
| End customer | Disclosure, tray app, notices, portal (QR) | C / N | M4 disclosure and tray, M5 portal | Notices exist (ADR-0012) |
| Integrations | Portal-only, CSV, public API with keys, outbound webhooks, connector framework | C / N | M4 | ERP inbox/outbox and HMAC exist (ADR-0013) |
| | RentFoxxy CRM moves behind the connector interface | C | M4 | `erp-adapter/crm-module` behaviour unchanged |
| Billing | Plans, subscriptions, metering, Razorpay (Stripe adapter), quota, vendor non-payment grace | N | M4 | |
| DeviceSure | Stage 1: org link, SSO ADR, passport link, QC events, licence map, provisioning hand-off | N | M6 | §6 |
| | Stage 2 portal spec, Stage 3 merge plan | N | M6 | |
| Data model | 16 new or changed entities | N / C | M1–M5 | Listed per phase in §7 |
| New commands | 14 commands | N | M3 (lock, unlock, deadline, BIOS, BitLocker), M5 (lost, locate, wipe ×3, release) | |
| New API areas | `/v1/platform`, `/v1/tenant`, device actions, alerts, disputes, `/v1/public`, DeviceSure, portal | N | M1–M6 | OpenAPI stays generated and checked in |
| M2 original Phase 4 | Tamper, lifecycle, decommission verifier, signed updater with rings, rollback, kill switch, service-account split, rate limits, backup | C / N | M2 | `decommission_records` table exists; the updater is a stub; LocalSystem (P1-10) |
| Scale and launch | 20k devices / 50 tenants load test, threat model v2, runbooks, pilot, go-live | N | M7 | The simulator exists (50 devices) |

## 5. Superseded or amended ADRs, assumptions, docs and tests

Rule 4 of the prompt applies: each item is superseded in the phase that changes the behaviour, in the same commit as the code.

| Item | Today | Becomes | Phase |
|---|---|---|---|
| ADR-0001 modular monolith | 13 modules | Amended: + Tenancy, Platform, Billing, Alerts, Integrations, Lock modules | M1+ |
| ADR-0003 signing algorithm | One platform command-signing key | Amended: one key per tenant, `key_id` scoped by tenant, rotation with overlap | M1 |
| ADR-0008 device CA | One device CA | Superseded: platform root → **per-tenant intermediate**; agent pins its tenant chain | M1 |
| ADR-0010 signed envelope | No tenant in the envelope | Amended: envelope carries `tenant_id`; agent rejects any other tenant's key | M1 |
| ADR-0004 key protection | Device key only | Amended: TPM-sealed (or DPAPI) unlock key `K_dev` | M3 |
| ADR-0006 command states | No wipe states | Amended: `WIPE_SENT_UNVERIFIED`, `WIPE_VERIFIED` | M5 |
| ADR-0007 process model | LocalSystem | Superseded: service-account split, privileged helper | M2 |
| ADR-0009 telemetry v1 | "Never add: MAC addresses, user names, installed apps, location" | **Superseded by v2:** component serials incl. built-in adapter MACs; optional username and software list (tenant-enabled, disclosed); location in its own schema | M2, M5 |
| ADR-0011 session host | Lock = `LockWorkStation` only | Kept for `session_lock`. **New ADR:** Vendor Lock via credential provider and filter | M3 |
| ADR-0012 notices | Single tenant | Amended: branding per tenant | M4 |
| ADR-0013 ERP sync | One CRM, global secrets | Superseded: connector framework, per-tenant secrets, public API | M4 |
| ADR-0014 break-glass | Global | Amended: per tenant, plus platform support grants | M1 |
| P0-1 to P0-3 (Entra / IdP-only identity, bootstrap admins) | OIDC only | Amended: built-in accounts with TOTP/passkey and per-tenant SSO | M1 |
| P2-3 (lock needs `lock_allowed` consent) | Customer flag | Kept for `session_lock`. Vendor Lock adds the contract **restriction-clause flag** and the notice period | M3 |
| P2-8 (60-s warning, console lock only) | | Kept for `session_lock`. Vendor Lock: 5-minute warning | M3 |
| P1-10 (LocalSystem) | | Closed by the M2 split | M2 |
| P3-1 to P3-14 | RentFoxxy-specific | Become tenant #1 connector facts | M4 |
| README guardrail paragraph | "no location, no wipe, normal lock only, offline devices cannot be locked" | Rewritten with the honest-limits table | M1 (rewrite), updated M3/M5 |
| `docs/privacy/data-inventory.md` | No location; no component serials | New rows per phase; DPDP notes | M2, M3, M5 |
| `docs/api/problem-codes.md` | 501 `not_supported` for wipe | Wipe codes | M5 |
| Test `No_wipe_capability_exists_in_the_mvp` and the `wipe_device` → 501 assertion | | Replaced by wipe guard tests: 2 approvers, legal record, plan gate | M5 |
| Telemetry schema descriptions ("Never add: … MAC addresses …") | | Updated with v2 | M2 |

## 6. DeviceSure: what exists and how Device Secure connects

Read-only review of `pankajrentfoxxy/devicesure` at commit `205d039` (local checkout). Nothing was changed or run, and no data or secrets were read. Paths are relative to that repo.

### 6.1 Facts that shape the design

| Area | DeviceSure today | Consequence for Device Secure |
|---|---|---|
| Organisation | `Organization.id` is a Postgres UUID (`@default(uuid())`), with `type` `INTERNAL_WAREHOUSE` or `VENDOR` and branding fields (`brandName`, `logoUrl`, `accentColor`). Rows are scoped by `organizationId` **in application code only**: no RLS, no Prisma middleware (`packages/database/prisma/schema.prisma:122-146`, `packages/security/src/tenant.ts:16-24`). The local default org is the fixed `aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa`. | `tenants.id` is a UUID, so one organisation can carry the same id in both products. Device Secure adds RLS on top, and does not rely on DeviceSure's application-only isolation. Tenant branding fields mirror DeviceSure's, to ease the merge. |
| Identity | Email + password (scrypt), a hand-rolled **HS256** access token (15 min), and a rotating refresh cookie. The org travels in the `org` claim. 7 roles (SUPER_ADMIN … VIEWER). **No OIDC, SSO or SAML** (`packages/security/src/jwt.ts`, `apps/api/src/auth/*`). | Device Secure must **not** accept DeviceSure tokens directly: an HS256 token would mean sharing DeviceSure's signing secret. This confirms the F11 default, a **shared OIDC IdP** with `org_id` and roles as claims. DeviceSure needs its own OIDC change (outside this project). |
| Licences | INTERNAL and VENDOR licences, `maxAgents`, `maxTechnicians`, `featureFlags` (BASIC_QC, FULL_QC, REPORTS, CERTIFICATES, QR_VERIFICATION, DEVICE_HISTORY, OFFLINE_MODE, API_ACCESS, BULK_QC, ADVANCED_ANALYTICS). Offline entitlements signed with Ed25519. | None of these flags covers protection. The M6 licence map proposes new DeviceSure flags `PROTECT_TRACK`, `PROTECT_LOCK` and `PROTECT_RECOVER`, mapped to the Track, Protect and Recover plans. Device Secure keeps its own billing until the merge. |
| Device identity | The fingerprint is SHA-256 of manufacturer, model, BIOS serial, system UUID, motherboard, BIOS **version**, CPU, **SSD, battery and network serials**. Passport matching uses the exact fingerprint first, then chassis serial + brand (`packages/contracts/src/identity.ts:27-70`, `packages/passport/src/match.ts`). | **The fingerprint changes when an SSD, battery or Wi-Fi card is swapped, or the BIOS is updated.** Device Secure links by **BIOS serial + manufacturer** as the primary key, with the fingerprint as confirmation only. Any disagreement is recorded as a link mismatch for review. This is a deviation from the prompt's "BIOS serial plus fingerprint" match. |
| Passport components | 8 component kinds (SSD, RAM, BATTERY, GPU, WIFI, MOTHERBOARD, DISPLAY, CPU), each with an `identityKey` (`KIND:serial:…` / `KIND:model:…` / `KIND:unsupported`). The diff ignores unsupported-to-unsupported changes (`packages/passport/src/extract.ts`, `diff.ts`). | M2 telemetry v2 uses **the same kinds and `identityKey` format** and the same diff rules, so a DeviceSure passport can become the Device Secure baseline without translation (M6). |
| QC and certificates | 14 session states. Full QC certificates are signed with **Ed25519** (the phase-9 doc says HMAC, but the code is Ed25519). There is a public verify page at `/verify/:id` and `GET /certificates/public-key`. Only one active key is supported; there is no rotation. | Device Secure can verify a certificate independently, using the public key and the canonical JSON, and store it as return-QC evidence. Flag to the DeviceSure team: the doc mismatch, and the lack of key rotation. |
| Events | Outbound webhooks exist: `certificate.issued`, `certificate.revoked`, `session.failed`, `device.components_changed`, `laptop.collected`. Signature is `X-DeviceSure-Signature: t=…,v1=HMAC(secret, "t.body")`. 5 retries. An in-process sweeper means a single instance only (`apps/api/src/integrations/webhooks.service.ts`). **There is no `qc.completed` event.** | The M6 intake verifies **DeviceSure's existing scheme**: a separate verifier, because Device Secure's own scheme also signs method and path. It consumes `certificate.issued` and `device.components_changed` now. `qc.completed` (needed for Basic QC and for returns) is specified for DeviceSure to add. Until it exists, a return closes on `certificate.issued` or a reasoned manual override. |
| Integrations | `dsk_…` API keys with read scopes, CSV/JSON exports, and `devices?serial=` returning a component manifest. | The passport-baseline import can pull `exports/devices?serial=` with a read-only key the vendor creates in DeviceSure, before push events exist. |
| Web UI | React 19 + hand-written CSS with shared tokens (teal `#00b3c2`, orange `#f15a22`, ink `#0b2a30`, Plus Jakarta Sans, radius 12–16). No UI library and no dark mode. Logo is PNG only. Routes: `/dashboard`, `/devices`, `/qc`, `/certificates`, `/licenses`, `/organizations`, `/integrations`, `/settings`, … | Device Secure uses the **same palette and font** (`docs/brand/tokens.css`), so the Stage 2 shell looks like one product even though Device Secure stays on Mantine. Stage 2 mounts Device Secure under `/protect/*` in the shared shell. |
| Hosting | One Ubuntu server at `devicesure.in` (Docker + Nginx). No cloud region is documented. CORS allows only localhost and Tauri origins. | Device Secure (F2: Azure Central India) and DeviceSure talk over public HTTPS webhooks. Deep links in the Stage 2 shell will need DeviceSure CORS and cookie changes. |

### 6.2 Open points for M6 (founder or DeviceSure team)
1. **Org id for RentFoxxy.** Is RentFoxxy's production DeviceSure organisation the fixed default org or a separate one? If it is known before M1, tenant #1 is created with that UUID. Otherwise tenant #1 gets a new UUID and `devicesure_org_id` links it later. Both cases are supported.
2. **IdP choice (F11).** Keycloak or Entra External ID. DeviceSure must add OIDC sign-in.
3. **New DeviceSure events.** `qc.completed` (with grade and component snapshot) and the `PROTECT_*` licence flags are DeviceSure changes. M6 writes their specification.

## 7. Refined plan, M1–M7

Each phase is cut into slices that each end green: tests pass and the docs are updated. Durations are the prompt's estimates.

### M1: Multi-tenancy retrofit (about 2 weeks)

1. **Tenancy kernel**
   - Entities: `tenants` (platform), `ITenantOwned`, `TenantContext` from the actor (token claim or device certificate).
   - EF global filter.
   - `SET LOCAL rdc.tenant_id` in a transaction interceptor.
   - The architecture test fails on `IgnoreQueryFilters()` against a tenant entity outside the audited operator path.
2. **Schema migration**
   - `tenant_id uuid not null` on 27 tables.
   - Composite keys `(tenant_id, id)` and composite foreign keys; per-tenant uniques.
   - RLS `ENABLE` + `FORCE` with policy `tenant_id = current_setting('rdc.tenant_id', true)::uuid`. `heartbeats` is handled through its parent table.
   - Operator views: `rdc_operator` role, audited.
3. **RentFoxxy back-fill**
   - `--migrate-tenancy --dry-run` prints row counts per table; the real run asserts counts are equal.
   - Tenant #1's id is chosen to equal RentFoxxy's DeviceSure `Organization.id` if one exists (see §6).
4. **Per-tenant crypto**
   - KMS keys `tenant/{id}/command-signing` and `tenant/{id}/device-ca` (intermediate under the platform root).
   - `tenant/{id}/unlock-root` is created now and used in M3.
   - Agent pinning and envelope `tenant_id`.
   - Test: an agent of tenant A rejects tenant B's key.
5. **Identity**
   - Built-in accounts: Argon2id password hashing, TOTP (RFC 6238) and WebAuthn passkeys.
   - Per-tenant OIDC configuration.
   - 9 tenant roles and 3 platform roles; per-tenant break-glass.
   - Support grants (4 h).
   - Tenant switcher for platform users.
6. **Audit**
   - Hash chain per tenant (the existing chain → tenant #1), plus a platform chain.
   - Digest job per chain.
7. **Messaging and storage:** tenant on outbox rows, RabbitMQ routing keys, storage paths `tenants/{id}/…` and log scopes.
8. **Admin UI:** tenant-aware shell, the Device Secure brand applied, sign-in (built-in and SSO), MFA enrolment, support-grant approval, plus the operator console skeleton (tenants list, suspend).
9. **Verify**
   - Cross-tenant suite: every endpoint × role, as tenant A against tenant B's ids, expects 404 (or 403 for role denials).
   - RLS with no setting returns 0 rows.
   - Key isolation.
   - Back-fill counts.
   - All Phase 0–3 tests green.

### M2: Tamper, lifecycle, updates, hardening (about 2 weeks)
- **Telemetry v2** (ADR, privacy rows): component serials, SMART, battery health and cycles, posture (Defender, firewall, Windows Update age, local admin signed in).
- **Component baselines and change alerts**, with the DeviceSure passport as the baseline source when linked (M6).
- **Alert catalogue v1** (in-app) built on `security_events`: offline N days, service stopped or uninstalled, watchdog reinstall, component change, posture change, Safe Mode boot.
- **Agent resilience:** watchdog scheduled task, SCM recovery actions, Safe Mode service registration, an uninstall event sent before removal.
- **Service-account split:** the service runs as a virtual account, with a narrow privileged helper (closes P1-10).
- **Signed updater:** rings, rollback, pinning and a kill switch.
- **Lifecycle:** return checklist, reimage, re-enroll, and decommission with a verifier who is not the performer; decommissioned certificates are refused.
- **Hardening:** per-tenant rate limits and the backup/restore runbook.

### M3: Vendor Lock and persistence layers (about 3 weeks)
- **`Rdc.Agent.CredentialProvider` (C++):** provider and filter, the branded tile, unlock-code field and Safe Mode support. It ships behind a signed kill switch and fails safe.
- **Restricted-state store:** ACL'd registry key plus a signed state file, TPM-sealed where available.
- **`vendor_lock` and `vendor_unlock`:**
  - Lock request wizard: reason category, reason of at least 20 characters, evidence.
  - Policy checks: plan, ownership proof, clause flag, 72-hour notice period, open dispute.
  - Approval screen with the prompt's warning text.
  - 5-minute warning on the device.
- **Unlock codes:**
  - HKDF device key with offline HMAC verification.
  - Permanent and temporary codes, single use, bound to the lock event; only a hash is stored on the server.
  - Back-off: 5 wrong codes → 15 minutes, doubling up to 24 hours.
  - Delivery by copy or phone; SMS and WhatsApp come in M4.
- **Check-in deadline:**
  - `set_checkin_deadline` and `clear_checkin_deadline`, with warnings at 72 h and 24 h.
  - Monotonic time and stored server time; `clock_tamper` is raised on skew.
- **BIOS supervisor password:** Dell, HP and Lenovo adapters, KMS escrow, viewing with step-up.
- **Security escrow and visibility:** BitLocker recovery key escrow; the protection-layer checklist on the device page.
- **Technician recovery code**, per device.

### M4: Vendor SaaS (about 3 weeks)
- **Onboarding:** sign-up, email verification, KYC upload (object storage, `tenants/{id}/kyc/`), operator review, plans, subscriptions, metering and invoices.
  - Billing runs through a Razorpay adapter behind a `IPaymentProvider` port.
  - Over quota blocks new enrollments only; a vendor that doesn't pay enters 15-day read-only grace, then suspension, then the release flow.
- **Plan feature gating:**
  - Every command, endpoint and UI action is gated by the tenant's plan.
  - A single-user tenant cannot use Protect or Recover.
- **Vendor-facing setup:** branding settings.
- **Customer-facing surfaces:** first sign-in disclosure (acknowledgement recorded) and the tray app.
- **Alerts:** alert rules and channels (email, SMS, WhatsApp, webhooks), digests, quiet hours.
- **Integrations:**
  - CSV import with a validation report before commit, idempotent.
  - Public API with hashed, scoped API keys; outbound webhooks with replay.
  - The connector framework, with the RentFoxxy CRM connector giving the same results as the Phase 3 tests.
- **Operator console:** tenants, KYC queue, suspensions, cross-tenant serial alerts, mass-action alerts.
- **Legal templates (drafts for counsel):** the vendor restriction clause, terms of service and the acceptable use policy.

### M5: Lost mode, location, wipe, disputes (about 3 weeks)
- **Lost mode:** `lost_mode_on` / `lost_mode_off` / `locate_now` with a visible banner.
- **Location:** coarse IP location, 90-day retention, audited views and geofence alerts.
- **Wipe:**
  - Three purposes, each needing two approvers and a legal record.
  - `MDM_RemoteWipe` through the privileged helper, with the Graph alternative ADR.
  - Verification states.
- **Customer side:** disputes, plus the customer portal reached by a short-lived QR token. The portal links to the vendor's payment page only.
- **Evidence pack:** PDF + JSON with hashes.
- **Release and exit:** release and ownership transfer (S19), and the tenant exit flow.
- **Persistence partners:** Autopilot check (Graph) and the OEM persistence interface with its capability matrix.

### M6: DeviceSure Stage 1 (about 2 weeks)
- **Organisation link:** signed handshake from both admins.
- **Shared OIDC:** an ADR, then the RDC side of it.
- **Device passport:** link and baseline import.
- **QC events:** `qc.completed` / `certificate.issued` intake, and return closure gated on QC (or a reasoned override).
- **Licence map and hand-off:** licence feature map and the provisioning hand-off interface.
- **Specs:** Stage 2 portal spec and Stage 3 `docs/devicesure/merge-plan.md`.

### M7: Scale, security, launch (about 3 weeks)
- **Load test** at 20k devices and 50 tenants (the simulator gains tenants), with noisy-neighbour limits.
- **Security:** threat model v2 and support for the pen test.
- **Runbooks:** onboarding, KYC, abuse, per-tenant key compromise, lock incident, wrongful lock, credential provider failure, backup restore.
- **Legal:** DPDP notes for counsel.
- **Pilot:** RentFoxxy 50 devices plus 2 × 10 devices.
- **Go-live checklist.**

## 8. UI/UX plan

The full design rationale is in `docs/brand/README.md`.

### 8.1 Surfaces

| Surface | Users | Phase | Notes |
|---|---|---|---|
| **Vendor console** (`admin-ui`, renamed in the UI only) | Vendor roles | M1 → | Today's screens, rebranded and tenant-scoped |
| **Operator console** (same app, `/platform`, platform roles only) | RentFoxxy/DeviceSure staff | M1 skeleton, M4 full | A visibly different header colour, and always shows "acting as operator" |
| **Sign-up and onboarding wizard** | New vendors | M4 | 5 steps with progress: account → verify email → company and KYC → plan → first device |
| **Device: first sign-in disclosure** | End customer | M4 | Vendor logo and name, "Managed with Device Secure", what is and isn't collected, support |
| **Device: tray app** | End customer | M4 | Managed status, vendor contact, notices, location-sharing indicator |
| **Device: warning toasts and windows** | End customer | M3 (lock 5 min), M3 (deadline 72 h / 24 h) | Session host |
| **Device: restricted-mode sign-in tile** | End customer | M3 | Credential provider. Shows vendor brand, reason category, device reference, support phone and email, how to pay or dispute, the code field, and a QR code to the portal. Never threatening. |
| **Customer portal** (mobile-first web) | End customer | M5 | Reached from the QR code: restriction reason, contact vendor, raise dispute, vendor payment link |

### 8.2 Vendor console information architecture
- **Home:** an attention queue (open alerts, approvals waiting for *me*, devices near their deadline, disputes past SLA).
- **Fleet:** overview, the device list (filters by restriction state, presence, layers, contract), and device detail.
- **Device detail tabs:** overview (status, assignment, **protection layers checklist**), inventory and components, timeline (heartbeats, commands, alerts), location (Recover plan, audited), secrets (step-up), actions.
- **Actions** (by plan): notice, session lock, **Vendor Lock**, unlock code, check-in deadline, Lost mode, wipe, release.
- **Customers and contracts:** includes the restriction-clause and disclosure flags.
- **Recovery:** cases, disputes, evidence packs.
- **Approvals:** what's waiting for me, with my decisions history.
- **Alerts:** inbox and rules.
- **Integrations:** CSV, API keys, webhooks, connectors, sync health.
- **Settings:** company, branding, users and roles, SSO, security (break-glass, support grants), billing and plan, policies, notice templates.
- **Audit**

### 8.3 Interaction principles for dangerous actions
1. **Two-step, two-person.** A requester can never see an Approve button on their own request. The approver sees the full context: device, customer, contract status, last seen, notices sent, open disputes, and the exact customer impact sentence.
2. **Typed confirmation for wipe.** The approver types the asset ID, and the legal record is shown inline.
3. **State honesty.**
   - "Lock requested", "Waiting for approval", "Queued — device offline since …", "Applied (signed by device)".
   - Wipe stays "Sent — not verified" until independent evidence arrives.
   - Success is never shown before a signed acknowledgement.
4. **Plan gating is visible, not hidden.** Actions outside the plan appear disabled with "Available on Protect". A single-user tenant sees "Add a second approver to turn this on".
5. **Protection-layers checklist on every device.** Each layer shows ✓ / ✗ / unknown and the honest limit in one line, such as "OS reinstall removes the agent: no Autopilot or OEM persistence on this device".
6. **Every surface is accessible.** Colour is never the only signal: an icon plus a label goes with every status. Focus is visible, and contrast is at least 4.5:1. The customer surfaces are in English first, with Hindi support planned (the copy keys are ready).

### 8.4 Wireframe order
For each phase, low-fidelity screens come first (in `docs/ux/`) and the build follows. The M1 screens are sign-in and MFA enrolment, the tenant switcher, the operator tenants list, and support-grant approval.

## 9. Test process

### 9.1 Layers

| Layer | Tooling | Runs | Gate |
|---|---|---|---|
| Unit | xUnit v3, `node --test` | Every commit, CI | 100 % green |
| Architecture | Module boundaries, endpoint classification, **tenant filter not bypassed**, no forbidden telemetry fields | CI | 100 % green |
| Integration | Testcontainers PostgreSQL + RabbitMQ; **two tenants seeded in every fixture** | CI | 100 % green; isolation suite is a release blocker |
| Agent core | Validator, journal, unlock-code verifier, deadline clock (fake monotonic clock) | CI | 100 % green |
| Credential provider | C++ unit tests (GoogleTest) for the filter decision and the code parser; never run on the CI host's logon | CI (Windows runner) | green |
| Simulator | Multi-tenant fake fleet; forged envelopes; cross-tenant key swaps | Every phase end; load in M7 | Targets in the prompt |
| UI | Pure-function tests (gating, approval visibility), plus Playwright smoke from M1 | CI | green |
| VM lab | Hyper-V/VirtualBox Windows 10 22H2 and 11 23H2+ images with **snapshots**, revert after every run | M2 → per phase | Manual script with evidence |
| Physical lab | Dell, HP and Lenovo pilot models; one dedicated wipe unit | M3, M5, M7 | Manual script with evidence |

### 9.2 Manual test script format
Each manual run is recorded in `docs/evidence/<phase>/<test-id>.md` with these fields: **tenant, device asset ID, model, OS build, agent version, tester, date and time (IST), steps, expected, actual, result (pass/fail), log reference (correlation ID or agent log path), screenshots of RDC's own UI only.** Nothing from the customer's data is captured.

Safety rules for the lab:
- Credential provider builds go **to a VM snapshot first**, never straight to a physical unit.
- Every physical unit has the technician recovery code and a Windows recovery USB ready before a lock test.
- The kill switch is tested before any physical lock run.

### 9.3 Scenario coverage S1–S22

| # | Automated test | Manual script | Phase |
|---|---|---|---|
| S1 non-payment | Overdue → 0 commands (exists); lock policy needs notice + 72 h; unlock code clears | Lock and unlock on a pilot unit | M3 |
| S2 not returned | Contract end passed → return-reminder eligibility, case | — | M3 / M4 |
| S3 lost / stolen | Lost mode → immediate lock request path; location only with banner | Lost mode on a unit | M5 |
| S4 kept offline | Deadline restricts after N days (fake clock); reconnect clears | VM with the network disabled, clock-advanced | M3 |
| S5 clock rollback | Rollback detected → `clock_tamper`, counted as a miss | VM clock rollback | M3 |
| S6 service stopped / uninstalled | Missed heartbeats → alert; uninstall event | VM: stop service → watchdog restores; uninstall → alert | M2 |
| S7 Safe Mode | Event on next boot; restriction in Safe Mode | VM Safe Mode boot while locked | M2 / M3 |
| S8 OS reset | Device stops → "agent lost" alert; layers show the limit | VM reset; Autopilot doc check | M2 / M5 |
| S9 SSD swap | Disk serial change → alert | VM: swap the virtual disk | M2 |
| S10 RAM / battery swap | Inventory diff vs baseline → alert | VM memory change | M2 |
| S11 BIOS reset / Secure Boot off | Posture change → alert | Physical: toggle Secure Boot (lab unit) | M2 / M3 |
| S12 domains blocked | Absence → offline alert; deadline applies | VM firewall block | M2 / M3 |
| S13 resale | New user / domain / MDM change, location jump → alerts | — | M2 / M5 |
| S14 customer MDM | MDM/domain state in inventory; coexistence doc | — | M2 |
| S15 cloned agent | Wrong cert / key / tenant → refused, `cert_invalid` (partly exists) | — | M1 |
| S16 code brute force | 5 wrong → back-off doubling; alert | VM | M3 |
| S17 wrongful lock / dispute | Dispute blocks lock unless override with reason; SLA escalation | Rehearse the wrongful-lock runbook | M5 / M7 |
| S18 business-critical / emergency | Warning; temporary code expires and restriction returns | VM | M3 |
| S19 sold | Release removes lock, BIOS password, agent; transfer record | Physical release | M5 |
| S20 returned | Return → QC gate → re-enroll / decommission | — | M2 / M6 |
| S21 staff misuse | Mass action (10 locks in 1 h) → critical alert; rate limit | — | M4 |
| S22 malicious tenant | Suspend → commands frozen, devices released | — | M4 / M5 |

### 9.4 How each phase is accepted
1. All suites green locally and in CI; CodeQL green.
2. The phase's isolation and guardrail tests are listed with their names in the Phase Report.
3. Manual scripts for the phase have evidence files (or are marked "pending human" with the reason).
4. Docs are updated in the same commit: ADRs, assumptions, traceability, threat model, privacy, problem codes and OpenAPI.
5. Phase Report, then a stop for founder review.

## 10. Defaults this plan depends on

F1 is answered: **Device Secure**. F2–F13 use the prompt's defaults until the founder decides.
- **F2:** Azure Central India.
- **F3:** two-person custody.
- **F4:** 72 h notice.
- **F5:** one independent approver.
- **F6:** deadline of 7–60 days, off by default.
- **F7:** coarse IP location, precise only in Lost mode.
- **F8:** all three wipe purposes, Recover plan only.
- **F9:** no OEM persistence partner, interface only.
- **F10:** Razorpay.
- **F11:** shared OIDC IdP.
- **F12:** propose the CRM flag only.
- **F13:** flag devices where the user is an admin.

## 11. Risks and questions for the founder
1. **Credential provider is the highest-risk component.** A bug can block sign-in on customer laptops. Mitigations: VM-first rollout, fail-safe fallback, a fleet kill switch, technician codes and a staged ring rollout (M2 updater before M3). It also needs **B2 code signing**.
2. **Windows 11 Home dev host (B3).** It has no Hyper-V and cannot test the credential provider safely. A Pro machine or VirtualBox is needed before M3.
3. **The brand name is very close to DeviceSure**, which is the parent. That helps the planned merge but can confuse support and search. Proposed brand architecture: **"Device Secure — by DeviceSure"** with a shared visual family (`docs/brand/README.md`). Is that right, or should the merged product be called "DeviceSure Protect"?
4. **Scope.** The prompt's estimates sum to about 18 weeks. M1 touches every table, and it lands as several green slices (§7 M1 steps 1–9) to keep risk small.
5. **Legal exposure.** Lock and wipe sold to third parties can be abused. KYC, ownership proof, the notice period, two-person rules, rate limits and the operator kill switch are all designed in, but counsel must approve the clause and the terms of service before any external vendor pilot.
6. **The RentFoxxy CRM still has no overdue record (F12) and the hook is not applied.** Tenant #1's S1 flow relies on manual or CSV overdue flags until that changes.
7. **DeviceSure's fingerprint is not stable across part swaps** (§6.1). Device linking uses BIOS serial + manufacturer, which deviates from the prompt's "serial plus fingerprint".
8. **DeviceSure has no OIDC and no `qc.completed` event.** M6 depends on DeviceSure-side work that is outside this project.

## 12. Next phase plan
On "Start the next phase": **M1, multi-tenancy retrofit**, in the slice order of §7 M1. The first commit is the tenancy kernel together with the architecture test that guards it.
