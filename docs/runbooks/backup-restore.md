# Backup and restore (with audit-chain check)

The database is the system of record; the audit hash chain proves nothing was changed after the fact. A restore is only good when
row counts match **and** every tenant's chain verifies. Run the drill at least once a quarter and after every major migration.

## Backup
1. Logical dump as a superuser (keeps owners, grants, RLS policies and the `rdc_platform` SECURITY DEFINER functions):
   `pg_dump -Fc -U postgres -d rdc -f rdc-$(date +%Y%m%d-%H%M).dump`
2. Record the SHA-256 of the file next to it: `sha256sum rdc-*.dump > rdc-*.dump.sha256`.
3. Store it encrypted in the same region as production (India). Keep 35 daily and 12 monthly copies (proposed; confirm with legal).
4. Managed Postgres: also keep point-in-time recovery on (7 days minimum). The dump is the portable copy, PITR the fast one.
5. Audit archives and daily digests are already in WORM object storage (ADR-0015); they are not part of the dump.

## Restore drill (never into the live database)
1. `createdb -U postgres -O rdc_owner rdc_restore_drill`
2. `pg_restore -U postgres -d rdc_restore_drill --exit-on-error rdc-….dump`
   **Do not use `--no-owner`**: it hands the `rdc_platform_*` functions to another role and breaks the operator views.
3. Check the roles: `rdc_app` must not be superuser or BYPASSRLS; `SELECT count(*) FROM pg_class WHERE relforcerowsecurity` must equal the
   number of tenant tables (`TenancyProtections.TenantTables`, 31 in M2).
4. Compare row counts of every table between the source and the restore (query below). They must be identical.
   ```sql
   SELECT table_name, (xpath('/row/c/text()', query_to_xml(format('SELECT count(*) AS c FROM %I', table_name), false, true, '')))[1]::text
   FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE' AND table_name NOT LIKE 'heartbeats_%' ORDER BY 1;
   ```
5. Verify every tenant's audit chain against the restore, with the app role:
   `ConnectionStrings__App="Host=…;Database=rdc_restore_drill;Username=rdc_app;Password=…" RdcApi --verify-audit`
   Every line must say `verified`; the exit code is 0 only then. A `BROKEN` line names the first broken seq: stop and treat it as an incident.
6. Compare the last `seq` and hash per tenant with the latest WORM digest (`tenants/{id}/audit/…`) for the backup time.
7. Drop the drill database. Record date, dump hash, counts and the verify output in `docs/evidence/`.

## Real restore
Same steps into a new database, then point `ConnectionStrings:App` and `ConnectionStrings:Migrations` at it, run `--migrate --dry-run`
(nothing pending is expected) and start the API. Agents reconnect on their own; queued heartbeats fill the gap.

## Drill run, 2026-12-10 (dev)
- Dump of the dev DB, 1.16 MB, SHA-256 `92b6821e…438acc4`. Restore exit code 0, owners and grants preserved.
- Row counts identical on all 36 tables (audit_events 3,136, devices 291, commands 371, heartbeats 1,515, security_events 497).
- 31 tables with forced RLS; `rdc_platform_device_counts` and `rdc_platform_serial_conflicts` still owned by `rdc_platform`.
- `--verify-audit`: platform 2 events verified, RentFoxxy 3,134 events verified, exit 0.
- Negative check: one audit row changed in the drill copy (trigger disabled as superuser) → `BROKEN first broken seq 3131: hash_mismatch`, exit 1.
- Drill database and dump deleted afterwards.
