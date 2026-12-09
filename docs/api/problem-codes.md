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
| 501 | `not_supported` | Endpoint class not enabled yet (agent/ERP before Phases 1/3; future wipe types) |

Command execution failure codes (`user_not_logged_on`, `session_already_locked`, `notice_ui_unavailable`, `policy_denied_on_device`, `internal_error`) are documented in `failure-codes.md` in Phase 2.
