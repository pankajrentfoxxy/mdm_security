#!/usr/bin/env bash
# Build the images on this machine and ship them to the staging server over SSH (no GitHub credentials on the server).
#   deploy/staging/deploy.sh <ssh-target>        e.g. root@187.77.187.213
# Then on first deploy, on the server: cd /opt/devisafe && CERT_EMAIL=... ./setup.sh
set -euo pipefail
TARGET="${1:?usage: deploy.sh user@host}"
cd "$(dirname "$0")/../.."
RELEASE="$(git rev-parse --short HEAD)$(git diff --quiet || echo -dirty)"

docker build --platform linux/amd64 -f deploy/staging/Dockerfile.api -t devisafe-api:"$RELEASE" .
docker build --platform linux/amd64 -f deploy/staging/Dockerfile.ui -t devisafe-ui:"$RELEASE" .

ssh "$TARGET" 'mkdir -p /opt/devisafe'
scp deploy/staging/{docker-compose.yml,postgres-init.sh,host-nginx-devisafe.conf,setup.sh} "$TARGET":/opt/devisafe/
ssh "$TARGET" 'chmod 755 /opt/devisafe/*.sh; command -v docker >/dev/null && test -f /opt/devisafe/.env'   || { echo "First deploy: on the server run  cd /opt/devisafe && CERT_EMAIL=<email> ./setup.sh  then run this again."; exit 2; }
# MinIO images are no longer published; ship the cached official ones once (tag them locally from minio/minio and minio/mc).
ssh "$TARGET" 'docker image inspect devisafe-minio:2025-09 devisafe-mc:2025-09 >/dev/null 2>&1'   || docker save devisafe-minio:2025-09 devisafe-mc:2025-09 | gzip | ssh "$TARGET" 'gunzip | docker load'
docker save devisafe-api:"$RELEASE" devisafe-ui:"$RELEASE" | gzip | ssh "$TARGET" 'gunzip | docker load'

ssh "$TARGET" bash -s "$RELEASE" <<'REMOTE'
set -euo pipefail
cd /opt/devisafe
sed -i "s/^RELEASE=.*/RELEASE=$1/" .env
docker compose up -d postgres minio minio-init
docker compose run --rm -T api --migrate < /dev/null   # -T and /dev/null: do not swallow the rest of this script
docker compose up -d api ui
docker image prune -f >/dev/null
docker compose ps
REMOTE
echo "Deployed $RELEASE"
