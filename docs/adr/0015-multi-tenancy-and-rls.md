# ADR-0015: Tenant isolation through an EF filter, composite keys and forced row-level security

Status: accepted (Phase M1). Amends ADR-0001 (adds the Tenancy module). Supersedes the single-company data model.

## Context
Device Secure serves many vendors from one database. A bug that lets one vendor read or change another vendor's data is a release blocker, so isolation cannot depend on every query remembering a `WHERE`.

## Decision
- **Tenant id source.**
  - Users: the token. Built-in tokens carry `tid`. Tenant-SSO issuers map to one tenant. The static IdP maps to `Auth:TenantId`.
  - Agents: the device certificate (`O=tenant:{id}`), verified against that tenant's CA intermediate.
  - ERP webhooks: `Erp:TenantId`.
  - Never from the body or URL. A request that names a different `tenant_id` (query, `X-Rdc-Tenant-Id` header or top-level JSON field) is refused with 400 `tenant_mismatch` and audited as `access.tenant_mismatch`.
- **Three layers, each sufficient on its own.**
  1. **EF global filter.** Every entity except `IPlatformEntity` gets a shadow `TenantId` and the filter `TenantId == CurrentTenant`. No tenant means `Guid.Empty`, which matches nothing (fail closed). `SaveChanges` stamps the tenant and throws on a mismatch. The architecture test forbids `IgnoreQueryFilters` anywhere.
  2. **Composite keys.** Every FK between tenant tables is `(tenant_id, x) → (tenant_id, id)`, and every index leads with `tenant_id`. These are generated from the model, so a row cannot point at another tenant's row, and uniques (asset id, serial) are per tenant.
  3. **PostgreSQL RLS.** `ENABLE` + `FORCE` on 30 tables, with policy `tenant_id = NULLIF(current_setting('rdc.tenant_id', true), '')::uuid` on USING and WITH CHECK. `rdc_app` is neither superuser nor BYPASSRLS, and heartbeat partitions are revoked from it.
- **Setting the tenant.** `TenantConnectionInterceptor` runs `set_config('rdc.tenant_id', …, false)` on connection open. It re-applies after a rollback and whenever the backend PID changes. Pooled connections are reset on return.
- **Operator access.** The NOLOGIN BYPASSRLS role `rdc_platform` owns two SECURITY DEFINER functions:
  - `rdc_platform_device_counts()`
  - `rdc_platform_serial_conflicts()`

  They return aggregates only, and every call is audited in the platform tenant. Reading a tenant's rows needs a support grant (ADR-0017).
- **Platform tables.** `tenants`, `identity_providers` and `support_grants` are the reviewed exceptions. An architecture test pins the list.
- **Per tenant everywhere else:**
  - The audit hash chain, with a per-tenant advisory lock.
  - Audit digests under `tenants/{id}/audit/…`.
  - Outbox relay batches.
  - A `tenant_id` header on RabbitMQ messages.
  - Background jobs, which run through `TenantScopes.ForEachTenantAsync`.

## Deviation from the prompt
The prompt says `SET LOCAL` per transaction. Many reads here run outside an explicit transaction, so the value is set at session level and re-checked per command (backend PID tracking). RLS still fails closed: a connection with no setting sees zero rows.

## Consequences
- Raw SQL must use `current_setting('rdc.tenant_id')`; RLS rejects anything else.
- A raw ADO connection bypasses the interceptor, so code must use `db.Database.SqlQuery`.
- Tests:
  - `Rls_returns_zero_rows_without_the_tenant_setting`
  - `Every_endpoint_answers_404_for_another_tenants_ids` (all id routes × all of tenant B's ids, more than 200 probes)
  - `A_supplied_tenant_id_that_differs_is_rejected_and_audited`
  - The architecture tests
