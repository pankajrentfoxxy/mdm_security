# Traceability matrix

One row per requirement. Status: ✅ done and tested · 🟡 foundation only · ⬜ not started.

| Req | Title | Status | Code | Tests | Evidence |
|---|---|---|---|---|---|
| RDC-001 | Asset enrollment | ✅ | `DeviceEndpoints` (register, list, detail, QC), `EnrollmentEndpoints` (tokens, enroll), agent `AgentWorker.TryEnrollAsync`, MSI `agent/installer` | `Full_provisioning_flow_reaches_qc_passed`, `Token_is_single_use_and_older_tokens_are_invalidated`, `Expired_token_is_rejected`, `Serial_and_asset_conflicts_are_rejected` | `docs/evidence/phase-1/hp-victus-16.md`; Dell + Lenovo pending (human) |
| RDC-002 | Device identity | ✅ | `DeviceCa` (KMS-backed CA, CSR issuance), `AgentAuthMiddleware`, `DeviceIdentityService`, agent `DeviceKey` (TPM / software); ADR-0004, ADR-0008 | `Weak_or_malformed_csr_is_rejected`, `Unknown_revoked_or_missing_certificates_get_401_and_a_security_event`, `Certificate_renewal_supersedes_the_old_certificate` | HP run: TPM key, real mTLS |
| RDC-003 | Heartbeat | ✅ | `TelemetryEndpoints` (heartbeat, backlog), `PresenceJob`, `HeartbeatPartitionJob`, agent `Schedule`, `HeartbeatQueue`; `shared/telemetry/heartbeat.v1.schema.json` | `Presence_comes_only_from_missed_heartbeats`, `Queued_heartbeats_fill_the_timeline_but_never_change_presence`, agent `TelemetryTests` | Simulator: 50 devices, 0 errors, p95 46 ms |
| RDC-004 | Inventory | ✅ | `TelemetryEndpoints.PostInventory` (allow-list, change-only snapshots, hardware revisions), agent `Collectors`; ADR-0009 | `Unknown_telemetry_fields_are_rejected_and_not_stored`, `Inventory_is_stored_only_when_changed_and_serial_mismatch_raises_an_alert`, agent schema tests | HP run inventory |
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
