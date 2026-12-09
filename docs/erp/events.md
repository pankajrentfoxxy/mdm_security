# ERP events (CRM ↔ RDC)

Schema: `shared/erp/erp-event.v1.schema.json`. Unknown fields and unknown types are rejected (400). Signing: ADR-0013.

## Envelope

```json
{ "message_id": "uuid", "type": "device.dispatched", "occurred_at": "2026-12-09T10:00:00Z", "source": "crm", "data": { } }
```

Headers: `RDC-Timestamp: <unix seconds>` and `RDC-Signature: v1=<hex HMAC-SHA256(secret, "{ts}.{METHOD} {path?query}." + body)>`.

## CRM → RDC: `POST /v1/erp/events`

| type | data |
|---|---|
| `asset.registered` / `asset.updated` | `asset_id`, `serial_number`, `manufacturer`, `model` |
| `customer.upserted` | `erp_customer_id`, `name`, `support_contact?` (no consent flags) |
| `contract.upserted` | `erp_contract_id`, `erp_customer_id`, `status` (pending/active/closed/cancelled), `start_date?`, `end_date?` |
| `device.dispatched` | `asset_id`, `erp_contract_id`, `dispatched_at` |
| `device.returned` | `asset_id`, `returned_at` |
| `contract.overdue_case_opened` / `_updated` / `_closed` | `erp_contract_id`, `case_ref` — **stored as a reference; produces no command and no notice** |

Responses: 202 accepted and processed; 200 `duplicate: true` for a `message_id` already received; 400 schema; 401 signature; 503 not configured. `GET /v1/erp/events/{message_id}` returns its status.

Processing (inbox): exactly once per `message_id`. Out-of-order events (a dispatch before its contract) retry with back-off (30 s × 2ⁿ, cap 1 h); after 5 attempts, or a permanent error, the event is dead-lettered for a human to replay. An event older than the state RDC already has (a dispatch after a later return) is recorded as `stale` and changes nothing.

## RDC → CRM: `POST {Erp:CrmBaseUrl}/events`

| type | data |
|---|---|
| `device.enrolled` | `device_id`, `asset_id`, `enrolled_at`, `key_protection`, `agent_version` |
| `device.qc_passed` | `device_id`, `asset_id`, `qc_passed_at` |
| `device.presence_changed` | `device_id`, `presence` (online/stale/offline), `last_seen_at`. At most one per device per 15 min; an undelivered one is replaced by the newer state |
| `device.tamper_alert` | `device_id`, `alert_type` (agent_missing, service_stopped, signature_mismatch, cert_invalid, wrong_device_rejected, replay_rejected), `severity`, `occurred_at` |
| `device.decommissioned` | reserved for Phase 4 |

Delivery (outbox): in order, signed, retried (cap 1 h, 10 attempts); 4xx other than 408/429 is dead-lettered at once.

## Reconciliation: `GET {Erp:CrmBaseUrl}/reconcile/assets?limit=500&cursor=`

Read-only. `{ items: [{ asset_id, serial_number, on_rental, erp_contract_id, crm_status }], next_cursor }`. RDC runs it every 60 minutes (and on demand) and records `missing_in_rdc`, `serial_differs`, `rental_state_differs`, `contract_differs`. **Nothing is corrected automatically.** A mismatch resolves itself when both sides agree again, or a human marks it reviewed.
