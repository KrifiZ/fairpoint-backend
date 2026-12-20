# FairPoint backend

ASP.NET Core (.NET 10) API, Hangfire queue on PostgreSQL, SignalR hubs, and a Python speech-to-text service.
Design: [docs/system-design.md](docs/system-design.md).

## Run locally

```sh
POSTGRES_PASSWORD=postgres docker compose up -d postgres
dotnet run --project src/FairPoint.Api   # http://localhost:5067
```

Metrics in Grafana, without a login, at http://localhost:3000:

```sh
docker compose -f docker-compose.yml -f docker-compose.dev.yml up -d grafana
```

In Development migrations run on startup. Useful pages: `/scalar` (API docs), `/hangfire` (queue), `/health`, `/metrics`.

```sh
dotnet test   # Docker must be running: API tests start their own Postgres
dotnet tool restore && dotnet ef migrations add <Name> -p src/FairPoint.Api -o Data/Migrations
```

## Layout

- `src/FairPoint.Api/Features/*` – one folder per feature (endpoints, services, jobs)
- `src/FairPoint.Api/Domain` – entities, `Data` – DbContext and migrations, `Hubs` – SignalR
- `stt/` – faster-whisper service, `deploy/` – nginx, Prometheus and Grafana config
