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
