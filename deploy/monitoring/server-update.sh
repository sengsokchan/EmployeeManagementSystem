#!/bin/bash
# Runs on the live server as root (deploy-monitoring.ps1 calls it): server-update.sh <folder with the new files>
# Updates the three API services so they show /metrics, then starts Prometheus and Grafana.
# If the API does not become ready, the old version is put back.
set -euo pipefail
new=${1:?folder with the new files}
base=/opt/hr-platform/hr-api
services="hr-api payroll-service notification-service"
app="docker compose --project-directory $base/deploy/aws -f $base/deploy/aws/docker-compose.yml"
stamp=$(date +%Y%m%d-%H%M%S)
backup=/opt/hr-platform-backup/$stamp

ready() {
    for _ in $(seq 40); do
        if $app exec -T caddy sh -c 'wget -q -O /dev/null http://hr-api:5088/health/ready && wget -q -O /dev/null http://payroll-service:5090/health && wget -q -O- http://notification-service:5092/health | grep -q "\"messaging\":\"up\""' 2>/dev/null; then return 0; fi
        sleep 3
    done
    return 1
}

mkdir -p "$backup"
cp -a $base/src "$backup/src"
for s in $services; do docker tag "hrplatform-aws-$s:latest" "hrplatform-aws-$s:before-monitoring"; done

restore() {
    echo "Putting the old version back." >&2
    for d in HrApi PayrollService NotificationService; do rm -rf "${base:?}/src/$d"; cp -a "$backup/src/$d" "$base/src/$d"; done
    for s in $services; do docker tag "hrplatform-aws-$s:before-monitoring" "hrplatform-aws-$s:latest"; done
    $app up -d --no-deps --no-build $services
    ready && echo "The old version is running again." >&2
    exit 1
}
trap restore ERR

for d in HrApi PayrollService NotificationService; do rm -rf "${base:?}/src/$d"; cp -a "$new/hr-api/src/$d" "$base/src/$d"; done
for s in $services; do $app build -q "$s"; done          # the old version keeps running while this builds
$app up -d --no-deps $services
ready
trap - ERR
echo "API services updated."

rm -rf $base/deploy/monitoring
cp -a "$new/hr-api/deploy/monitoring" $base/deploy/monitoring
chmod -R a+rX $base/deploy/monitoring                      # Prometheus and Grafana do not run as root
cd $base/deploy/monitoring
docker compose up -d --quiet-pull --force-recreate
for _ in $(seq 30); do
    if curl -fsS -o /dev/null http://127.0.0.1:9090/-/ready 2>/dev/null && curl -fsS -o /dev/null http://127.0.0.1:3000/api/health 2>/dev/null; then echo "READY"; exit 0; fi
    sleep 3
done
docker compose logs --tail 30
echo "Prometheus or Grafana did not start. The API is not affected." >&2
exit 1
