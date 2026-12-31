# ADR 0001: One process, modular monolith

- Status: accepted
- Date: 2026-12-17

## Context

Spec §2 recommends a modular monolith and allows the API, worker and publisher to "initially run in one process if
resources demand it". The target is a shared Always Free VM (2 arm64 OCPU, 12 GB RAM) that already runs two other
projects, with about 3 GB in use. Each .NET process carries its own runtime, GC heap and connection pool.

## Decision

One ASP.NET Core process (`src/IPAHub.Host`) hosts the REST API, the admin API, the static website, the scheduler,
the job workers and the publisher. Features are separated by project (`Domain`, `Application`, `Infrastructure`,
`Host`) and by host module (`src/IPAHub.Host/Modules/HostModules.cs`: Security, PublicApi, Admin, Operations, Web),
with ports in `src/IPAHub.Application/Ports/Ports.cs`. Background work can be switched off per process with
`Worker:Enabled=false`, so an API-only replica is a configuration change, not a code change.

## Consequences

- One container (`sideload-app`, 768 MiB limit, raised to 3 GiB on 2026-12-30) instead of three; one deploy unit; shared contracts without a network hop.
- A crash or memory leak in background work takes the API down too. Mitigations: bounded concurrency
  (`Worker:Concurrency`, `Fetcher:*`), leases so a restart loses no work (`JobQueue`), the image health check and the
  `sideload-heal` cron restart.
- Splitting later: run a second container from the same image with `Worker:Enabled=false` (API) and another with the
  API not exposed (worker). Measure first.
