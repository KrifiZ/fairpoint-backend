# Database backups

The `backup` service in `docker-compose.yml` runs `deploy/backup.sh`: one backup when it starts, then one a day at
`BACKUP_HOUR` (UTC, default 3). Each backup is a `pg_dump` in custom format, and it only counts once it has been
restored into a scratch database (`restore_check`, dropped right after). Dumps older than `BACKUP_KEEP_DAYS`
(default 14) are deleted.

| `.env` on the server | Default | |
|---|---|---|
| `BACKUP_DIR` | `./backups` (`/opt/fairpoint/backups`) | Where the dumps go. Point it at a mounted disk: the default is on the same SD card as the database. |
| `BACKUP_KEEP_DAYS` | `14` | |
| `BACKUP_HOUR` | `3` | Hour of the day, UTC. |

Grafana's server dashboard shows the age and size of the last good backup, and the "No database backup for over a
day" alert fires after 26 hours without one.

## Make one now

```sh
cd /opt/fairpoint && docker compose run --rm backup now
```

## Restore

Stop the API so nothing writes meanwhile, restore over the live database, start it again:

```sh
cd /opt/fairpoint
docker compose stop api
docker compose exec -T postgres pg_restore -U postgres -d fairpoint --clean --if-exists --no-owner < backups/fairpoint-<time>.dump
docker compose start api
```
