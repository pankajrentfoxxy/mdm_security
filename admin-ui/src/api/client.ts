import createClient, { type Middleware } from 'openapi-fetch';
import type { paths, components } from './schema';
import { accessToken, activeGrant } from '../auth';

export type Schemas = components['schemas'];

/** RFC 9457 problem with RDC's stable `code` and the correlation ID support needs. */
export class ApiError extends Error {
  constructor(
    public status: number,
    public code: string,
    public correlationId: string | null,
    detail?: string,
  ) {
    super(detail ?? code);
  }
}

const auth: Middleware = {
  async onRequest({ request }) {
    const token = await accessToken();
    if (token) request.headers.set('Authorization', `Bearer ${token}`);
    const grant = activeGrant();
    // Platform calls always run in the platform tenant; everything else acts inside the granted tenant.
    if (grant && !new URL(request.url).pathname.startsWith('/v1/platform')) request.headers.set('X-Rdc-Support-Grant', grant);
    // Every write carries a fresh Idempotency-Key; retries of the same call reuse the same Request object.
    if (request.method !== 'GET' && !request.headers.has('Idempotency-Key'))
      request.headers.set('Idempotency-Key', crypto.randomUUID());
    return request;
  },
  async onResponse({ response }) {
    if (response.ok) return response;
    const body = await response.clone().json().catch(() => ({}) as Record<string, unknown>);
    throw new ApiError(
      response.status,
      String(body.code ?? 'error'),
      (body.correlation_id as string | undefined) ?? response.headers.get('X-Correlation-Id'),
      body.detail as string | undefined,
    );
  },
};

/** A file download: plain fetch with the same token and support grant as the typed client. */
export async function download(path: string, fileName: string) {
  const token = await accessToken();
  const grant = activeGrant();
  const res = await fetch(path, { headers: { ...(token && { Authorization: `Bearer ${token}` }), ...(grant && { 'X-Rdc-Support-Grant': grant }) } });
  if (!res.ok) {
    const b = await res.json().catch(() => ({}) as Record<string, unknown>);
    throw new ApiError(res.status, String(b.code ?? 'error'), (b.correlation_id as string) ?? null, b.detail as string | undefined);
  }
  const url = URL.createObjectURL(await res.blob());
  const a = document.createElement('a');
  a.href = url;
  a.download = fileName;
  a.click();
  URL.revokeObjectURL(url);
}

export const api = createClient<paths>({ baseUrl: '' });
api.use(auth);
