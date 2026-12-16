# API problem codes

All errors are RFC 9457 Problem Details with a stable `code` and the request's `correlation_id`. Codes never change meaning; new codes may be added.

| HTTP | code | Meaning |
|---|---|---|
| 400 | `idempotency_key_required` | Admin write without an `Idempotency-Key` header |
| 400 | `reason_required` | Reason missing or shorter than 10 characters |
| 400 | `invalid_limit` / `invalid_cursor` / `invalid_expiry` | Bad paging or time input |
| 401 | `unauthenticated` | No or invalid bearer token |
| 401 | `invalid_token` | Token lacks `sub` or `auth_time`/`iat` |
| 401 | `mfa_required` | Token does not prove MFA |
| 401 | `session_expired` | Sign-in older than 8 hours |
| 401 | `step_up_required` | Action needs MFA within the last 5 minutes (`WWW-Authenticate: ... insufficient_user_authentication`) |
| 403 | `no_role` | Authenticated user has no RDC role |
| 403 | `forbidden` | Role does not allow the action (audited as `access.denied`) |
| 403 | `user_disabled` | RDC account disabled |
| 403 | `self_grant` | Role grant to yourself |
| 404 | `user_not_found` / `role_assignment_not_found` | Unknown target |
| 409 | `role_already_granted` / `already_revoked` | State conflict |
| 409 | `idempotency_in_progress` | Same key still being processed |
| 422 | `idempotency_key_reuse` | Same key, different request |
| 500 | `internal_error` | Unexpected error; quote the correlation ID to support |
| 501 | `not_supported` | Endpoint class not enabled yet (agent/ERP before Phases 1/3) |

Command execution failure codes (`user_not_logged_on`, `session_already_locked`, `notice_ui_unavailable`, `policy_denied_on_device`, `internal_error`) are documented in `failure-codes.md` in Phase 2.

## Phase 2 additions
| HTTP | code | Meaning |
|---|---|---|
| 400 | `unknown_command_type` / `invalid_payload` / `invalid_decision` / `invalid_policy` / `invalid_state` | Bad command, approval or policy input |
| 400 | `bad_signature` / `id_mismatch` | Agent message signature or ids do not match the client certificate (raises `signature_mismatch`) |
| 400 | `device_mismatch` | Agent security event for another device |
| 403 | `automation_not_allowed` | Commands are requested by people only; ERP and system actors never can |
| 403 | `self_approval` | The requester of a command cannot approve it |
| 403 | `self_publish` | The author of a policy cannot publish it |
| 404 | `command_not_found` / `policy_not_found` / `customer_not_found` / `contract_not_found` | Unknown target |
| 409 | `not_awaiting_approval` / `duplicate_approval` / `command_expired` | Approval state conflict |
| 409 | `already_delivered` / `not_cancellable` | Cancel after delivery or in a final state |
| 409 | `command_not_deliverable` | Agent receipt for a cancelled or expired command: **do not execute** |
| 409 | `receipt_required` | Agent result before its receipt |
| 409 | `policy_not_draft` / `policy_not_published` | Policy state conflict |
| 409 | `device_not_ready` / `contract_not_active` / `customer_exists` / `contract_exists` / `manual_entry_disabled` | Dispatch and interim CRM entry |
| 422 | `policy_denied` | The command failed the policy check. It is recorded as REJECTED; `detail` names the reason (see failure-codes.md) |
| 400 | `asset_id_mismatch` | Wipe request or approval without the correct typed asset ID (ADR-0026) |
| 400 | `evidence_required` / `invalid_method` | Wipe verification without usable evidence |
| 409 | `wipe_permits_disabled` | This server does not let the console allow a wipe (`Wipe:ConsolePermits`) |
| 409 | `not_verifiable` / `device_still_reporting` | The wipe did not start, or the laptop kept reporting and was not erased |

## Added in Phase 3

| HTTP | code | Meaning |
|---|---|---|
| 400 | `invalid_payload` | `show_notice` payload must be exactly `{template_id}`: text is never accepted from the requester |
| 400 | `invalid_template` | Template name/body invalid, unknown placeholder, or body over 1,000 characters |
| 400 | `invalid_direction` / `invalid_status` / `invalid_format` / `invalid_note` / `invalid_case_ref` | Bad filter or input on ERP Sync, Recovery or Audit export |
| 400 | `disposition_required` | Closing a recovery case needs a disposition |
| 400 | `roles_required` | Break-glass request without roles |
| 401 | `invalid_signature` | ERP call: missing/bad `RDC-Signature`, or `RDC-Timestamp` more than 5 minutes off |
| 403 | `self_publish` | The template author cannot publish their own template |
| 403 | `same_admin` / `self_activation` | Break-glass must be approved by a different admin, and not for oneself |
| 403 | `self_status` | Cannot disable or enable your own account |
| 404 | `template_not_found` / `case_not_found` / `message_not_found` / `mismatch_not_found` / `activation_not_found` | Not found |
| 409 | `template_not_draft` / `template_not_published` | Template state conflict |
| 409 | `case_closed` | Notes and status changes on a closed recovery case |
| 409 | `not_dead_lettered` / `mismatch_not_open` | Replay only dead letters; review only open mismatches |
| 409 | `break_glass_account` / `not_break_glass` / `activation_exists` / `not_pending` | Break-glass state: roles on sealed accounts come only through an approved activation |
| 409 | `qc_test_notice_missing` | QC sign-off before the test notice was shown and acknowledged by the device |
| 413 | `export_too_large` | Audit export over 50,000 rows: narrow the filters |
| 413 | `payload_too_large` | ERP event body over 256 KB |
| 503 | `erp_not_configured` | No `Erp:InboundSecrets` configured: ERP events are refused (fail closed) |

ERP event processing outcomes (`erp_event_inbox.last_error`, shown on the ERP Sync screen): `customer_not_found`, `contract_not_found` (retried: usually arrives out of order), `serial_conflict`, `already_assigned`, `invalid_lifecycle`, `device_not_found` (dead-lettered after the retry limit or at once if permanent).
