# ADR-0006: Command state machine adds REJECTED and CANCELLED

Status: accepted (Phase 0 schema); state machine implemented in Phase 2

## Context
The PRD lifecycle is REQUESTED → POLICY_CHECKED → AWAITING_APPROVAL → APPROVED → QUEUED → DELIVERED → EXECUTED | FAILED, plus EXPIRED. It has no state for a policy/approver refusal or a human withdrawal.

## Decision
- Add **REJECTED** (policy check fails, or an approver rejects) and **CANCELLED** (requester or admin withdraws any non-terminal command, with reason).
- Terminal states: EXECUTED, FAILED, EXPIRED, REJECTED, CANCELLED. Enforced in the DB by trigger `rdc_commands_guard` (a terminal row never changes; commands are never deleted) and tested in `Terminal_commands_never_change_and_commands_are_never_deleted`.
- Standard commands skip AWAITING_APPROVAL (POLICY_CHECKED → APPROVED).
- Every transition writes `command_transitions` (append-only) and an audit event with the correlation ID.
- Success is shown only after the agent's signed result (EXECUTED); DELIVERED is the signed receipt.

## Consequences
- The wipe family (P1) will reuse the same machine with `sensitivity = destructive` and two-approver rules; no wipe type exists in the MVP (architecture test `No_wipe_capability_exists_in_the_mvp`). Superseded by ADR-0026: the wipe types use this machine with two approvers.
