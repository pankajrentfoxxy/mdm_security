# ADR-0014: Break-glass is a sealed account activated by two admins for 4 hours

Status: accepted (Phase 3). **Amended by ADR-0017 (M1): per-tenant roles and support grants.**

## Context
If the identity provider's admin group or every Security Approver is unavailable during an incident, someone still needs to act. A standing super-user would defeat separation of duties.

## Decision
- **Sealed accounts.**
  - Break-glass accounts are named in `Identity:BreakGlassAccounts` (IdP subjects; no passwords live in RDC).
  - They are seeded **disabled** with `is_break_glass`.
  - Ordinary role grants to them are refused (409 `break_glass_account`).
  - Without a live activation they get no roles.
- **Activation.**
  - Admin A requests an activation (`roles_manage`, step-up, reason).
  - Admin B approves it (`same_admin` 403 for the same admin). A DB check enforces `approved_by <> requested_by`.
  - The roles last **4 hours**, and one open activation is allowed per account.
  - Approval raises a **critical** security event `break_glass_enabled`.
  - Either admin can end it early.
- **Flagging.** Every audit event by the account carries `break_glass = true`, and the Audit Explorer shows a badge.
- **Limits.** Break-glass cannot bypass any other rule. Self-approval of commands and step-up MFA still apply, and the IdP still requires MFA.

## Consequences
A real emergency needs two admins and an IdP that can still sign the account in. The runbook (`docs/runbooks/break-glass.md`) covers the review afterwards.
