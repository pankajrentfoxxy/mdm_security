# RentFoxxy CRM ↔ RDC entity mapping

Status: **mapped (Phase 3)** from the CRM repository's schema and code. Nothing in the CRM was run or changed, and no data values were read. Paths are relative to the CRM's `backend/`.

The CRM uses PostgreSQL through raw `pg` (`client.query('BEGIN')` transactions); Prisma's `schema.prisma` describes the tables but is barely used at runtime. The CRM has **no** outbox, webhook or event table, and **no** customer disclosure/notice/lock flags.

## Entities

| RDC | CRM source | Mapping | Notes |
|---|---|---|---|
| Device `asset_id` | `vendor_serial_numbers` | `COALESCE(inventory_asset_code, extra->>'ttspl_id')` (format `TTSPL0001`) | Same expression the CRM uses (`services/inventoryStateMachine.js`). Rows with `deleted_at` are ignored. |
| Device `serial_number` | `vendor_serial_numbers.serial_number` | trimmed; RDC normalises upper-case | Must equal the BIOS serial seen at enrollment. |
| Device manufacturer / model | `extra->>'brand'`, `COALESCE(extra->>'model', extra->>'model_name')` | `unknown` if empty | Free text in the CRM. |
| Customer `erp_customer_id`, name | `customers.customer_id`, `COALESCE(company_name, name)` | id sent as a string | **Consent flags are not sent**: the CRM does not hold them. RDC keeps them default-deny and Security Approvers set them (D4). |
| RentalContract `erp_contract_id` | `sales_order_lines.sales_order_number` | The CRM has **no contract table**. The sales order behind the delivery challan is the rental agreement. | Status `active` when sent at delivery. Start/end dates are not sent (rent dates live on transitions, not on the order). |
| Assignment (dispatch) | `vendor_serial_numbers.current_dc_number` → `delivery_challan_lines.dc_number` → `sales_order_number`; `current_customer_id`; `dispatched_at` | | |
| Return | `vendor_serial_numbers.returned_at` | | |
| On rental (reconciliation) | `inventory_status IN ('rented', 'on_demo')` | | `in_transit` is ambiguous (outbound delivery or a repair pickup with the customer keeping the asset), so it is not counted as either. |
| Overdue case | **none** | — | Overdue is computed on the fly from `customer_invoices` (`notifyOverdueInvoices`); nothing writes an overdue case. See open questions. |

## When events are produced

All CRM status changes go through `transitionAsset(db, {...})` in `services/inventoryStateMachine.js`. Its allowed transitions (lines 41–52) give:

| CRM transition | RDC events (same transaction) |
|---|---|
| `in_transit → rented`, `in_transit → on_demo` | `customer.upserted`, `contract.upserted` (active), `asset.registered`, `device.dispatched` |
| `rented → returned`, `on_demo → returned`, `in_transit → returned`, `sold → returned` | `device.returned` |
| `on_demo → rented` | none (still with the same customer; see open questions) |
| `rented → in_transit` (repair pickup, customer kept), `sold`, `in_repair`, `qc_failed`, `scrapped`, `reserved`, `in_stock` | none |

Assets that are never dispatched reach RDC through the backfill (`asset.registered`) or are registered in RDC by IT Support; reconciliation reports any that are missing (`missing_in_rdc`).

## Hook (one line in the CRM, no business logic changed)

In `services/inventoryStateMachine.js`, just before `return { ok: true, from, to: toStatus, ttspl_id: serial.ttspl_id };` (currently line 182), on the same `client` and therefore inside the caller's transaction:

```js
await require('@rentfoxxy/rdc-crm-module').onAssetTransition(client, { serialId, from, to: toStatus });
```

If the business change rolls back, so do the RDC events. See `erp-adapter/crm-module/README.md` for the router and worker wiring.

## Open questions for RentFoxxy

1. **Overdue cases.** The CRM has no overdue-case record, so `contract.overdue_case_*` is never sent. `onOverdueCase()` is provided but unwired. Should one exist, and what is its reference? (RDC stores the reference only and never acts on it.)
2. **Demo → rental.** `on_demo → rented` may move to a different sales order. Should RDC close the demo assignment and open the rental one? Today it keeps the demo contract until reconciliation flags `contract_differs`.
3. **Sold devices.** Should `in_transit → sold` take the device out of RDC management (decommission, Phase 4)?
4. **Contract dates/status.** Should `contract.upserted` carry rent start/end dates, and which CRM event closes a contract?
