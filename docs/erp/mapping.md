# RentFoxxy CRM ↔ RDC entity mapping

**Status: BLOCKED — the RentFoxxy CRM repository was not provided.**

The build prompt requires reading the real CRM schema (assets, customers, contracts, dispatch, returns, overdue/finance cases) before writing this mapping and the CRM-side module. Guessing table names would violate "never invent facts".

## What RDC expects (from the build prompt), to be mapped onto real CRM tables

| RDC entity / event | RDC fields needed | CRM table/columns | Notes |
|---|---|---|---|
| Device (`asset.registered/updated`) | asset ID, serial, manufacturer, model | ? | Serial normalised upper-case, trimmed |
| Customer (`customer.upserted`) | ERP customer ID, name, support contact, (flags if held) | ? | Flags default false in RDC |
| RentalContract (`contract.upserted`) | ERP contract ID, customer, status, start/end | ? | |
| Assignment (`device.dispatched`) | asset, contract, customer, dispatched_at | ? | Rejected if device not QC-passed or assigned elsewhere |
| Return (`device.returned`) | asset, returned_at | ? | Opens return checklist |
| Overdue case (`contract.overdue_case_*`) | contract, case ref, status | ? | Reference only — never triggers commands |

## To unblock
Provide the CRM repository (read-only) or a schema dump (`pg_dump --schema-only`) plus the routes that change assets, dispatch, returns and finance cases.
