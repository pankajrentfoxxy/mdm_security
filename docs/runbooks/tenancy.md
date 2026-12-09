# Runbook: tenancy operations (M1)

## Apply the M1 migration to an existing database
1. Back up first: `pg_dump -Fc -U postgres rdc > rdc-pre-m1.dump`.
2. Create the roles once (idempotent): `psql -U postgres -d rdc -f deploy/compose/postgres-m1-roles.sql`.
   This creates `rdc_platform` (NOLOGIN BYPASSRLS) and grants it to `rdc_owner`.
3. Dry run: `dotnet run --project backend/src/Rdc.Api -- --migrate --dry-run`.
   It prints, per table: rows before, rows after, rows in RentFoxxy, and a check. Everything is rolled back.
4. Real run: `dotnet run --project backend/src/Rdc.Api -- --migrate`. It runs in one transaction and commits only when every table kept its row count and every row belongs to RentFoxxy. Otherwise nothing changes.
5. Check:
   - `SELECT slug FROM tenants` returns `platform` and `rentfoxxy`.
   - `SELECT count(*) FROM pg_class WHERE relrowsecurity AND relforcerowsecurity` returns 30.

The migration refuses to run if `rdc_app` is SUPERUSER or BYPASSRLS, or if `rdc_platform` is missing.

## First platform owner and tenant owners
- Platform owner: `dotnet run --project backend/src/Rdc.Api -- --create-owner platform <email> "<name>"`. It prints a single-use setup token (72 h).
  Open `<admin-ui>/setup?token=<token>`, choose a password, add an authenticator app and confirm a code.
- Onboard a vendor in *Tenants → Onboard tenant*. This creates the tenant's keys and CA intermediate. Then use *Invite owner* and send the one-time link through your usual channel.

## Support access
- Platform Support uses *Tenants → Request support access* with a reason.
- The vendor's Tenant Admin approves it in *Support access*. This needs step-up, and access lasts 4 h, read-only.
- Use the header switcher to act in that tenant. Every page is in the tenant's audit log with the grant id.
- The vendor can end it at any time.

## Suspend a tenant
- Use *Tenants → Suspend* with a reason. Its users can still read. Writes, enrollment and new commands stop. Devices are not touched.
- Use *Reactivate* to restore it.

## Suspected compromise of a tenant key
- **Command-signing key.** Stop dispatch for that tenant by suspending it. Then rotate the key in the KMS: a new version with a new key id. Agents pick up new keys on re-enrollment until rotation with overlap (M4).
- **Device CA intermediate.** Issue a new intermediate under the platform root and re-enroll the devices. Certificates under the old intermediate fail chain validation once it is replaced in `tenants.device_ca_certificate_pem`.
- Other tenants are unaffected: their keys and intermediates are separate.
- **Platform root.** This is a platform incident: every intermediate must be re-issued. Custody is open blocker B1.
