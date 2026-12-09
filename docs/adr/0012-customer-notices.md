# ADR-0012: Customer notices are approved templates rendered by the server

Status: accepted (Phase 3)

## Context
RDC-006 asks for notices on the laptop with **only approved text**, neutral language and no punitive automation. If a requester could send free text, approval would mean nothing, and a single person could put anything on a customer's screen.

## Decision
- **Templates.**
  - A Security Admin drafts a template (`template_draft`). A Security Approver who is not the author publishes it (`template_publish`, step-up, 403 `self_publish`).
  - A published version never changes. Publishing a new version of the same name retires the old one. Drafts have version 0.
- **Placeholders.**
  - Only `{asset_id}`, `{customer_name}`, `{contract_id}` and `{support_contact}` are allowed. Any other `{x}` is refused at draft time.
  - Text is limited to 1,000 characters.
- **Request.**
  - `show_notice` takes only `{template_id}`; anything else gets 400 `invalid_payload`.
  - The server renders the text from the device's current assignment and records a `notices` row in the same transaction as the command.
  - The signed command payload is `{template_id, template_version, category, text, support_contact}`, so the agent shows exactly what was approved, and the signature (ADR-0010) covers it.
- **Policy.**
  - The device is dispatched on an active contract, and the customer or contract has `notices_allowed` (default deny, D4).
  - The template must still be published at the same version when the command is approved. If not, the command is rejected with `template_changed`.
- **Sensitivity.**
  - Administrative notices are standard.
  - **Payment** notices are sensitive and need one independent Security Approver, the same rule as lock.
  - Overdue references from the CRM never create a notice.
- **QC test notice.**
  - A fixed RDC text in category `qc_test`, sent by QC to a device in the warehouse (`not_in_warehouse` otherwise).
  - QC sign-off requires its signed result.
- **Agent.**
  - The session host shows a RentFoxxy-branded window with the text, the support line and a Close button.
  - The signed result carries `shown_at`. Closing the window sends a signed `notice_dismissed`.
  - Nothing is collected from the user.

## Consequences
Changing wording needs a draft and a second person. A typo in a published template means publishing a new version. Requests for the old version fail at approval and are not silently re-rendered.
