# ADR 0012: Monitoring runs inside the app, not as a separate monitoring service

- Status: accepted
- Date: 2026-12-18

## Context

Spec §3 budgets a 512 MiB "Monitoring" service (metrics and alerts), and spec §4 sketches an `IPAHub.Monitoring`
project with an `infrastructure/monitoring` folder. Sideload runs as one app container, its MySQL and cloudflared on a
server shared with the owner's live site ([ADR 0001](0001-one-process-modular-monolith.md), docs/deploy.md). It has
768 MiB for the app and no published port.

## Decision

No Prometheus, Grafana, Alertmanager or uptime container. Monitoring is part of the app's Operations module
(`src/IPAHub.Host/Operations`, `src/IPAHub.Infrastructure/Operations`; docs/operations.md, "Monitoring"):

- **Health evaluation** (`HealthMonitor`, run every `Health:IntervalSeconds` by the scheduler) opens and resolves
  incidents with hysteresis: `source_failing`, `publication_stale`, `disk_usage`, `dead_jobs`, `backup_stale`.
  Incidents are stored in MySQL and shown in the admin UI.
- **Alerts** go to Telegram or Discord through the database outbox. **Database outage alerts**
  (`DatabaseOutageService`) do not depend on the database: they use their own probe, in-memory state and direct
  delivery.
- **Metrics** are collected in-process with OpenTelemetry and exposed as Prometheus text on `/metrics`. It is off by
  default (`Metrics:Enabled`); when on, only loopback and `Metrics:AllowedNetworks` may read it. An external scraper is
  optional.
- **Liveness**: the image's `HEALTHCHECK` on `/health/live`, and the `sideload-heal` cron job, which restarts an
  unhealthy `sideload-app` container (deploy/setup.sh).

## Consequences

- No extra memory, image to patch, or port to protect on the shared server.
- The monitor shares the app's fate. If the app process is down, or stuck in a restart loop, nothing inside it can
  alert. In that case the signals are `/health/ready` from outside, the heal log and the deploy job's checks. An
  external uptime check of `https://sideload.wacns.com/health/ready` (for example a free uptime service or a Cloudflare
  health check) is the recommended complement. This repository does not configure one.
- There are no long-term metric dashboards unless someone scrapes `/metrics`. Incident history and `BackupHistory`
  live in MySQL.
- A separate monitoring service can be added later without changing the app: it would scrape `/metrics` and probe
  the health endpoints.
