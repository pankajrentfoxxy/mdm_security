# ADR-0024: Staging environment on a shared VPS

Status: accepted (Phase S). Production hosting, keys and storage are decided in Phase P and supersede this for production.

## Context
Phase S needs Devisafe reachable from a real laptop over the internet. The owner's Hostinger VPS (Ubuntu, host nginx) already serves the
live DeviceSure site. Staging must not disturb it, must keep secrets off the repo, and must be honest that it is not production.

## Decision
- **Address:** console `https://devisafe.devicesure.in` (host nginx, Let's Encrypt). Agent endpoint `https://devisafe.devicesure.in:8443/`:
  Kestrel terminates TLS with the same certificate and validates the device certificate itself (mTLS), so no proxy sits in the device path.
- **Isolation from DeviceSure:** Docker Compose project `devisafe` in `/opt/devisafe`; only the console (127.0.0.1:15081) and 8443 are
  published; Postgres and MinIO are not. The only host change is one nginx site file (`nginx -t` before reload), the certificate, a renewal
  hook, one firewall rule (8443) and a backup cron entry. Memory limits on every container.
- **Environment `Staging`:** the file-based dev KMS (it refuses `Production`) and a server-generated device CA, both named DEV, stored in the
  `keys` volume and backed up daily with the database. They are test keys: never reused for production.
- **Secrets:** generated on the server into `/opt/devisafe/.env` (root only). The repo holds templates only.
- **Sign-in:** built-in accounts (password + authenticator). The company-SSO button is hidden when no IdP is configured.
- **Client IPs:** the API trusts `X-Forwarded-For` only from the Docker network and never on the agent port. Host nginx overwrites the header
  with the real client address.
- **Images:** built on the developer machine and shipped over SSH (`deploy/staging/deploy.sh`), so the server holds no GitHub credentials.
  MinIO no longer publishes images; staging ships the last official images, retagged `devisafe-minio/mc:2025-09`. RabbitMQ is left out
  (optional on a single node).
- **Agent installer:** unsigned until a code-signing certificate exists (SmartScreen warns); update packages are still signed by the server.

## Consequences
- A VPS outage or compromise affects both products; staging holds test data only.
- Production (Phase P) needs a real KMS/HSM, an offline CA ceremony (`device-ca.md`), managed S3 with object lock and a signed installer.
