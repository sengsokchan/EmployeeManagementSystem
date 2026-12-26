#!/bin/bash
# Runs on the EC2 server as root (deploy.ps1 calls it). Safe to run again: secrets and data are kept.
# Usage: server-setup.sh <site address> [more addresses], for example: server-setup.sh hr.bopta.dev bopta.dev
set -euo pipefail
: "${1:?usage: server-setup.sh <site address> [more addresses]}"
addresses=$(printf ', %s' "$@"); addresses=${addresses:2}
origins=$(printf ',https://%s' "$@"); origins=${origins:1}
cd "$(dirname "$0")"

if ! docker compose version >/dev/null 2>&1; then
    export DEBIAN_FRONTEND=noninteractive
    cloud-init status --wait >/dev/null 2>&1 || true
    apt-get -o DPkg::Lock::Timeout=300 update -q
    apt-get -o DPkg::Lock::Timeout=300 install -y -q docker.io docker-compose-v2 docker-buildx openssl
    systemctl enable --now docker
fi

# Extra room while the four .NET images are being built.
if [ ! -f /swapfile ]; then
    fallocate -l 2G /swapfile
    chmod 600 /swapfile
    mkswap /swapfile >/dev/null
    swapon /swapfile
    echo "/swapfile none swap sw 0 0" >> /etc/fstab
fi

# Random secrets, created once on the server and never copied anywhere.
umask 077
if [ ! -f secrets.env ]; then
    {
        echo "SA_PASSWORD=Sa1-$(openssl rand -hex 20)"
        echo "RABBITMQ_PASSWORD=$(openssl rand -hex 24)"
        echo "NOTIFICATION_CLIENT_SECRET=$(openssl rand -hex 32)"
        echo "PARTNER_DEMO_SECRET=$(openssl rand -hex 32)"
    } > secrets.env
fi
{ cat secrets.env; echo "SITE_ADDRESSES=\"$addresses\""; echo "SITE_ORIGINS=$origins"; } > .env

if [ ! -f jwt-private.pem ]; then
    openssl genrsa -out jwt-private.pem 2048 2>/dev/null
fi
# The API runs as the non-root "app" user (uid 1654 in the .NET images) and must be able to read the key.
chown 1654 jwt-private.pem
chmod 400 jwt-private.pem

# Build one image at a time to stay within the memory of a small server.
for service in hr-api payroll-service notification-service gateway; do
    docker compose build -q "$service"
done
docker compose up -d --quiet-pull
docker compose up -d --no-deps --force-recreate caddy    # picks up a changed Caddyfile or website
docker image prune -f >/dev/null

for _ in $(seq 60); do
    if docker compose exec -T caddy wget -q -O /dev/null http://hr-api:5088/health/ready 2>/dev/null; then
        docker compose ps --format 'table {{.Service}}\t{{.Status}}'
        echo "READY"
        exit 0
    fi
    sleep 3
done
docker compose ps -a
docker compose logs --tail 40 db-init hr-api
echo "The API did not become ready." >&2
exit 1
