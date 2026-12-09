import type { Pool } from 'pg';
import { sign, SIGNATURE_HEADER, TIMESTAMP_HEADER } from './signature';

export interface WorkerOptions {
  pool: Pool;
  /** RDC admin API base, e.g. https://rdc-admin.internal */
  rdcBaseUrl: string;
  /** Shared secret RDC accepts in Erp:InboundSecrets. */
  secret: string;
  maxAttempts?: number;
  intervalMs?: number;
  log?: (msg: string) => void;
}

/**
 * Delivers rdc_outbox rows to RDC in order, signed, with retries (exponential back-off, capped at 1 h) and a
 * dead-letter state after maxAttempts. RDC deduplicates by message_id, so a retry after an unclear failure is safe.
 */
export async function deliverOnce(o: WorkerOptions): Promise<number> {
  const client = await o.pool.connect();
  try {
    await client.query('BEGIN');
    const due = await client.query(
      `SELECT id, message_id, payload::text AS body, attempts FROM rdc_outbox
        WHERE status IN ('pending', 'failed') AND (next_attempt_at IS NULL OR next_attempt_at <= now())
        ORDER BY id LIMIT 50 FOR UPDATE SKIP LOCKED`);
    for (const row of due.rows) {
      const path = '/v1/erp/events';
      const body = Buffer.from(row.body, 'utf8');
      const ts = Math.floor(Date.now() / 1000);
      let status = 0;
      let detail = '';
      try {
        const res = await fetch(o.rdcBaseUrl.replace(/\/$/, '') + path, {
          method: 'POST', body,
          headers: { 'content-type': 'application/json', [TIMESTAMP_HEADER]: String(ts), [SIGNATURE_HEADER]: sign(o.secret, ts, 'POST', path, body) },
          signal: AbortSignal.timeout(15_000),
        });
        status = res.status;
        detail = status >= 300 ? (await res.text()).slice(0, 500) : '';
      } catch (e) {
        detail = e instanceof Error ? e.message : String(e);
      }
      const attempts = row.attempts + 1;
      if (status >= 200 && status < 300) {
        await client.query(`UPDATE rdc_outbox SET status = 'delivered', delivered_at = now(), attempts = $2, last_error = NULL WHERE id = $1`,
          [row.id, attempts]);
      } else {
        // 4xx (except 408/429) will not succeed on retry: dead-letter at once for a human to look at.
        const permanent = status >= 400 && status < 500 && status !== 408 && status !== 429;
        const dead = permanent || attempts >= (o.maxAttempts ?? 10);
        const delaySeconds = Math.min(30 * 2 ** (attempts - 1), 3600);
        await client.query(
          `UPDATE rdc_outbox SET status = $2, attempts = $3, last_error = $4, next_attempt_at = now() + make_interval(secs => $5) WHERE id = $1`,
          [row.id, dead ? 'dead_lettered' : 'failed', attempts, `${status || 'unreachable'} ${detail}`.trim(), delaySeconds]);
        if (!permanent) break; // keep order: later events wait for this one
      }
    }
    await client.query('COMMIT');
    return due.rows.length;
  } catch (e) {
    await client.query('ROLLBACK');
    throw e;
  } finally {
    client.release();
  }
}

/** Starts the loop; returns a stop function. Run it where the CRM runs its other background workers. */
export function startWorker(o: WorkerOptions): () => void {
  let stopped = false;
  const tick = async () => {
    if (stopped) return;
    try { await deliverOnce(o); } catch (e) { o.log?.(`rdc outbox delivery failed: ${e instanceof Error ? e.message : e}`); }
    if (!stopped) setTimeout(tick, o.intervalMs ?? 10_000);
  };
  void tick();
  return () => { stopped = true; };
}
