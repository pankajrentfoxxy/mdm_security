import express, { type NextFunction, type Request, type Response, type Router } from 'express';
import type { Pool } from 'pg';
import { verify, SIGNATURE_HEADER, TIMESTAMP_HEADER } from './signature';
import { assetData, ON_RENTAL, salesOrderForDc, SERIAL_SQL, type SerialRow } from './events';

export interface RouterOptions {
  pool: Pool;
  /** Secrets RDC signs its calls with (RDC Erp:OutboundSecret). Several = rotation. */
  secrets: string[];
}

const RDC_TYPES = new Set(['device.enrolled', 'device.qc_passed', 'device.presence_changed', 'device.tamper_alert', 'device.decommissioned']);

/**
 * Mount at /api/rdc BEFORE the CRM's global express.json() (server.js), because the signature covers the raw bytes:
 *   app.use('/api/rdc', createRdcRouter({ pool, secrets: [process.env.RDC_TO_CRM_SECRET] }));
 * RDC's credentials reach only these routes; CRM users' JWTs are not accepted here, and nothing here writes CRM business tables.
 */
export function createRdcRouter(o: RouterOptions): Router {
  const secrets = o.secrets.filter((s) => s && s.length >= 32);
  const r = express.Router();
  r.use(express.raw({ type: '*/*', limit: '256kb' }));
  r.use((req: Request, res: Response, next: NextFunction) => {
    if (secrets.length === 0) return res.status(503).json({ code: 'rdc_not_configured' });
    const body: Buffer = Buffer.isBuffer(req.body) ? req.body : Buffer.alloc(0);
    if (req.body && !Buffer.isBuffer(req.body) && Object.keys(req.body).length > 0)
      return res.status(500).json({ code: 'mount_order', detail: 'Mount the RDC router before express.json(): the raw body is needed.' });
    const ok = verify(secrets, req.header(TIMESTAMP_HEADER), req.header(SIGNATURE_HEADER), req.method, req.originalUrl, body);
    if (!ok) return res.status(401).json({ code: 'invalid_signature' });
    (req as Request & { rawBody: Buffer }).rawBody = body;
    next();
  });

  /** RDC -> CRM events: stored once per message_id for display. No CRM automation acts on them. */
  r.post('/events', async (req: Request, res: Response) => {
    let msg: any;
    try { msg = JSON.parse((req as Request & { rawBody: Buffer }).rawBody.toString('utf8')); } catch { return res.status(400).json({ code: 'invalid_json' }); }
    if (typeof msg?.message_id !== 'string' || !RDC_TYPES.has(msg?.type) || msg?.source !== 'rdc')
      return res.status(400).json({ code: 'invalid_event' });
    const deviceId = typeof msg.data?.device_id === 'string' ? msg.data.device_id : null;
    await o.pool.query(
      'INSERT INTO rdc_inbox (message_id, type, device_id, payload) VALUES ($1, $2, $3, $4::jsonb) ON CONFLICT (message_id) DO NOTHING',
      [msg.message_id, msg.type, deviceId, JSON.stringify(msg)]);
    res.status(200).json({ received: true });
  });

  /** Read-only reconciliation: the CRM's view of each laptop, paged by serial_id. */
  r.get('/reconcile/assets', async (req: Request, res: Response) => {
    const limit = Math.min(Math.max(Number(req.query.limit) || 500, 1), 1000);
    const cursor = Number(req.query.cursor) || 0;
    const rows = (await o.pool.query(`${SERIAL_SQL} AND v.serial_id > $1 ORDER BY v.serial_id LIMIT $2`, [cursor, limit + 1])).rows as SerialRow[];
    const page = rows.slice(0, limit);
    const items = [];
    for (const s of page) {
      const a = assetData(s);
      if (!a) continue;
      const onRental = ON_RENTAL.has(s.inventory_status ?? '');
      items.push({
        asset_id: a.asset_id, serial_number: a.serial_number, on_rental: onRental, crm_status: s.inventory_status,
        erp_contract_id: onRental ? await salesOrderForDc(o.pool, s.current_dc_number) : null,
      });
    }
    res.json({ items, next_cursor: rows.length > limit ? String(page[page.length - 1]!.serial_id) : null });
  });

  return r;
}
