#!/usr/bin/env bash
# Runs on the server from the directory holding docker-compose.yml and .env (/opt/fairpoint).
# Usage: deploy/deploy.sh <tag>. Pulls the images, migrates, starts, and goes back to the last tag if /health fails.
set -euo pipefail
cd "$(dirname "$0")/.."

new=$1
prev=$(cat .tag 2>/dev/null || true)
POSTGRES_PASSWORD=$(grep '^POSTGRES_PASSWORD=' .env | cut -d= -f2-)

up() {
  export TAG=$1
  docker compose pull --quiet api stt
  docker compose up -d --wait postgres
  # ponytail: migrations only go forward; a rollback keeps the new schema, so migrations must stay backward compatible.
  docker compose run --rm --no-deps --entrypoint /app/efbundle api \
    --connection "Host=postgres;Database=fairpoint;Username=postgres;Password=$POSTGRES_PASSWORD"
  docker compose up -d --remove-orphans
  restart_changed
}

# Config is bind-mounted, and a running container keeps the files it started with (a single-file mount even keeps
# the old file after it's replaced). Restart a service when its files changed since the last deploy.
restart_changed() {
  for pair in nginx:deploy/nginx.conf backup:deploy/backup.sh grafana:deploy/grafana prometheus:deploy/prometheus.yml; do
    svc=${pair%%:*} path=${pair#*:}
    [ -e "$path" ] || continue
    sum=$(find "$path" -type f -print0 | sort -z | xargs -0 sha256sum | sha256sum | cut -c1-16)
    if [ "$(cat ".config-$svc" 2>/dev/null)" != "$sum" ]; then
      docker compose restart "$svc" && echo "$sum" > ".config-$svc"
    fi
  done
}

healthy() {
  for _ in $(seq 30); do
    curl -fsS http://127.0.0.1:8090/health >/dev/null 2>&1 && return 0
    sleep 2
  done
  return 1
}

up "$new"
if healthy; then
  echo "$new" > .tag
  docker image prune -f >/dev/null
  echo "Deployed $new"
  exit 0
fi

echo "Health check failed for $new" >&2
docker compose logs --tail 50 api >&2
if [ -n "$prev" ]; then
  up "$prev"
  healthy && echo "Rolled back to $prev" >&2
fi
exit 1
