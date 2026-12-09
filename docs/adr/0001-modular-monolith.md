# ADR-0001: Modular monolith for the control backend

Status: accepted (Phase 0)

## Context
RDC must manage 1,000–5,000 laptops with a small team. The PRD names 13 functional areas. Splitting into services now would add network failure modes, distributed transactions and deployment overhead without a scaling need.

## Decision
One ASP.NET Core host (`Rdc.Api`) loads one project per module (`Rdc.Modules.<Name>`). Boundaries are enforced by the compiler and tests, not by convention:

- Modules never reference each other. They share only `Rdc.Platform` (DbContext, audit, KMS, storage, RBAC) and `Rdc.Contracts` (DTOs). Architecture test: `Modules_never_reference_each_other`.
- Entity types are `internal` to their module, so no other module can query its tables. Architecture test: `Module_entities_are_internal_...`.
- One `RdcDbContext` and one migration history; each module contributes `IEntityTypeConfiguration`s for its own tables.
- Cross-module behaviour goes through events (outbox) or interfaces in `Rdc.Platform`.

The PRD's "Admin" module is not a separate project: user and role administration lives in Identity, and system config will live with whichever module owns the setting. Add one if a real admin-only concern appears.

## Alternatives
- Microservices: rejected for MVP (operational cost, no scaling driver at 5k devices).
- One project with folders: rejected; boundaries would erode without compiler enforcement.

## Consequences
- No cross-module foreign keys in EF. Integrity between modules is enforced in services and, where safety-critical (self-approval), by DB triggers.
- A module can be extracted later by giving it its own DbContext and replacing in-process calls with messages.
