# RDC CRM module

Drop-in for the RentFoxxy CRM (Express + `pg`). It sends CRM changes to RDC through a transactional outbox, receives RDC device events, and serves a read-only reconciliation endpoint. It **changes no CRM business table or logic**: it adds two tables and one call. Mapping and open questions: `docs/erp/mapping.md`. Wire format: `docs/erp/events.md`.

## Install

1. Run `sql/001_rdc_outbox.sql` on the CRM database. It is additive: it creates `rdc_outbox` and `rdc_inbox`.
2. Add the package to the CRM backend, from this folder or a private registry, and run `npm run build`.
3. Set the environment variables. Secrets come from the secret store, never from the repo.
   - `RDC_BASE_URL`: the RDC admin API.
   - `RDC_INBOUND_SECRET`: what RDC has in `Erp:InboundSecrets`.
   - `RDC_TO_CRM_SECRET`: what RDC has in `Erp:OutboundSecret`.

   Each secret is at least 32 characters.

## Wire it (three edits in the CRM)

```js
// server.js — BEFORE app.use(express.json(...)): the signature covers the raw body.
const rdc = require('@rentfoxxy/rdc-crm-module');
app.use('/api/rdc', rdc.createRdcRouter({ pool, secrets: [process.env.RDC_TO_CRM_SECRET] }));

// where the other background workers start (behind ENABLE_BACKGROUND_WORKERS)
rdc.startWorker({ pool, rdcBaseUrl: process.env.RDC_BASE_URL, secret: process.env.RDC_INBOUND_SECRET, log: console.warn });

// services/inventoryStateMachine.js — in transitionAsset(), just before `return { ok: true, ... }`
await rdc.onAssetTransition(client, { serialId, from, to: toStatus });
```

Then point RDC at it: set `Erp:CrmBaseUrl=https://<crm>/api/rdc`.

## Guarantees

- **Transactional outbox.** An event is written on the caller's `client`, so it commits or rolls back with the status change.
- **Delivery.** Events are sent in order, signed with HMAC-SHA256 and retried with exponential back-off, capped at 1 h. A message is dead-lettered after 10 attempts. A 4xx response other than 408 or 429 dead-letters it at once. RDC deduplicates by `message_id`, so a retry is always safe.
- **Inbound.** Device events from RDC are verified and stored once in `rdc_inbox`. Nothing in the CRM acts on them automatically.
- **Read-only routes.** `GET /api/rdc/reconcile/assets` only reads, and it accepts only RDC's signature, not CRM user JWTs.
- **No punitive automation.** Overdue references, if ever wired (`onOverdueCase`), are information for RDC. RDC never turns them into a command or a notice.

## Backfill

To register assets already in stock, enqueue `asset.registered` for each row of `SERIAL_SQL`. Run it once, in batches, through the same outbox:

```js
const { enqueue } = require('@rentfoxxy/rdc-crm-module');
// for each row r of `${SERIAL_SQL} ORDER BY serial_id`: const d = assetData(r); if (d) await enqueue(client, 'asset.registered', d);
```

Reconciliation then reports anything still missing.

## Test

`npm install && npm test`. It covers the signature vector shared with RDC (`backend/tests/Unit/Phase3Tests.cs`) and the transition-to-event mapping.
