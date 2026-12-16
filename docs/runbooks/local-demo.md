# Local demo: the console with realistic data on one laptop

For trying the console locally. Simulated laptops only: **nothing is installed on this computer.**

1. Start the services: `docker compose -f deploy/compose/docker-compose.yml up -d`.
2. Optional, for a clean start: back up the dev database
   (`docker exec rdc-dev-postgres-1 pg_dump -U postgres -Fc rdc > rdc-backup.dump`), then drop it and re-run `deploy/compose/postgres-init.sql`
   without its `CREATE ROLE` lines.
3. Make a throwaway CRM signing secret for this session, e.g. `python -c "import secrets;print(secrets.token_hex(32))"`. Never commit it.
4. Migrate and run the API with that secret:
   ```
   cd backend/src/Rdc.Api
   ASPNETCORE_ENVIRONMENT=Development dotnet run -- --migrate
   ASPNETCORE_ENVIRONMENT=Development Erp__InboundSecrets__0=<secret> dotnet run
   ```
5. In another terminal, load the demo and keep it running (each laptop reports every ~10 minutes, like the real agent, until Ctrl+C):
   ```
   cd simulator/Rdc.Simulator
   RDC_DEMO_ERP_SECRET=<secret> dotnet run -- --demo --insecure-dev-tls
   ```
   It creates 6 fictional customer companies with contracts, 36 Dell/HP/Lenovo laptops (26 with customers, 8 being set up, 2 not yet
   set up), five genuine problems (BitLocker off ×2, Defender off, a swapped memory module, a worn battery), six completed commands, and
   gives the test users `dev-operator` and `dev-itsupport` everyday roles through the audited API. Three laptops stop reporting after their first
   report and show as "missed reports" about 30 minutes later (3 missed 10-minute intervals). Run it once per fresh database; a second run adds another 36 laptops.
6. Start the console: `cd admin-ui && npm run dev`, open http://localhost:5173, choose **Sign in with company SSO**, enter the user name
   `dev-operator` (or `dev-itsupport` to approve requests), and in the claims box paste
   `{ "amr": ["pwd","mfa"], "aud": ["rdc-api"], "email": "you@dev.local", "name": "You" }`.
7. Check the tracking screens end to end (changes demo data, takes up to 12 minutes): `cd admin-ui && node scripts/check-tracking.mjs <out-dir>`.
   Alert email needs `Smtp__PickupDirectory=<folder> Smtp__From=alerts@demo.example` on the API in step 4; it then writes files and sends nothing.
8. Check assign, lock and remote wipe end to end (simulated laptops only): add `Wipe__ConsolePermits=true` to the local API in step 4, then
   `cd admin-ui && node scripts/check-wipe.mjs <out-dir>`.
9. Screenshots for review: `cd admin-ui && npm run screenshots -- <out-dir>`.
