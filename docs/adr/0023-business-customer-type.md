# ADR-0023: Business customer type and per-tenant branding on the device

Status: accepted (Phase U). Extends ADR-0015 (multi-tenancy). Amends RDC-006 (notice window branding).

## Context
Devisafe Everywhere started as a vendor product: a company that rents or leases laptops to its customers. The roadmap adds a second kind of
buyer: a company protecting its **own** staff laptops. Both need the same controls (inventory, alerts, key escrow, Vendor Lock with approvals,
audit). What differs is vocabulary: a business has employees and assignments, not customers and contracts. The device's notice window also
said "RentFoxxy" for every tenant, which is wrong for any other tenant.

## Decision
- `tenants.customer_type` is `vendor` (default) or `business`, enforced by a database check constraint. It is set when an operator creates
  the tenant (`CreateTenantRequest.customer_type`, audited) and returned in `/v1/me` and `/v1/tenant`.
- **Wording only.** The console swaps terms through one mapping (`admin-ui/src/terms.ts`): customer → employee, contract → assignment,
  "With customer" → "Assigned", "In stock" → "Available", "Asset ID" → "Asset tag". No permission, policy, command or plan rule reads
  `customer_type`. Every guardrail is identical for both kinds.
- The CRM/ERP connector and its event names are unchanged; a business maps "employee" records to `customer.upserted` and "assignments" to
  `contract.upserted`. A friendlier HR connector, if wanted, is an M4 item.
- **Device branding:** the signed `show_notice` payload now carries `vendor_name` (the tenant's display name, set by the server, never typed
  by the requester). The laptop's notice window shows "This laptop is managed by {organisation}". Older agents ignore the field. The fixed QC
  test notice and default support text no longer name RentFoxxy.

## Consequences
- A tenant cannot change its own customer type; an operator can only set it at creation (changing it later is a database update for now).
- Tests: `TenancyTests.A_business_tenant_is_created_with_its_customer_type_and_unknown_types_are_refused`; `NoticeAndAccessTests` asserts
  `vendor_name` in the signed payload.
