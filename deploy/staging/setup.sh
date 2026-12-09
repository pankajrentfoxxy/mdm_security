#!/usr/bin/env bash
# One-time server setup for Devisafe staging (run as root on the VPS from /opt/devisafe). Safe to re-run.
# It ADDS: Docker (only if missing), /opt/devisafe, a .env with fresh random secrets (only if missing), one nginx site,
# a Let's Encrypt certificate for the subdomain, a renewal hook, the 8443 firewall rule and a daily backup.
# It does not edit or reload any other site's configuration except through "nginx -t && systemctl reload nginx".
set -euo pipefail
DOMAIN=devisafe.devicesure.in
CERT_EMAIL="${CERT_EMAIL:?set CERT_EMAIL (Lets Encrypt account email)}"
cd /opt/devisafe

command -v docker >/dev/null || apt-get install -y docker.io docker-compose-v2   # Ubuntu packages
docker compose version >/dev/null

if [ ! -f .env ]; then
  umask 077
  r() { openssl rand -hex 24; }
  cat > .env <<ENV
POSTGRES_PASSWORD=$(r)
RDC_OWNER_PASSWORD=$(r)
RDC_APP_PASSWORD=$(r)
MINIO_PASSWORD=$(r)
ERP_SECRET=$(openssl rand -hex 32)
SUPPORT_CONTACT=${SUPPORT_CONTACT:-your device administrator}
RELEASE=latest
ENV
  echo "Created /opt/devisafe/.env (root only)."
fi

# nginx site + certificate (HTTP first, then certbot adds HTTPS to this file only).
cp host-nginx-devisafe.conf /etc/nginx/sites-available/devisafe.conf
ln -sf /etc/nginx/sites-available/devisafe.conf /etc/nginx/sites-enabled/devisafe.conf
nginx -t && systemctl reload nginx
command -v certbot >/dev/null || apt-get install -y certbot python3-certbot-nginx
certbot --nginx -d "$DOMAIN" --non-interactive --agree-tos -m "$CERT_EMAIL" --redirect --keep-until-expiring

# The agent endpoint (Kestrel, port 8443) uses the same certificate: copy it where the container can read it, on every renewal.
cat > /etc/letsencrypt/renewal-hooks/deploy/devisafe.sh <<HOOK
#!/bin/sh
install -d -m 755 /opt/devisafe/tls
install -m 644 /etc/letsencrypt/live/$DOMAIN/fullchain.pem /opt/devisafe/tls/fullchain.pem
install -m 640 -g 1654 /etc/letsencrypt/live/$DOMAIN/privkey.pem /opt/devisafe/tls/privkey.pem
cd /opt/devisafe && docker compose restart api >/dev/null 2>&1 || true
HOOK
chmod 755 /etc/letsencrypt/renewal-hooks/deploy/devisafe.sh
/etc/letsencrypt/renewal-hooks/deploy/devisafe.sh

# Firewall: open only the agent port (80/443/22 are already open for the existing sites).
if command -v ufw >/dev/null && ufw status | grep -q "Status: active"; then ufw allow 8443/tcp; fi

# Daily backup at 02:30: database dump + the keys volume (CA and staging signing keys), 14 days kept, root only.
cat > /etc/cron.d/devisafe-backup <<CRON
30 2 * * * root cd /opt/devisafe && mkdir -p -m 700 backups && docker compose exec -T postgres pg_dump -U postgres -Fc rdc > backups/rdc-\$(date +\%F).dump && docker run --rm -v devisafe_keys:/k:ro -v /opt/devisafe/backups:/b alpine tar czf /b/keys-\$(date +\%F).tgz -C /k . && find backups -mtime +14 -delete
CRON
echo "Setup done."
