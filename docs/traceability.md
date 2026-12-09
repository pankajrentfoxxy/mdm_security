# Traceability matrix

One row per requirement. Status: ✅ done and tested · 🟡 foundation only · ⬜ not started.

| Req | Title | Status | Code | Tests | Evidence |
|---|---|---|---|---|---|
| RDC-001 | Asset enrollment | 🟡 schema | `Rdc.Modules.Devices`, `Rdc.Modules.Enrollment` (entities, unique serial/asset, one active enrollment per device) | — | Phase 1 |
| RDC-002 | Device identity | 🟡 schema + key ADR | `enrollments` (cert thumbprint unique, key_protection); ADR-0004 | — | Phase 1 |
| RDC-003 | Heartbeat | 🟡 schema | `heartbeats` partitioned monthly (`DbProtections.HeartbeatsTable`) | — | Phase 1 |
| RDC-004 | Inventory | 🟡 schema | `inventory_snapshots` | — | Phase 1 |
| RDC-005 | Remote session lock | ⬜ | — | — | Phase 2 |
| RDC-006 | Customer notices | 🟡 schema | `notice_templates` (approver ≠ author), `notices` | — | Phase 3 |
| RDC-007 | Command pipeline | 🟡 schema + DB guards | `commands`, `command_transitions` (append-only), `rdc_commands_guard`; ADR-0005, ADR-0006; JCS (`Jcs.cs`) | `Terminal_commands_never_change_and_commands_are_never_deleted`, `JcsTests` | Phase 2 |
| RDC-008 | ERP integration | 🟡 schema | `customers`, `rental_contracts`, `erp_event_inbox/outbox` | — | Phase 3 (blocked on CRM repo for mapping) |
| RDC-009 | Tamper detection | 🟡 schema | `security_events` | — | Phase 4 |
| RDC-010 | RBAC and approvals | 🟡 core done | `Rbac.cs`, `AdminAuthorizationMiddleware`, `IdentityModule`, approvals self-approval trigger | `RbacTests`, `A_user_without_a_role_gets_403_on_every_admin_endpoint`, `Every_admin_endpoint_requires_a_token`, `Token_without_mfa_is_rejected`, `Session_older_than_8_hours_is_rejected`, `Role_grant_requires_recent_step_up`, `Admins_cannot_grant_roles_to_themselves`, `Forbidden_action_is_denied_and_audited`, `Self_approval_is_rejected_by_the_database` | CI run |
| RDC-011 | Lifecycle | 🟡 schema | `devices.lifecycle_state`, `assignments`, `decommission_records` (verifier ≠ performer) | — | Phase 4 |
| Audit | Append-only, hash-chained audit | ✅ | `Rdc.Modules.Audit`, `DbProtections.Up`, `RdcDbContext.GuardAppendOnly` | `AuditImmutabilityTests` (grants, trigger, EF guard, tamper detection), `AuditHasherTests`, `AuditDigestTests`, `No_code_updates_or_deletes_audit_tables` | CI run; live smoke (Phase 0 report) |
| Platform | Idempotency, Problem Details, correlation ID, OpenAPI 3.1 | ✅ | `IdempotencyMiddleware`, `Problems`, `CorrelationMiddleware`, `docs/api/openapi.yaml` | `Writes_are_idempotent_per_key`, `Checked_in_spec_matches_code` | CI run |
| Arch | Module boundaries, fail-closed endpoints | ✅ | `RdcHost.AssertEveryEndpointClassified` | `ArchitectureTests` | CI run |
| Wipe | Not in MVP | ✅ (absence) | — | `No_wipe_capability_exists_in_the_mvp` | CI run |
