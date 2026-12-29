# ADR 0009: SafeFetcher owns its HttpClient instead of using IHttpClientFactory

- Status: accepted
- Date: 2026-12-18
- Amended by: [ADR 0014](0014-outbound-proxies.md) (outbound proxies for chosen hosts)

## Context

Spec §4 lists `IHttpClientFactory`. Every request to an upstream source goes through `ISafeFetcher`
(`src/IPAHub.Infrastructure/Http/SafeFetcher.cs`, spec §6 and §14). The SSRF protection depends on how its sockets are
opened: SafeFetcher resolves DNS itself, refuses any non-public address (`NetworkGuard`), and connects the socket to
the address it checked. That way a DNS answer cannot change between the check and the connect (DNS rebinding). It
also follows redirects by hand and re-checks every hop, and it caps the compressed and the decompressed bytes.

## Decision

SafeFetcher is a **singleton that owns one long-lived `HttpClient`** over its own `SocketsHttpHandler`
(`AddSingleton<ISafeFetcher, SafeFetcher>` in `src/IPAHub.Infrastructure/InfrastructureServiceCollectionExtensions.cs`):

- `ConnectCallback` does the resolve-check-connect; `AllowAutoRedirect = false`; no automatic decompression; no
  cookies, proxy or credentials.
- `PooledConnectionLifetime = 5 min` gives what `IHttpClientFactory` gives against stale DNS: connections are
  recycled, so DNS changes are picked up. Because the client lives as long as the process, it cannot exhaust sockets.
- Its concurrency limits (global and per host) and the per-request deadline live in the same class.

`IHttpClientFactory` is still used where it fits. `NotificationSender` (Telegram/Discord, fixed destinations) uses a
named client with logging removed, because the secret is in the URL. The container `HEALTHCHECK` probe (`HealthProbe`
in `src/IPAHub.Host/HostSetup.cs`) creates one short-lived `HttpClient` for a single request to loopback, in a process
that then exits.

## Consequences

- The handler that enforces SSRF rules is in one place, and the tests can exercise it directly. Factory-level handler
  configuration, `DelegatingHandler`s or a global `ConfigureHttpClientDefaults` cannot weaken it.
- Factory features (named or typed clients, handler pipelines, logging scopes) are not available to upstream fetches.
  Retries are not done per request anyway ([ADR 0010](0010-no-polly-retries-in-jobs.md)).
- The outbound HTTP rule in `AGENTS.md` stays: upstream URLs only through `ISafeFetcher`, never `new HttpClient()`.
