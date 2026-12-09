import { createHmac, timingSafeEqual } from 'node:crypto';

/** Same scheme as RDC's ErpSignature (backend/src/Rdc.Platform/Security/ErpSignature.cs), both directions. */
export const TIMESTAMP_HEADER = 'RDC-Timestamp';
export const SIGNATURE_HEADER = 'RDC-Signature';
export const TOLERANCE_SECONDS = 300;

export function sign(secret: string, timestamp: number, method: string, pathAndQuery: string, body: Buffer): string {
  const prefix = Buffer.from(`${timestamp}.${method.toUpperCase()} ${pathAndQuery}.`, 'utf8');
  return 'v1=' + createHmac('sha256', secret).update(Buffer.concat([prefix, body])).digest('hex');
}

/** Tries every secret (rotation). Refuses timestamps more than 5 minutes off. */
export function verify(secrets: string[], timestamp: string | undefined, signature: string | undefined, method: string,
  pathAndQuery: string, body: Buffer, nowSeconds = Math.floor(Date.now() / 1000)): boolean {
  if (!signature || !timestamp || !/^\d+$/.test(timestamp)) return false;
  const ts = Number(timestamp);
  if (Math.abs(nowSeconds - ts) > TOLERANCE_SECONDS) return false;
  const given = Buffer.from(signature.trim(), 'ascii');
  let ok = false;
  for (const s of secrets) {
    const expected = Buffer.from(sign(s, ts, method, pathAndQuery, body), 'ascii');
    ok = (given.length === expected.length && timingSafeEqual(given, expected)) || ok;
  }
  return ok;
}
