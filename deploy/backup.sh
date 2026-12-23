#!/bin/sh
# Database backups. Runs in the "backup" container (the postgres image, so pg_dump matches the server's version):
#   once at start, then every day at BACKUP_HOUR (UTC). "backup.sh now" makes one backup and exits.
# Each dump is restored into a scratch database before it counts: a backup that can't be restored isn't one.
# Dumps older than BACKUP_KEEP_DAYS go. The time of the last good backup goes to node-exporter's textfile
# collector, so Grafana alerts when backups stop.
set -eu

run() {
  stamp=$(date -u +%Y-%m-%dT%H%MZ)
  file="/backups/fairpoint-$stamp.dump"
  pg_dump -h postgres -U postgres -d fairpoint --format=custom --file="$file.part"

  dropdb -h postgres -U postgres --if-exists restore_check
  createdb -h postgres -U postgres restore_check
  pg_restore -h postgres -U postgres -d restore_check --exit-on-error --no-owner "$file.part"
  tables=$(psql -h postgres -U postgres -d restore_check -At -c "select count(*) from information_schema.tables where table_schema = 'public'")
  dropdb -h postgres -U postgres restore_check

  mv "$file.part" "$file"
  find /backups -name 'fairpoint-*.dump' -mtime +"${BACKUP_KEEP_DAYS:-14}" -delete
  cat > /metrics/backup.prom.tmp <<METRICS
# HELP fairpoint_backup_last_success_timestamp_seconds When the last database backup was written and restored.
# TYPE fairpoint_backup_last_success_timestamp_seconds gauge
fairpoint_backup_last_success_timestamp_seconds $(date +%s)
# HELP fairpoint_backup_size_bytes Size of the last database backup.
# TYPE fairpoint_backup_size_bytes gauge
fairpoint_backup_size_bytes $(stat -c %s "$file")
METRICS
  mv /metrics/backup.prom.tmp /metrics/backup.prom
  echo "backup ok: $file ($(stat -c %s "$file") bytes, restore check found $tables tables)"
}

if [ "${1:-}" = now ]; then run; exit 0; fi
while true; do
  run || echo "backup FAILED" >&2
  now=$(date -u +%s)
  next=$(date -u -d "today ${BACKUP_HOUR:-3}:00" +%s)
  [ "$next" -gt "$now" ] || next=$(date -u -d "tomorrow ${BACKUP_HOUR:-3}:00" +%s)
  sleep $((next - now))
done
