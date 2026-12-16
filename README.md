# Devisafe Everywhere (code name RDC)

Multi-tenant, Windows-first protection for **vendor-owned** laptops (rental and instalment fleets). It covers enrollment, heartbeat, inventory, signed commands (session lock, customer notices), tamper alerts and an append-only, hash-chained audit trail per vendor. RentFoxxy is tenant #1. Each vendor's data, signing keys and device certificate authority are isolated (ADR-0015, ADR-0016).

Devisafe Everywhere is an asset-protection and IT-security tool. It is **not** a surveillance tool and **not** a debt-collection tool:
- It collects no screenshots, keystrokes, files or browser data. Location is read only in Lost mode (laptop reported lost or stolen, two people, banner on the screen). The installed-software list is off unless the organisation switches it on (ADR-0025).
- No lock or notice is ever triggered automatically by a payment or ERP event.
- The agent is disclosed and runs only on devices the vendor owns.

See `docs/privacy/data-inventory.md`.

## Honest limits

| What | Today |
|---|---|
| Lock | A normal Windows session lock. Anyone with the password can sign back in. A stronger vendor lock is planned for M3. |
| Offline devices | They cannot be reached. Commands wait until the device connects, then expire. |
| Remote wipe | Built, needs two approvers, and limited to the serial numbers listed on the server. Not yet proven on a real laptop (ADR-0026). "Started" is never shown as "erased". |
| OS reinstall or disk swap | Removes the agent. Firmware-level persistence is not used. |
| Defender, BitLocker, Secure Boot | Never weakened or turned off by the agent. |

We never describe a device as "cannot be bypassed".

## Layout

| Path | What |
|---|---|
| `backend/src/Rdc.Api` | ASP.NET Core host: auth pipeline, endpoint classification, migrations (`--migrate`) |
| `backend/src/Rdc.Platform` | Shared kernel: `RdcDbContext`, RBAC matrix, audit/KMS/storage interfaces, JCS, idempotency |
| `backend/src/Rdc.Modules.*` | One project per module; entities are internal to their module |
| `backend/tests/{Unit,Integration,Architecture}` | xUnit v3; integration uses Testcontainers PostgreSQL 16 |
| `agent/` | Windows agent: service (enrollment, heartbeat, inventory), core protocol, WiX 5 MSI (`agent/installer`); session host and updater are Phase 2/4 |
| `simulator/` | `rdc-sim`: headless fake-agent fleet over real mTLS |
| `shared/telemetry/` | Telemetry allow-list JSON Schemas shared by agent and backend (ADR-0009) |
| `admin-ui/` | React + TypeScript + Vite, Mantine, TanStack Query, OpenAPI-generated client |
| `deploy/compose` | Local dev stack |
| `docs/` | ADRs, assumptions, traceability, threat model, privacy, API spec, runbooks, phase reports |

Not yet created (by phase): `erp-adapter/` (3), `deploy/` Bicep/Terraform (5).

## Quick start
See `docs/runbooks/local-dev.md`.

## Status
Phase 0 (Foundations) complete — see `docs/phase-reports/phase-0.md`.
