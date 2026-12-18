# ADR 0011: No in-process Channels; work is dispatched through the MySQL job queue

- Status: accepted
- Date: 2026-12-18

## Context

Spec §4 lists "bounded Channels for in-process dispatch". The work that would flow through them is fetches,
discovery, publications, download checks, retention, quality jobs and notification delivery. All of it must survive
a restart, and it must not overload the 2-OCPU shared server or the upstream hosts.

## Decision

There is no `System.Threading.Channels` queue. Work is handed over only through the durable MySQL job queue
([ADR 0005](0005-mysql-job-queue-instead-of-redis.md)):

- `SchedulerService` and the `IScheduledTask` enqueuers write `ScheduledJobs` rows (idempotency keys collapse
  duplicates).
- `JobWorker` (`src/IPAHub.Host/Workers/JobWorker.cs`) claims due jobs with `SELECT ... FOR UPDATE SKIP LOCKED` and
  runs at most `Worker:Concurrency` (4) at a time.
- Bounding happens where the scarce resource is: `Worker:Concurrency` for jobs; `Fetcher:GlobalConcurrency` (4) and
  `Fetcher:PerHostConcurrency` (2) semaphores in `SafeFetcher` for upstream requests, with a queue timeout; the MySQL
  connection pool (`Maximum Pool Size=40`); and the container limits in `deploy/compose.yml`.

## Consequences

- A queued item is never lost to a crash or a deploy: there is no in-memory buffer to drain at shutdown.
- Back-pressure is "jobs wait in the table": a backlog shows up in the admin Jobs page and the `dead_jobs` incident,
  not as a full channel.
- Handing work over costs a database round trip and up to one poll interval (`Worker:PollMilliseconds`, 2 s) of
  latency. That is fine for background work. Request handling never waits on a job.
- If measurements ever show that in-process dispatch is needed (for example, fanning out one publication's file
  writes), a bounded `Channel` inside that job is a local change that does not affect this decision.
