import { randomUUID } from 'node:crypto';

/**
 * CRM -> RDC events, built from the CRM's real tables (docs/erp/mapping.md). Every query here is read-only; the only
 * write is the INSERT into rdc_outbox, on the caller's client so it commits or rolls back with the business change.
 */
export interface Queryable {
  query(text: string, params?: unknown[]): Promise<{ rows: any[] }>;
}

export type RdcEventType =
  | 'asset.registered' | 'asset.updated' | 'customer.upserted' | 'contract.upserted'
  | 'device.dispatched' | 'device.returned'
  | 'contract.overdue_case_opened' | 'contract.overdue_case_updated' | 'contract.overdue_case_closed';

export function envelope(type: RdcEventType, data: Record<string, unknown>, occurredAt = new Date()) {
  return { message_id: randomUUID(), type, occurred_at: occurredAt.toISOString(), source: 'crm', data };
}

export async function enqueue(db: Queryable, type: RdcEventType, data: Record<string, unknown>, occurredAt = new Date()): Promise<string> {
  const msg = envelope(type, data, occurredAt);
  await db.query(
    'INSERT INTO rdc_outbox (message_id, type, payload, occurred_at) VALUES ($1, $2, $3::jsonb, $4)',
    [msg.message_id, type, JSON.stringify(msg), occurredAt],
  );
  return msg.message_id;
}

/** vendor_serial_numbers is the CRM's single authority for a laptop (services/inventoryStateMachine.js). */
export interface SerialRow {
  serial_id: number;
  asset_id: string | null;
  serial_number: string | null;
  brand: string | null;
  model: string | null;
  inventory_status: string | null;
  current_customer_id: number | null;
  current_dc_number: string | null;
  dispatched_at: Date | null;
  returned_at: Date | null;
}

export const SERIAL_SQL = `
  SELECT v.serial_id,
         COALESCE(v.inventory_asset_code, v.extra->>'ttspl_id') AS asset_id,
         v.serial_number,
         v.extra->>'brand' AS brand,
         COALESCE(v.extra->>'model', v.extra->>'model_name') AS model,
         v.inventory_status, v.current_customer_id, v.current_dc_number, v.dispatched_at, v.returned_at
    FROM vendor_serial_numbers v
   WHERE v.deleted_at IS NULL`;

export function assetData(s: SerialRow): Record<string, unknown> | null {
  // RDC needs all four; a serial without an asset code or serial is not sent (reconciliation will not see it either).
  if (!s.asset_id || !s.serial_number) return null;
  return {
    asset_id: s.asset_id.trim(),
    serial_number: s.serial_number.trim(),
    manufacturer: (s.brand ?? '').trim() || 'unknown',
    model: (s.model ?? '').trim() || 'unknown',
  };
}

/** CRM statuses that mean "with a customer on rental" (A: docs/erp/mapping.md). */
export const ON_RENTAL = new Set(['rented', 'on_demo']);

/** The sales order behind a delivery challan: the CRM has no contract table; the sales order is the rental agreement. */
export async function salesOrderForDc(db: Queryable, dcNumber: string | null): Promise<string | null> {
  if (!dcNumber) return null;
  const r = await db.query(
    `SELECT sales_order_number FROM delivery_challan_lines
      WHERE dc_number = $1 AND sales_order_number IS NOT NULL LIMIT 1`, [dcNumber]);
  return r.rows[0]?.sales_order_number ?? null;
}

async function customerData(db: Queryable, customerId: number) {
  const r = await db.query('SELECT customer_id, name, company_name FROM customers WHERE customer_id = $1', [customerId]);
  const c = r.rows[0];
  if (!c) return null;
  // Consent flags (notices/lock/management disclosed) are NOT sent: the CRM does not hold them. RDC sets them.
  return { erp_customer_id: String(c.customer_id), name: String(c.company_name || c.name || `Customer ${c.customer_id}`).slice(0, 200) };
}

/**
 * Hook for transitionAsset() (services/inventoryStateMachine.js), called with the same pg client after the status
 * UPDATE, inside the caller's transaction. It only enqueues; it never throws for "nothing to send".
 *
 *  - to 'rented' / 'on_demo' (delivered to the customer): customer.upserted, contract.upserted (the sales order),
 *    asset.registered, device.dispatched.
 *  - to 'returned': device.returned.
 *  - anything else (in_transit for a repair pickup, sold, in_repair, ...): nothing. See mapping.md open questions.
 */
export async function onAssetTransition(db: Queryable, t: { serialId: number; from: string | null; to: string }): Promise<string[]> {
  if (t.from === t.to) return [];
  const s = (await db.query(`${SERIAL_SQL} AND v.serial_id = $1`, [t.serialId])).rows[0] as SerialRow | undefined;
  if (!s) return [];
  const asset = assetData(s);
  if (!asset) return [];
  const now = new Date();
  const ids: string[] = [];

  if (ON_RENTAL.has(t.to) && !ON_RENTAL.has(t.from ?? '')) {
    const so = await salesOrderForDc(db, s.current_dc_number);
    if (!so || s.current_customer_id == null) return []; // no agreement to point at: reconciliation reports the gap
    const customer = await customerData(db, s.current_customer_id);
    if (!customer) return [];
    ids.push(await enqueue(db, 'customer.upserted', customer, now));
    ids.push(await enqueue(db, 'contract.upserted', { erp_contract_id: so, erp_customer_id: customer.erp_customer_id, status: 'active' }, now));
    ids.push(await enqueue(db, 'asset.registered', asset, now));
    ids.push(await enqueue(db, 'device.dispatched', {
      asset_id: asset.asset_id, erp_contract_id: so, dispatched_at: (s.dispatched_at ?? now).toISOString(),
    }, now));
  } else if (t.to === 'returned') {
    ids.push(await enqueue(db, 'device.returned', { asset_id: asset.asset_id, returned_at: (s.returned_at ?? now).toISOString() }, now));
  }
  return ids;
}

/**
 * Overdue cases. The CRM has no overdue-case record today (mapping.md: overdue is computed on the fly from
 * customer_invoices). This is the call to make when one exists. RDC stores the reference only: it never turns it
 * into a command, a notice or a lock.
 */
export function onOverdueCase(db: Queryable, salesOrderNumber: string, caseRef: string, state: 'opened' | 'updated' | 'closed') {
  return enqueue(db, `contract.overdue_case_${state}`, { erp_contract_id: salesOrderNumber, case_ref: caseRef });
}
