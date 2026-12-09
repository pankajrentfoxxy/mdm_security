# RentFoxxy Device Control (RDC)

In-house, Windows-first endpoint management for RentFoxxy's rental laptop fleet: enrollment, heartbeat, inventory, signed commands (session lock, customer notices), tamper alerts and an append-only, hash-chained audit trail.

RDC is an asset-protection and IT-security tool. It is **not** a surveillance tool and **not** a debt-collection tool:
no screenshots, keystrokes, files, browser data or location; no automated lock/notice from ERP events; lock is a normal Windows lock;
offline devices cannot be locked; an OS reinstall or SSD replacement removes the agent. See `docs/privacy/data-inventory.md`.

## Layout

| Path | What |
|---|---|
| `backend/src/Rdc.Api` | ASP.NET Core host: auth pipeline, endpoint classification, migrations (`--migrate`) |
| `backend/src/Rdc.Platform` | Shared kernel: `RdcDbContext`, RBAC matrix, audit/KMS/storage interfaces, JCS, idempotency |
| `backend/src/Rdc.Modules.*` | One project per module; entities are internal to their module |
| `backend/tests/{Unit,Integration,Architecture}` | xUnit v3; integration uses Testcontainers PostgreSQL 16 |
| `agent/` | Windows agent (service, session host, updater, core) — skeleton until Phase 1 |
| `admin-ui/` | React + TypeScript + Vite, Mantine, TanStack Query, OpenAPI-generated client |
| `deploy/compose` | Local dev stack |
| `docs/` | ADRs, assumptions, traceability, threat model, privacy, API spec, runbooks, phase reports |

Not yet created (by phase): `erp-adapter/` (3), `simulator/` (1), `agent/installer/` WiX (1), `deploy/` Bicep/Terraform (5).

## Quick start
See `docs/runbooks/local-dev.md`.

## Status
Phase 0 (Foundations) complete — see `docs/phase-reports/phase-0.md`.
