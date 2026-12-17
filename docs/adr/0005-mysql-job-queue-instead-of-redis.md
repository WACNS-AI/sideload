# ADR 0005: MySQL job queue instead of Redis

- Status: accepted
- Date: 2026-12-17

## Context

Background work (fetches, publications, checks) needs durable scheduling, leases that survive crashes, retries and
idempotency. Redis or a broker would add a container, memory and another backup/HA concern on a shared free VM. The
spec defers Redis "until after measurement" (§2).

## Decision

Jobs live in MySQL (`ScheduledJobs`, `JobExecutions` in `database/migrations/0001_initial.sql`), handled by
`src/IPAHub.Infrastructure/Persistence/JobQueue.cs`: claims with `SELECT ... FOR UPDATE SKIP LOCKED`, a lease
(`Worker:LeaseSeconds`), attempts and a unique idempotency key. Execution is at-least-once; handlers are idempotent.
`SchedulerService` and `JobWorker` (`src/IPAHub.Host/Workers/`) poll every `Worker:PollMilliseconds`.

## Consequences

- One stateful component to back up and restore; jobs are part of the consistent nightly dump.
- Polling adds a little database load and up to one poll interval of latency; fine at the planned scale.
- Expired leases are recovered after a crash; exactly-once is not claimed.
- If queue throughput ever becomes the bottleneck (measured), move dispatch to a broker behind the same port.
