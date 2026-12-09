# Phase 0 Report — Foundations

Date: 2026-12-09

## Guardrails acknowledgement
Guardrails override every other instruction. RDC collects only allow-listed telemetry; is fully disclosed; never locks, notices or wipes automatically from ERP events; uses a normal Windows lock; never weakens customer security controls; has no wipe in the MVP; shows success only after a signed result; uses neutral "missed heartbeats" language; accepts commands only from the backend over the authenticated channel; and keeps audit append-only. Nothing built in Phase 0 conflicts with these. Phase 0 makes three of them structural: append-only audit (DB grants + trigger + EF guard + arch test), fail-closed authorisation, and a test that no wipe route exists.

## Built
- Monorepo skeleton, `Rdc.slnx` (backend) + `agent/Rdc.Agent.slnx` — all — `README.md`
- Modular monolith: 12 module projects, internal entities, shared `Rdc.Platform` — ADR-0001 — `backend/src/*`
- Full schema for all 14 PRD entities + supporting tables (31 tables), snake_case enums, partial unique indexes (one active enrollment / assignment per device), serial normalisation check, monthly heartbeat partitions — RDC-001…011 (schema) — `backend/src/Rdc.Api/Migrations/`
- DB-level protection: app/owner role split, INSERT/SELECT-only grants on append-only tables, triggers blocking UPDATE/DELETE/TRUNCATE for every role, self-approval trigger, terminal-command guard, no-self-grant and approver≠author checks — RDC-007, RDC-010 — `Migrations/DbProtections.cs`
- Hash-chained audit: SHA-256(prev_hash ‖ JCS(event)), advisory-locked appends inside the business transaction, chain verifier + API, nightly job mirroring NDJSON + KMS-signed digest to WORM storage — Audit — `Rdc.Modules.Audit`
- RFC 8785 canonical JSON — ADR-0003 — `Rdc.Platform/Crypto/Jcs.cs`
- OIDC bearer auth, MFA claim check, 8 h session limit, RDC-held roles, permission matrix, step-up (5 min) with RFC 9470-style challenge, login/step-up/denied-access auditing, bootstrap Platform Admin — RDC-010 — `Rdc.Api/Auth`, `Rdc.Platform/Security/Rbac.cs`, `Rdc.Modules.Identity`
- Fail-closed endpoint classification (startup refuses any endpoint without an access class) — `RdcHost.AssertEveryEndpointClassified`
- Idempotency-Key middleware, RFC 9457 problems with stable codes + correlation ID, correlation middleware, OpenTelemetry — `Rdc.Platform/Http`, `docs/api/problem-codes.md`
- OpenAPI 3.1 generated from code, checked in, drift test; oasdiff breaking-change gate in CI — `docs/api/openapi.yaml`
- KMS interface + dev stub (refuses Production); object-store interface + S3/MinIO object-lock implementation — D5
- Admin UI skeleton: OIDC PKCE login, 30 min idle sign-out, step-up helper, typed client, role-aware nav, Audit Explorer (chain status, filters, IST), Users and Roles list — `admin-ui/`
- Agent skeleton: disclosed Windows Service host, session host, updater placeholders, HTTPS-only endpoint config — `agent/`
- Docker Compose dev stack: PostgreSQL 16, RabbitMQ, MinIO (object lock), dev OIDC, OTel dashboard — `deploy/compose`
- CI: build, unit/arch/integration tests, CodeQL SAST, dependency scans (NuGet + npm), CycloneDX SBOM, OpenAPI breaking check, generated-client drift — `.github/workflows/`
- Docs: 6 ADRs, ASSUMPTIONS, traceability, STRIDE threat model v1, DPDP data inventory draft, ERP mapping (blocked), local-dev runbook

## Verified

| Check | Result | Evidence |
|---|---|---|
| Build, warnings as errors (backend Release) | Pass, 0 warnings | `dotnet build Rdc.slnx -c Release` |
| Unit tests | 44/44 | `JcsTests` (RFC 8785 vectors), `RbacTests` (denied cells), `AuditHasherTests` |
| Architecture tests | 6/6 | `Modules_never_reference_each_other`, `Module_entities_are_internal…`, `Every_append_only_entity_is_protected…`, `No_code_updates_or_deletes_audit_tables` (+ self-test), `No_wipe_capability_exists_in_the_mvp` |
| Integration tests (real PostgreSQL 16) | 24/24 | see below |
| Audit rows cannot be updated or deleted | Pass | `App_role_has_no_update_delete_or_truncate_rights` (×3 ops × 4 tables), `Even_the_schema_owner_is_stopped_by_the_trigger` (×3), `Ef_refuses_to_modify_append_only_entities` |
| Tampered audit row detected | Pass | `Chain_verification_detects_a_tampered_row` (reports exact seq, `hash_mismatch`) |
| Signed digest verifiable offline; WORM overwrite refused | Pass | `Nightly_job_mirrors_the_day_and_writes_a_kms_signed_digest` |
| User without a role → 403 on every admin endpoint | Pass | `A_user_without_a_role_gets_403_on_every_admin_endpoint` (endpoints discovered at runtime) |
| No token → 401 on every admin endpoint | Pass | `Every_admin_endpoint_requires_a_token` |
| MFA / session age / step-up / self-grant / denied-access audit / idempotency | Pass | `Token_without_mfa_is_rejected`, `Session_older_than_8_hours_is_rejected`, `Role_grant_requires_recent_step_up`, `Admins_cannot_grant_roles_to_themselves`, `Forbidden_action_is_denied_and_audited`, `Writes_are_idempotent_per_key` |
| Self-approval rejected at DB level | Pass | `Self_approval_is_rejected_by_the_database` |
| Agent core tests | 5/5 | `AgentConfigTests` |
| Admin UI typecheck + build | Pass | `npm run build` |
| Dependency vulnerabilities | None (NuGet, npm prod) | `dotnet list package --vulnerable`, `npm audit` |
| Live smoke on compose stack | Pass | Migrations as `rdc_owner` (31 tables, partitions 2026-12…2027-02); bootstrap admin; `/v1/me`; role grant via API; 8-event chain verified; `rdc_app` `DELETE FROM audit_events` → permission denied; PKCE auth-code login via dev IdP → `403 no_role` for new user |
| **CI green on GitHub** | **Not run** | No remote repository exists yet; workflows are written but have never executed. |

## Assumptions used
- D2, D3, D4, D5, D6 — schema/config only; reversing any changes columns or config, not architecture.
- A1 — generic JWT bearer; reversing IdP is config. **P0-1 (Entra token claims for MFA/step-up) must be validated against the real tenant.**
- A5 — IST display in UI; UTC storage.
- P0-1 … P0-11 in `docs/decisions/ASSUMPTIONS.md`.

## Deviations from the prompt
- **ERP mapping not written** — CRM repository not provided. `docs/erp/mapping.md` lists what is needed. Blocks Phase 3, not Phases 1–2.
- **No `Rdc.Modules.Admin` project** — user/role admin lives in Identity; no admin-only concern exists yet (ADR-0001).
- **"CI green" not demonstrated** — there is no GitHub remote. All jobs' commands were run locally and pass, except CodeQL, SBOM and oasdiff, which only run in Actions.
- **Coverage gates (90% / 75%) not yet enforced in CI** — add with the Commands/Approvals code in Phase 2, where the 90% target applies.
- **Two-Platform-Admin rule for elevated grants and break-glass** deferred to Phase 3, where the prompt schedules them. Self-grant is already refused.
- Dev host ports moved off defaults (5432/9000 were taken on this machine by other software).

## Risks and open questions for humans
1. **CRM repository** (or schema dump) is needed for ERP mapping before Phase 3.
2. **Entra ID app registration details**: does the access token carry `amr`/`acrs` and `auth_time`? Decide the MFA claim and step-up method (P0-1).
3. **GitHub repository** to push to, so CI can run, plus branch protection.
4. Accept residual risk for no-TPM devices (threat T5)?
5. Retention periods and disclosure text need legal review (data inventory).
6. Production KMS/HSM choice and who holds the code-signing certificate (human-owned).

## Next phase plan (Phase 1: RDC-001…004)
Device registry endpoints + ERP-less registration; enrollment tokens (single use, 24 h, hashed); private CA (KMS-backed) and CSR issuance; agent hostname with mTLS and gateway config; agent enrollment (WMI serial, TPM/DPAPI keys, CSR), heartbeat with jitter/back-off/local queue, allow-list inventory (versioned JSON Schema, unknown fields → 400); presence job (stale/offline) and partition job; WiX MSI (unsigned in dev, signing hook in CI); QC screen, device list and Device Detail v1; simulator v1; manual physical-device scripts for Dell/HP/Lenovo.
