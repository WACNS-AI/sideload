# ADR 0010: No Polly or HTTP resilience pipeline; retries belong to the jobs

- Status: accepted
- Date: 2026-12-18

## Context

Spec §4 lists ".NET resilience/Polly". Failed upstream fetches must back off with jitter and honour `Retry-After`
(spec §6). They must also be recorded per source, so that the source's health (Active, Degraded, Offline) reflects real
upstream behaviour. Outbound notifications must survive restarts and database outages.

## Decision

No Polly policy and no `Microsoft.Extensions.Http.Resilience` pipeline is attached to any HTTP client. Each failure is
handled once, by the layer that owns its state:

- **Upstream fetches**: one attempt per job. `SafeFetcher` reports the outcome, including `Retry-After` and exhausted
  rate-limit quotas. `PollingPolicy.NextDelay` (`src/IPAHub.Domain/PollingPolicy.cs`) schedules the next fetch with
  exponential backoff and jitter, and the longer of the two wins (a `Retry-After` is capped at 24 h). Failures count
  towards the source's health.
- **Jobs**: the MySQL job queue ([ADR 0005](0005-mysql-job-queue-instead-of-redis.md)) has attempts, leases and
  idempotency keys. A crashed or timed-out job is picked up again.
- **Notifications**: the database outbox (`NotificationDelivery.cs`) retries with exponential backoff and a maximum
  number of attempts, and honours `Retry-After`. Database outage alerts have their own probe and send directly
  (`DatabaseOutageService`).

`src/IPAHub.Infrastructure/IPAHub.Infrastructure.csproj` still references `Microsoft.Extensions.Http.Resilience`, but no
code uses it (no `AddResilienceHandler`, no `ResiliencePipeline`). It should be removed with the next dependency change
to that project.

## Consequences

- No hidden retries: a request to an upstream is made exactly when the scheduler decides, so per-host rate limits and
  `Retry-After` are respected, and a struggling upstream is not hit by in-process retry storms.
- Retry state survives restarts because it lives in MySQL, not in memory.
- A transient failure costs a whole polling interval (at least the backoff floor) instead of a quick in-process retry.
  That is acceptable for metadata refreshed every few minutes to hours.
- No circuit breaker object exists. The source's health state and backoff play that role per source.
