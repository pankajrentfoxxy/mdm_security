# ADR-0013: CRM sync over signed webhooks with inbox/outbox on both sides

Status: accepted (Phase 3)

## Context
RDC needs CRM dispatch and return data, and the CRM wants device status. Both systems restart, deploy and fail independently. Their messages can arrive twice or out of order. The CRM must not be changed beyond an additive hook (mapping: `docs/erp/mapping.md`).

## Decision
- **Transport.** HTTPS webhooks in both directions. JSON envelope `{message_id, type, occurred_at, source, data}`, schema-validated with additionalProperties false (`shared/erp/erp-event.v1.schema.json`).
- **Authentication.**
  - HMAC-SHA256 over `"{ts}.{METHOD} {path?query}." + body`, sent in `RDC-Timestamp` and `RDC-Signature: v1=…`.
  - Timestamps are accepted ±5 minutes; the signature is compared in constant time.
  - Several secrets are accepted at once, for rotation.
  - Each direction has its own secret (`Erp:InboundSecrets` and `Erp:OutboundSecret`). No secret means 503 (fail closed).
  - Both implementations are tested against one shared vector.
  - mTLS was considered. HMAC was chosen because it needs only the Node and .NET standard libraries and no certificate handling in the CRM. mTLS can still be added at a gateway (open question: the CRM's hosting was not reviewed).
- **CRM side.**
  - `rdc_outbox` is written in the same transaction as `transitionAsset()`.
  - A worker delivers in order with back-off and a dead-letter state.
  - Received RDC events are stored, never acted on.
- **RDC side.**
  - `erp_event_inbox`: one row per `message_id`, so a duplicate returns 200 `duplicate: true`.
  - Each event is processed in its own savepoint.
  - Out-of-order events (contract not yet known) retry with back-off and are dead-lettered after 5 attempts.
  - Older-than-current events are recorded as `stale` and change nothing.
  - `erp_event_outbox` sends device events, rate-limits presence to one per device per 15 minutes, and delivers with back-off.
- **Replay.** An `erp_sync_manage` user replays dead letters with a reason; the replay is audited.
- **Reconciliation.**
  - Every 60 minutes RDC pages through the CRM's read-only `/reconcile/assets` and records mismatches.
  - It never auto-corrects: people fix the source and the mismatch clears.
- **No punitive automation.** `contract.overdue_case_*` updates only a reference, a status and a time. The ERP actor cannot request commands (`automation_not_allowed`), and the inbox handlers have no path to commands or notices. A test proves zero commands and zero notices.
- **Consent.** Flags are never taken from the CRM (it has none). New customers start with every flag denied.

## Consequences
Delivery is at-least-once, and both inboxes deduplicate. A long CRM outage shows up as inbox and outbox lag on the ERP Sync screen, not as data loss. Ordering across devices is not guaranteed; within one device the outbox keeps order.
