# Local development

Prerequisites: .NET 10 SDK, Node 22, Docker Desktop.

```sh
# 1. Infrastructure: PostgreSQL (15433), RabbitMQ (5672/15672), MinIO (9100/9101), dev OIDC (8081), OTel dashboard (18888)
docker compose -f deploy/compose/docker-compose.yml up -d

# 2. Schema, as the owner role (the API itself runs as rdc_app)
cd backend/src/Rdc.Api
ASPNETCORE_ENVIRONMENT=Development dotnet run -- --migrate

# 3. API on http://localhost:5080
ASPNETCORE_ENVIRONMENT=Development dotnet run

# 4. Admin UI on http://localhost:5173
cd admin-ui && cp .env.example .env.local && npm install && npm run dev
```

## Signing in (dev OIDC)
The dev IdP accepts any username. In the login form's claims box, enter for example:

```json
{ "amr": ["pwd", "mfa"], "aud": ["rdc-api"], "email": "you@dev.local", "name": "You" }
```

Without `"mfa"` in `amr`, the API returns `401 mfa_required`. A new user has no role (`403 no_role`) until a Platform Admin grants one.

The first Platform Admin is bootstrapped from `Identity:BootstrapPlatformAdmins` (dev: subject `dev-platform-admin`). Scripted token for that user:

```sh
curl -s -X POST http://localhost:8081/default/token \
  -d "grant_type=client_credentials&client_id=dev-platform-admin&client_secret=x"
```

## Tests
```sh
dotnet test --project backend/tests/Unit
dotnet test --project backend/tests/Architecture
dotnet test --project backend/tests/Integration      # needs Docker (Testcontainers)
dotnet test --project agent/tests/Rdc.Agent.Core.Tests
RDC_UPDATE_OPENAPI=1 dotnet test --project backend/tests/Integration   # regenerate docs/api/openapi.yaml
cd admin-ui && npm run gen:api                                          # regenerate the typed client
```

## Adding a table
New migrations must `GRANT` explicitly to `rdc_app` (there are no default privileges). Append-only tables must implement `IAppendOnly` and be added to the trigger list in `DbProtections`; an architecture test fails otherwise.

## Phase 1: enroll a device locally

The API listens on `http://localhost:5080` (admin) and `https://localhost:5443` (agents, client certificates, ASP.NET dev cert).

1. Grant yourself Operations: sign in as `dev-operator` once (gets 403), then as `dev-platform-admin` (Tenant Admin in RentFoxxy) grant the `operations` role
   in *Users and Roles* (or `POST /v1/users/{id}/role-assignments`). Platform Admin cannot register devices (separation of duties).
2. *Devices → Register device* with this machine's BIOS serial (`(Get-CimInstance Win32_BIOS).SerialNumber`).
3. *Enrollment and QC* → generate a token.
4. Run the agent without admin rights:
   `agent/src/Rdc.Agent.Service/bin/Debug/net10.0-windows10.0.19041.0/win-x64/RdcAgent.exe --dev-user-scope --endpoint https://localhost:5443/ --enroll-token <token> --insecure-dev-tls`
   (`--insecure-dev-tls` only tolerates the untrusted `CN=localhost` dev certificate and only for a localhost endpoint.)
5. See what the agent would send without enrolling: `RdcAgent.exe --collect`.
6. Simulated fleet: `dotnet run --project simulator/Rdc.Simulator -- --devices 50 --minutes 2 --interval-seconds 20 --insecure-dev-tls`
   (uses the `dev-operator` client-credentials token from the mock OIDC server; needs the Operations role from step 1).

7. Commands (Phase 2): grant `dev-itsupport` the `technician` role (same way as step 1), then
   `dotnet run --project simulator/Rdc.Simulator -- --devices 50 --minutes 3 --commands 100 --insecure-dev-tls`.
   Each simulated device long-polls and runs commands through the agent's own `CommandProcessor`. The run reports receipt p50/p95
   and replays forged envelopes (wrong device, replay, tampered, re-addressed, expired), which must all be refused. Exit code 0 = all checks passed.
   The real agent picks up commands too: request *refresh inventory* from the device page while `RdcAgent.exe --dev-user-scope …` runs.
8. Session lock on a real laptop: `docs/runbooks/physical-lock-test.md` (locks your screen; human run).

RabbitMQ (`amqp://rdc:rdc_dev@localhost:5672/`, console http://localhost:15672) wakes long-polls; without it the API falls back to DB re-polling.

Clean up the dev user-scope agent: delete `%LOCALAPPDATA%\RentFoxxy\RDC-dev` (state, heartbeat queue, command journal), and remove the `CN=<device id>, OU=RDC Device`
certificate from *Current User → Personal* (certmgr.msc). Then delete its key: `certutil -user -csp "Microsoft Platform Crypto Provider" -key`
lists `RDC-Device-…` keys; remove each with `certutil -user -csp "Microsoft Platform Crypto Provider" -delkey <name>`.

Build the MSI (unsigned): `dotnet publish agent/src/Rdc.Agent.Service -c Release -o agent/artifacts/publish/RdcAgent` and
`dotnet publish agent/src/Rdc.Agent.SessionHost -c Release -o agent/artifacts/publish/RdcAgent` (same folder), then
`dotnet build agent/installer/Rdc.Agent.Installer.wixproj -c Release` → `agent/installer/bin/x64/Release/rdc-agent.msi`.

## ERP sync (Phase 3)
Without configuration the ERP endpoints answer 503 (fail closed). For local testing set dev-only values outside the repo, e.g.
`dotnet user-secrets --project backend/src/Rdc.Api set "Erp:InboundSecrets:0" "<random 32+ chars>"`, plus `Erp:OutboundSecret` and
`Erp:CrmBaseUrl` if a CRM is running. Never commit secrets. The CRM side is in `erp-adapter/crm-module` (`npm test`).

