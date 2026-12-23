# FairPoint backend

The API behind FairPoint: a couple records, uploads or pastes an argument, and gets back a clean script and a verdict on who argued more fairly.

[![CI](https://github.com/KrifiZ/fairpoint-backend/actions/workflows/ci.yml/badge.svg)](https://github.com/KrifiZ/fairpoint-backend/actions/workflows/ci.yml)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)
![PostgreSQL 18](https://img.shields.io/badge/PostgreSQL-18-336791)
![Claude](https://img.shields.io/badge/AI-Claude-D97757)

Frontend: [fairpoint-frontend](https://github.com/KrifiZ/fairpoint-frontend) · Full design: [docs/system-design.md](docs/system-design.md)

![API documentation in Scalar](docs/screenshots/scalar.png)

## Features

- **Three ways in.** Paste or upload a chat export (WhatsApp text or zip, Messenger JSON), upload a recording or video (resumable, up to 500 MB), or record live in the browser in 30-second pieces that are transcribed while the couple talks.
- **Processing pipeline.** Hangfire jobs: ffmpeg extracts the audio, a faster-whisper service transcribes and diarizes it, Claude writes the script and the verdict. Media is deleted once it's transcribed, and a failed argument can be retried without paying for the script twice.
- **Safety first.** Signs of threats, abuse or self-harm mean no winner and no court: the verdict page shows support resources instead.
- **Public court.** Couples can post an anonymised case. Claude checks the name and rewrites the script without names, places or workplaces; strangers vote, and a share link shows the result to the partner.
- **Accounts.** Email and password, Google sign-in, email codes and one-time login links, notifications with email preferences, and closing an account deletes its data.
- **Pro plan.** Stripe Checkout, the customer portal and signed webhooks. Free is 3 arguments a month, Pro is €10 for 100, with script downloads.
- **Observability.** OpenTelemetry metrics in Prometheus, three Grafana dashboards and six alert rules, plus a daily backup that is checked by restoring it.

## Screenshots

| | |
|---|---|
| ![Grafana: API](docs/screenshots/grafana-api.png) **Grafana: API** · traffic, response times, arguments by source | ![Grafana: processing](docs/screenshots/grafana-processing.png) **Grafana: processing** · queue wait, Claude call time, AI spend |
| ![Grafana: server](docs/screenshots/grafana-server.png) **Grafana: server** · CPU, memory, disk, database, last backup | ![Grafana: alerts](docs/screenshots/grafana-alerts.png) **Grafana: alerts** · disk, AI spend, queue, errors, backups, API down |
| ![Prometheus query](docs/screenshots/prometheus.png) **Prometheus** · requests per route | ![Prometheus targets](docs/screenshots/prometheus-targets.png) **Prometheus** · API, Postgres and node targets |
| ![Hangfire](docs/screenshots/hangfire.png) **Hangfire** · analysis and email jobs | ![Scalar](docs/screenshots/scalar.png) **Scalar** · every endpoint, grouped by feature |

## How it fits together

```mermaid
flowchart LR
  web[React app] -->|HTTPS| nginx --> api[ASP.NET Core API]
  stripe[Stripe] -->|signed webhook| nginx
  api --> pg[(PostgreSQL)]
  api -->|enqueue| hf[Hangfire jobs]
  hf --> stt[faster-whisper service]
  hf --> claude[Claude API]
  hf --> mail[SMTP / Azure email]
  prom[Prometheus] -->|scrape| api
  grafana[Grafana] --> prom
```

Long work never runs inside a request: it goes through Hangfire, and speech-to-text has its own queue with one worker. SignalR pushes progress; the frontend also polls.

## Requirements

- .NET 10 SDK
- Docker (PostgreSQL, the speech-to-text service, monitoring, and the API tests)
- An Anthropic API key for the analysis; Google, Stripe and email are optional locally

## Quick start

```sh
POSTGRES_PASSWORD=postgres docker compose up -d postgres
dotnet user-secrets set "Anthropic:ApiKey" "<key>" --project src/FairPoint.Api
dotnet run --project src/FairPoint.Api   # http://localhost:5067
```

Migrations run on startup in Development. Then open:

| Page | What |
|---|---|
| http://localhost:5067/scalar | API documentation |
| http://localhost:5067/hangfire | job queue |
| http://localhost:5067/health | health check |
| http://localhost:5067/metrics | Prometheus metrics |

Speech-to-text and monitoring (Grafana without a login at http://localhost:3000):

```sh
POSTGRES_PASSWORD=postgres docker compose up -d stt
POSTGRES_PASSWORD=postgres docker compose -f docker-compose.yml -f docker-compose.dev.yml up -d grafana
```

## Tests

```sh
dotnet test   # Docker must be running: the API tests start their own PostgreSQL
```

The tests run the real API against PostgreSQL, with fakes for speech-to-text, Claude, email and Stripe (webhooks are signed the way Stripe signs them).

## Configuration

Locally the settings come from `appsettings.Development.json` and `dotnet user-secrets`. On the server they come from `.env` next to `docker-compose.yml`:

| Variable | Needed | What |
|---|---|---|
| `POSTGRES_PASSWORD` | yes | database password |
| `APP_BASE_URL` | yes | the site's address, used in links and emails |
| `ANTHROPIC_API_KEY` | yes | Claude, for the script, verdict and court anonymising |
| `GOOGLE_CLIENT_ID`, `GOOGLE_CLIENT_SECRET` | for Google sign-in | OAuth client |
| `SMTP_HOST`, `SMTP_PORT`, `SMTP_USER`, `SMTP_PASSWORD`, `SMTP_FROM` | for email | any SMTP server, for example Gmail with an app password |
| `ACS_EMAIL_CONNECTION_STRING` | instead of SMTP | Azure Communication Services email |
| `STRIPE_SECRET_KEY`, `STRIPE_WEBHOOK_SECRET`, `STRIPE_PRICE_ID` | for Pro | Stripe key, webhook signing secret and the Pro price |
| `ALERT_EMAIL` | for alerts | where Grafana sends alerts |
| `BACKUP_DIR`, `BACKUP_HOUR`, `BACKUP_KEEP_DAYS` | no | backup folder (default `./backups`), hour in UTC (3) and days kept (14), see [docs/backups.md](docs/backups.md) |

Without email settings, emails are not sent: the log only notes who would have got which subject.

## Deployment

Every push to `main` runs the tests, builds the `api` and `stt` images for arm64 into GHCR, and deploys them with [`deploy/deploy.sh`](deploy/deploy.sh): pull, migrate with an EF bundle, start, and go back to the previous version if `/health` fails. The deploy job runs on GitHub's own runners and reaches the server over Tailscale, so pull requests from forks never get near it.

The server runs everything with Docker Compose behind nginx. The app is private to the tailnet; only Stripe's webhook path is public.

## Project layout

```
src/FairPoint.Api/
  Features/<Feature>/   endpoints, services and jobs for one feature
                        (Arguments, Auth, Billing, Court, Me, Notifications, Processing)
  Domain/               entities
  Data/                 DbContext and migrations
  Hubs/                 SignalR
tests/FairPoint.Api.Tests/
stt/                    faster-whisper service (Python) and its benchmarks
deploy/                 nginx, Prometheus, Grafana, backups and the deploy script
docs/                   design, ADRs, benchmarks, backups
```

New migration:

```sh
dotnet tool restore && dotnet ef migrations add <Name> -p src/FairPoint.Api -o Data/Migrations
```

## Documentation

- [System design](docs/system-design.md): what the app does and why it's built this way
- [Speech-to-text benchmarks](docs/benchmarks.md): model sizes and speed on the server
- [Backups](docs/backups.md): how they run and how to restore one
- [Decisions](docs/adr): architecture decision records

## Contributing

Issues and pull requests are welcome. Commits follow [Conventional Commits](https://www.conventionalcommits.org) (`feat(court): add vote endpoint`). Workflows on pull requests from forks wait for approval.

## License

No license yet: all rights reserved.
