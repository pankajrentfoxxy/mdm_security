# Runbook: deploy Devisafe staging (devisafe.devicesure.in)

Design: ADR-0024. Files: `deploy/staging/`.

## First time
1. DNS: `A devisafe → 187.77.187.213`. All of this first-time setup was done on 2026-12-10 (release 5cdc789). The server also hosts DeviceSure, the RentFoxxy CRM and portals, Lokii, Work-plus and others: change nothing of theirs.
2. From the developer machine (Docker running, SSH key authorised for the server): `deploy/staging/deploy.sh root@187.77.187.213`.
   The first run copies the files and stops, asking for setup.
3. On the server: `cd /opt/devisafe && CERT_EMAIL=<email for Let's Encrypt notices> ./setup.sh`.
   Creates `.env` with random secrets, the nginx site, the certificate, the renewal hook, opens 8443 (ufw) and the daily backup.
   If Hostinger's panel firewall is on, also allow TCP 8443 there.
4. Run `deploy.sh` again: ships the images, migrates and starts the stack.
5. First accounts (on the server; each prints a one-time setup link):
   `docker compose run --rm -T api --create-owner platform <email> "<name>"` (Platform Owner) and
   `docker compose run --rm -T api --create-owner rentfoxxy <email> "<name>"` (tenant owner). Open
   `https://devisafe.devicesure.in/setup?token=<token>` to set the password and authenticator.

## Every later deploy
`deploy/staging/deploy.sh root@187.77.187.213` (migrations run before the new API starts).

## Checks
- `https://devisafe.devicesure.in` shows the sign-in page; `curl https://devisafe.devicesure.in/healthz` → `{"status":"ok"}`.
- `curl -s -o /dev/null -w "%{http_code}" -X POST https://devisafe.devicesure.in:8443/v1/agents/heartbeat` → `401` (needs a device cert).
- DeviceSure still answers on its own domain.

## Backups and restore
Daily 02:30 in `/opt/devisafe/backups` (14 days): `rdc-<date>.dump` and `keys-<date>.tgz` (the CA and staging keys; without them enrolled
laptops must re-enroll). Restore the dump with `pg_restore` into an empty `rdc` database (`backup-restore.md`).

## Remove staging completely
`cd /opt/devisafe && docker compose down -v`, delete `/etc/nginx/sites-enabled/devisafe.conf` and the `sites-available` file,
`nginx -t && systemctl reload nginx`, `certbot delete --cert-name devisafe.devicesure.in`, remove `/etc/cron.d/devisafe-backup` and
`/etc/letsencrypt/renewal-hooks/deploy/devisafe.sh`, `ufw delete allow 8443/tcp`.
