# Phase 3 Report: ERP sync, notices, RBAC approvals, audit explorer (RDC-006, RDC-008, RDC-010)

## Built

**ERP sync (RDC-008, ADR-0013)**
- **Mapping.** The real CRM tables are mapped in `docs/erp/mapping.md`, read from the CRM's schema and code. Nothing in the CRM was run or changed.
  - Assets come from `vendor_serial_numbers`.
  - Contracts are sales orders, because the CRM has no contract table.
  - Dispatch is derived from the delivery challan.
  - The CRM has no overdue-case record.
- **Signed webhooks in both directions.**
  - Signature: HMAC-SHA256 over timestamp, method, path and body. Timestamps are accepted within ±5 minutes, and several secrets can be live at once for rotation.
  - If no secret is configured, the endpoints answer 503 (fail closed).
  - Messages must match the schema exactly; unknown fields are rejected.
- **RDC inbox.**
  - Each `message_id` is applied once; a duplicate gets 200.
  - Each event runs in its own savepoint.
  - Events that arrive out of order retry with back-off.
  - Older events are marked `stale` and change nothing.
  - A message is dead-lettered after 5 attempts, or at once on a permanent error.
- **Inbox handlers.**
  - Asset register and update, with serial-conflict checks.
  - Customer: consent flags are never taken from the CRM and stay default deny.
  - Contract.
  - Dispatch and return, through `IAssetSync`.
  - Overdue: stores the reference, status and time only.
- **RDC outbox.** It sends `device.enrolled`, `device.qc_passed`, `device.presence_changed` (at most one per device per 15 minutes; the latest state wins) and `device.tamper_alert`. Delivery is in order, signed and retried.
- **Reconciliation.** Every 60 minutes, or on demand, RDC pages through the CRM's read-only `/reconcile/assets`. It records four kinds of mismatch: missing in RDC, serial differs, rental state differs, contract differs. It never auto-corrects. A mismatch clears when both sides agree again.
- **Admin endpoints and UI.**
  - **ERP Sync** screen: inbox and outbox counts, lag, and dead letters with replay (reason required, audited).
  - Mismatches with "mark reviewed".
  - **Recovery Cases** (append-only notes, owner, status, disposition). A case never sends anything to a device.
  - The list of overdue references.
- **CRM module, `erp-adapter/crm-module`** (TypeScript, Express, `pg`).
  - Two additive tables: `rdc_outbox` and `rdc_inbox`.
  - `onAssetTransition(client, …)`: a one-line hook in `transitionAsset()` that writes the outbox in the same transaction as the status change.
  - A delivery worker: `FOR UPDATE SKIP LOCKED`, back-off, dead-letter.
  - A router mounted before `express.json()`: inbound RDC events, plus the reconcile endpoint. Both accept only RDC's signature.
  - `onOverdueCase()` is provided but not wired, because the CRM has no overdue concept.

**Notices (RDC-006, ADR-0012)**
- **Templates.**
  - A Security Admin drafts a template. A different Security Approver publishes it, with step-up MFA.
  - A published version never changes; publishing a new version retires the old one.
  - Only 4 placeholders are allowed, and text is limited to 1,000 characters.
- **`show_notice`.**
  - The request takes only `{template_id}`. The server renders the text and records the notice.
  - The signed payload carries the exact text and the support contact.
  - The policy check needs a dispatched device, an active contract and `notices_allowed`. At approval, the template must still be published at the same version.
  - Payment notices need one independent approver.
- **Agent.**
  - The session host shows a RentFoxxy-branded window with the text, the support line and a Close button.
  - The signed result carries `shown_at`, and closing the window sends a signed `notice_dismissed`. Unsent dismissals are retried.
  - The pipe now multiplexes requests by `command_id`.
- **QC test notice.** Fixed RDC text. QC sign-off now needs its signed result, which replaces the Phase 1 placeholder.
- **UI.**
  - Notice templates and customer flags in the Policy Manager.
  - Notice selection in Request command, with a preview of the approved text.
  - The notice panel on the command detail page.
  - QC "Send test notice" and its status.

**RBAC, approvals and audit (RDC-010)**
- **Role matrix.** Every endpoint is classified, and a test enumerates every endpoint against every role: each denied cell returns 403.
- **Independent approval with step-up.** Applies to lock and payment notices, enforced by both the API and the DB. In the UI, the requester never sees Approve (a pure `approvalView` function with its own test).
- **Break-glass (ADR-0014, `docs/runbooks/break-glass.md`).**
  - Sealed accounts, activated by two admins (with a DB check).
  - Access lasts 4 hours and raises a critical security event.
  - Every action is flagged in the audit log.
- **Users and Roles screen.** Grant, revoke, enable and disable users (reason plus step-up), and the break-glass panel.
- **Audit Explorer export.**
  - CSV or JSON, with step-up, a reason and a 50,000-row cap.
  - It writes `audit.exported` (filters, row count, SHA-256, seq range) before returning the file.
  - CSV is guarded against formula injection.
- **Fleet Overview.** A new tile: overdue references from the CRM.

**Docs**
- ADRs 0012–0014.
- `docs/erp/mapping.md` and `events.md`.
- ASSUMPTIONS P3-1 to P3-14.
- Traceability, threat model T27–T32 (T24 closed), the data inventory, problem codes and failure codes.
- The local-dev ERP section and the CRM module README.

## Verified

| Check | Result |
|---|---|
| Build: backend + simulator, agent incl. session host | 0 warnings, 0 errors |
| Unit / Architecture / Integration (Postgres + RabbitMQ) | 47 / 6 / 59, 0 failed |
| Agent core tests | 28, 0 failed |
| CRM module `npm test` | 4 passed: shared signature vector, transition-to-event mapping, router signed vs unsigned (401) |
| Admin UI `npm test`, `npm run build` | 3 passed; build OK |
| **Dispatch and return update assignments in both directions** | `Dispatch_and_return_update_assignments_in_both_directions`. The CRM dispatch creates an assignment, and the return closes it. RDC's `device.enrolled` / `qc_passed` reach the stub CRM signed and verified. |
| **Overdue produces zero commands and zero notices** | `Overdue_event_produces_zero_commands_and_zero_notices`: opened, updated and closed events. Command and notice counts are unchanged, and the reference is stored. |
| **A requester cannot approve their own command** | API: 403 `self_approval` (`Notices_show_only_approved_text_and_payment_notices_need_an_independent_approver`, plus the Phase 2 DB trigger test). UI: `approval.test.ts`. |
| **Every denied role-matrix cell returns 403** | `Every_denied_cell_in_the_role_matrix_returns_403`: every endpoint × every role |
| **Notices show only approved text** | Free text gets 400 `invalid_payload`. The signed payload text equals the rendered published template. A draft or retired template, or one changed before approval, is refused. |
| **Audit export is logged** | `Audit_export_needs_step_up_and_is_itself_audited`: stale MFA gets 401. The `audit.exported` row's SHA-256 matches the downloaded file. |
| Signatures, unknown fields, duplicates, out-of-order, dead letter + replay, reconciliation | `ErpTests` (8) |
| Break-glass, recovery notes | `Break_glass_needs_two_admins_alerts_approvers_and_expires`, `Recovery_cases_are_human_records_with_append_only_notes` |
| Simulator regression (50 devices, 3 min, 100 commands) | 296 heartbeats, 0 errors; 100/100 delivered, receipt p95 0.13 s; all 6 forged envelopes refused |

## Assumptions used
P3-1 to P3-14 in `docs/decisions/ASSUMPTIONS.md`. The most important:
- **P3-1:** the sales order is the contract.
- **P3-2:** "on rental" means `rented` or `on_demo`.
- **P3-3:** no overdue events today.
- **P3-9:** payment notices need one approver; administrative notices need none.
- **P3-12:** break-glass lasts 4 hours.

## Deviations
- **No overdue events.** The CRM has no overdue-case record, so RDC receives no `contract.overdue_case_*` events in practice. The path is built and tested, but the CRM emitter is not wired.
- **CRM hook not applied.** The CRM repository was not modified, as instructed. The hook line, router mount and worker start are documented in `erp-adapter/crm-module/README.md` and `mapping.md` for RentFoxxy to apply.
- **CRM module not installed.** It is not published to a registry; it is installed from the folder.
- **Contract fields.** `contract.upserted` from the CRM carries no start or end dates, because the CRM keeps rent dates on transitions, not on the order.
- **Physical notice not checked.** The notice window has not been checked on a physical laptop yet; it is a human step, like the Phase 2 lock run.

## Risks & open questions
1. **Overdue cases:** should the CRM get an overdue-case record, and what is its reference? (`mapping.md` Q1)
2. **`on_demo → rented`** on a different sales order: close the demo assignment and open a new one? Today reconciliation flags `contract_differs`. (Q2)
3. **Sold devices:** take them out of management in Phase 4? (Q3)
4. **Contract dates and closing:** which CRM event closes a contract? (Q4)
5. **Secrets:** create the HMAC secrets in the secret store, and decide the rotation owner. Without them, ERP endpoints stay 503.
6. **Break-glass accounts:** they must be created in the IdP with MFA and split custody before go-live.
7. **CRM hosting not reviewed:** whether mTLS at a gateway is wanted in addition to HMAC.
8. **Notice wording:** RentFoxxy should review the neutral wording of the first templates (product and legal).
9. **ERP retention:** retention for ERP message payloads is proposed at 1 year (data inventory) and needs legal confirmation.

## Next phase plan (Phase 4: tamper detection, lifecycle, hardening — RDC-009, RDC-011)
- **Tamper detection.** Agent-missing and service-stopped detection; detection of security-posture changes (Defender, BitLocker or Secure Boot turned off), read-only, with no remediation that weakens anything; security-event triage UI.
- **Lifecycle.** Return checklist, reimaging, and decommission with a verifier who is not the performer, plus the `device.decommissioned` event to the CRM.
- **Rollout and service account.** Policy rollout rings; the split service account (P1-10).
- **Hardening.** Load test (10k long-polls), de-duplication of security events, rate limits, and the backup/restore runbook.
