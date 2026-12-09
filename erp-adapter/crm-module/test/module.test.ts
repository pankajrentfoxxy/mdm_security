import { test } from 'node:test';
import assert from 'node:assert/strict';
import { sign, verify } from '../src/signature';
import { onAssetTransition, type Queryable } from '../src/events';

// Shared vector: backend/tests/Unit/Phase3Tests.cs asserts the same value, so CRM and RDC agree on the scheme.
const EXPECTED = 'v1=25f90ca917cf4253010c0d5f03223bd6564077b4e42448e7e9f4fce520b13404';
const VECTOR = { secret: 'shared-vector-secret-0123456789abcdef', ts: 1765275600, method: 'POST', path: '/v1/erp/events', body: '{"a":1}' };

test('signature matches the RDC test vector and rejects tampering', () => {
  const s = sign(VECTOR.secret, VECTOR.ts, VECTOR.method, VECTOR.path, Buffer.from(VECTOR.body));
  assert.equal(s, EXPECTED);
  assert.ok(verify([VECTOR.secret], String(VECTOR.ts), s, 'POST', VECTOR.path, Buffer.from(VECTOR.body), VECTOR.ts + 10));
  assert.ok(!verify([VECTOR.secret], String(VECTOR.ts), s, 'POST', VECTOR.path, Buffer.from('{"a":2}'), VECTOR.ts));
  assert.ok(!verify([VECTOR.secret], String(VECTOR.ts), s, 'POST', VECTOR.path, Buffer.from(VECTOR.body), VECTOR.ts + 301));
});

function fakeDb(serial: Record<string, unknown>, so: string | null) {
  const inserts: any[] = [];
  const db: Queryable = {
    async query(text: string, params?: unknown[]) {
      if (text.includes('FROM vendor_serial_numbers')) return { rows: [serial] };
      if (text.includes('FROM delivery_challan_lines')) return { rows: so ? [{ sales_order_number: so }] : [] };
      if (text.includes('FROM customers')) return { rows: [{ customer_id: 7, name: 'A', company_name: 'Acme Pvt Ltd' }] };
      if (text.startsWith('INSERT INTO rdc_outbox')) { inserts.push(JSON.parse(String(params![2]))); return { rows: [] }; }
      throw new Error('unexpected query ' + text);
    },
  };
  return { db, inserts };
}

const SERIAL = {
  serial_id: 1, asset_id: 'TTSPL0001', serial_number: '5CD1234XYZ', brand: 'HP', model: 'EliteBook 840 G6', inventory_status: 'rented',
  current_customer_id: 7, current_dc_number: 'DC/26-27/0765', dispatched_at: new Date('2026-12-01T05:00:00Z'), returned_at: null,
};

test('delivery to a customer enqueues customer, contract, asset and dispatch in order', async () => {
  const { db, inserts } = fakeDb(SERIAL, 'SO0913');
  await onAssetTransition(db, { serialId: 1, from: 'in_transit', to: 'rented' });
  assert.deepEqual(inserts.map((m) => m.type), ['customer.upserted', 'contract.upserted', 'asset.registered', 'device.dispatched']);
  assert.deepEqual(inserts[0].data, { erp_customer_id: '7', name: 'Acme Pvt Ltd' }); // no consent flags: the CRM does not hold them
  assert.equal(inserts[3].data.erp_contract_id, 'SO0913');
  assert.equal(inserts[3].data.dispatched_at, '2026-12-01T05:00:00.000Z');
  for (const m of inserts) assert.equal(m.source, 'crm');
});

test('return enqueues device.returned; repair pickups and sales enqueue nothing', async () => {
  const r = fakeDb({ ...SERIAL, inventory_status: 'returned', returned_at: new Date('2026-12-05T00:00:00Z') }, 'SO0913');
  await onAssetTransition(r.db, { serialId: 1, from: 'rented', to: 'returned' });
  assert.deepEqual(r.inserts.map((m) => m.type), ['device.returned']);
  for (const to of ['in_transit', 'sold', 'in_repair']) {
    const n = fakeDb(SERIAL, 'SO0913');
    await onAssetTransition(n.db, { serialId: 1, from: 'rented', to });
    assert.equal(n.inserts.length, 0, to);
  }
  const noSo = fakeDb(SERIAL, null);
  await onAssetTransition(noSo.db, { serialId: 1, from: 'in_transit', to: 'on_demo' });
  assert.equal(noSo.inserts.length, 0); // no sales order behind the DC: reconciliation reports it instead
});

test('router: RDC-signed reconcile works under its mount path; unsigned or JWT-only calls get 401', async () => {
  const express = (await import('express')).default;
  const { createRdcRouter } = await import('../src/router');
  const secret = 'rdc-to-crm-test-secret-0123456789abcdef';
  const pool = { async query(text: string) {
    if (text.includes('FROM vendor_serial_numbers')) return { rows: [SERIAL] };
    if (text.includes('FROM delivery_challan_lines')) return { rows: [{ sales_order_number: 'SO0913' }] };
    return { rows: [] };
  } } as any;
  const app = express();
  app.use('/api/rdc', createRdcRouter({ pool, secrets: [secret] }));
  app.use(express.json());
  const server = app.listen(0);
  try {
    const port = (server.address() as { port: number }).port;
    const path = '/api/rdc/reconcile/assets?limit=500&cursor=';
    const ts = Math.floor(Date.now() / 1000);
    const ok = await fetch(`http://127.0.0.1:${port}${path}`, {
      headers: { 'RDC-Timestamp': String(ts), 'RDC-Signature': sign(secret, ts, 'GET', path, Buffer.alloc(0)) },
    });
    assert.equal(ok.status, 200);
    const body = await ok.json() as any;
    assert.deepEqual(body.items[0], { asset_id: 'TTSPL0001', serial_number: '5CD1234XYZ', on_rental: true, crm_status: 'rented', erp_contract_id: 'SO0913' });
    assert.equal(body.next_cursor, null);
    const bad = await fetch(`http://127.0.0.1:${port}${path}`, { headers: { Authorization: 'Bearer some-crm-user-jwt' } });
    assert.equal(bad.status, 401);
  } finally {
    server.close();
  }
});
