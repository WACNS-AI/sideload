# Sideload

**Sideload by WACNS** ([https://sideload.wacns.com](https://sideload.wacns.com), repository `WACNS-AI/sideload`)
collects the **metadata** that iOS app repositories publish (AltStore, SideStore, ESign, Scarlet and similar source
JSON), merges it into one catalog with provenance and version history, and publishes installer-specific static
repository files plus a REST API ([documentation](https://sideload.wacns.com/api-docs)) and a website. A source can also be **unlisted**: reviewed and held to the same rights
rule, but never shown on the site, in the API or in the public files, and exported only through a secret per-source
feed address (`/private/<token>/<installer>.json`) that the operator gives out
([docs/design/unlisted-sources.md](docs/design/unlisted-sources.md)).

The code keeps its internal project names (`IPAHub.slnx`, `src/IPAHub.*`, the MySQL database and user `ipahub`); only
what people see is called Sideload.

## What Sideload is not

- **It does not host, mirror, cache or proxy IPA files**, with one exception: files uploaded to a Telegram channel an
  administrator approved are kept in a private Telegram channel and streamed, or copied to Cloudflare R2
  ([ADR 0016](docs/adr/0016-telegram-channels.md)). Every other download link
  points to the original upstream URL that the source published. The server itself stores no IPA files.
- **It does not grant redistribution rights.** An app being reachable upstream does not make it eligible here. Only
  sources an administrator has approved, with rights state `Permitted`, are published, and only listed ones on the
  public surfaces; an unlisted source passes the same rule before its private feed exports anything.
- **It does not bypass anything:** no licence checks, logins, paywalls or download restrictions are worked around.
- **It does not vouch for apps.** "Verified" means publisher-verified provenance under documented criteria, not a
  safety or malware-free claim. Installer and device compatibility is **not tested** yet
  ([ADR 0007](docs/adr/0007-installer-compatibility-untested.md)).
- **It does not invent data.** Unknown sizes, dates, categories, licences and modification types stay unknown.

## Rights policy (summary)

New sources start in quarantine and are reviewed before anything from them is published. Each source carries a
rights state (`Unknown`, `Permitted`, `Restricted`, `Revoked`); only `Permitted` sources from approved,
non-quarantined, non-blocked, listed sources reach public output (`src/IPAHub.Domain/PublicationPolicy.cs`). Unlisted
sources that meet the same rule export only through their private feed address, never publicly. Takedown
requests are handled through the report flow and override every grace period and rollback. The full policy, the
privacy notice and the takedown procedure are in [docs/privacy-and-rights.md](docs/privacy-and-rights.md).

## Architecture

One process (ASP.NET Core on .NET 10) runs the API, the website, the background workers and the publisher, against
its own MySQL 8.0. A Cloudflare tunnel carries all web traffic; no port is published on the server.

```mermaid
flowchart LR
  U[Approved upstream sources] -->|HTTPS via SafeFetcher| W
  subgraph server [Oracle VM, compose project sideload in /opt/sideload]
    subgraph app [sideload-app container: IPAHub.Host]
      W[Scheduler + job workers<br/>fetch, normalize, publish] --> DB
      A[REST API /api/v1<br/>admin API, website] --> DB
      W --> P[Publication generations<br/>/data/publications]
      A --> P
    end
    DB[(MySQL 8.0<br/>db container)]
    CF[cloudflared] -->|http://app:8080| A
  end
  C[Installers, browsers] -->|HTTPS| CFE[Cloudflare edge] --> CF
  C -. IPA download, directly from upstream .-> U
```

Layout and dependency rules are in [AGENTS.md](AGENTS.md); the design is [docs/spec.md](docs/spec.md); decisions are
in [docs/adr/](docs/adr/).

## Local quick start

Needs the .NET 10 SDK (see `global.json`) and a MySQL 8.0 server.

```bash
# 1. A local MySQL 8.0 (Docker shown; any MySQL 8.0 works)
docker run -d --name sideload-mysql -p 127.0.0.1:3306:3306 \
  -e MYSQL_ROOT_PASSWORD=dev-root -e MYSQL_DATABASE=ipahub -e MYSQL_USER=ipahub -e MYSQL_PASSWORD=ipahub-dev \
  mysql:8.0.44 --character-set-server=utf8mb4 --collation-server=utf8mb4_0900_ai_ci

# 2. Run the host (Development settings point at that database: src/IPAHub.Host/appsettings.Development.json).
#    Migrations run on start. Admin__InitialPassword creates the owner account on first start.
cd src/IPAHub.Host
ASPNETCORE_ENVIRONMENT=Development Admin__InitialPassword='choose-a-local-password' dotnet run
# -> http://localhost:5000 or the URL dotnet prints; /health/ready, /api/openapi/v1.json

# 3. Build and test (MySQL tests are skipped unless IPAHUB_TEST_MYSQL is set)
cd ../..
IPAHUB_TEST_MYSQL='Server=127.0.0.1;Port=3306;User ID=root;Password=dev-root;' bash scripts/check.sh
```

### End-to-end browser tests

`tests/IPAHub.EndToEnd` drives headless Chromium (Microsoft.Playwright + xUnit, axe-core via Deque.AxeCore.Playwright)
against a running site. The tests are **skipped unless `SIDELOAD_E2E_BASE_URL` is set**, so `dotnet test IPAHub.slnx`
and CI are unchanged. They are read-only: a route guard aborts (and fails the test on) any request that is not GET or
HEAD, so no form is submitted. Nobody signs in on a live site; the one sign-in is the local admin test below. Tests
run one at a time.

| Variable | Effect |
|---|---|
| `SIDELOAD_E2E_BASE_URL` | The site under test (`http://localhost:5000`, `https://sideload.wacns.com`). Unset: every test is skipped. |
| `SIDELOAD_E2E_ADMIN_PASSWORD` | Only with a base URL on localhost: the password of a test admin account, for the phone-layout test of the admin dialogs. It signs in (the only request that is not GET or HEAD) and submits no dialog. Unset: that test is skipped. |
| `SIDELOAD_E2E_ADMIN_USER` | The user name of that account. Default `owner`. |

What runs where:

- **Any site, live data**: every public clean URL (HTTP 200, a title and one `<main>`, no console or page errors, no
  failed same-origin requests, no CSP violations, no serious/critical axe violations, a keyboard-usable skip link), the
  404 page, the theme toggle and its persistence, that the numbers and empty states shown match what the API returned,
  the Sources filters, history and pagination, the builder's deep links and `/custom` URLs, `/repo.json` and every
  published repository, the "Add to installer" block, an app listed by several sources, and the signed-out admin
  sign-in page. A test that needs data the site does not have (two sources, an app listed by two sources) reports
  itself as skipped with that reason.
- **Any site, stubbed data**: tests named `…_with_stubbed_…` answer chosen `GET /api/v1` paths with fixture data in the
  browser (long unbroken names, a 4000-character description, 300-character URLs, loading and error states, a refused
  clipboard). They check layout at phone widths and states the live data cannot be made to show. Nothing is written
  to the site.
- **Local server only** (`SIDELOAD_E2E_BASE_URL` on localhost): the phone layout of dialogs (`PhoneLayoutTests`). They
  need at least one published app on the dev server.

`/custom` feeds allow 30 requests a minute per network (`custom-repo`), and every "Add to installer" block checks its
feed once. The suite therefore answers `GET` and `HEAD` of `/custom/**` with a stub, except in the few tests that
assert a real feed answer; those draw from a budget of 19 real requests for the whole run (`FeedBudget`). Do not
browse the same site's builder from the same network while the suite runs, and wait a minute between two full runs
against one site, or a real feed check can be answered with 429.

Every browser context asks for `prefers-reduced-motion: reduce`. The site then still runs a `.01ms` transition on
every property (`shared/css/tokens.css`), so a style read in the same task as the change returns the old value: read
it after `PageSession.StyleSettlesAsync`.

```bash
dotnet build tests/IPAHub.EndToEnd
pwsh tests/IPAHub.EndToEnd/bin/Debug/net10.0/playwright.ps1 install chromium   # once per Playwright version
SIDELOAD_E2E_BASE_URL=http://localhost:5000 dotnet test tests/IPAHub.EndToEnd --no-build
SIDELOAD_E2E_BASE_URL=http://localhost:5000 SIDELOAD_E2E_ADMIN_PASSWORD='the-local-owner-password' \
  dotnet test tests/IPAHub.EndToEnd --no-build                                    # local, with the admin dialogs
SIDELOAD_E2E_BASE_URL=https://sideload.wacns.com dotnet test tests/IPAHub.EndToEnd --no-build   # live, read-only
```

CLI modes of the host (`src/IPAHub.Host/Program.cs`):

- `--migrate` applies migrations and exits (the deploy's backup-gated `migrate` one-off).
- `--healthcheck` probes `/health/live` (the Docker `HEALTHCHECK`).
- `--unlock-user <name>` clears the sign-in lockout of one account (every client network and the account-wide
  counters), writes the audit entry `user.unlock` and exits: 0 unlocked, 1 no such user, 2 name missing. It is the way
  back in when every administrator is locked out; on the server
  `docker compose -p sideload ... run --rm --no-deps migrate --unlock-user owner` ([docs/runbooks.md](docs/runbooks.md),
  "Locked out of the admin UI").

## Configuration

Every key can be set in `appsettings*.json` or as an environment variable with `__` for `:`
(e.g. `Database__ConnectionString`). Production values come from `deploy/compose.yml` and the server's `.env`
([docs/deploy.md](docs/deploy.md)). Defaults below are those in `src/IPAHub.Host/appsettings.json` or, where that file
is silent, the Options class.

| Key | Default | Meaning | Defined in |
|---|---|---|---|
| `Database:ConnectionString` | empty (Development: local `ipahub` DB) | MySQL connection string. Production adds `Maximum Pool Size=40` (server `max_connections=60`). | `DatabaseOptions` (`src/IPAHub.Infrastructure/Persistence/Db.cs`) |
| `Database:CommandTimeoutSeconds` | 60 | Dapper command timeout. | `DatabaseOptions` |
| `Database:MigrateOnStart` | true | Apply migrations at start-up (the deploy also runs `--migrate` first, after a backup). | `src/IPAHub.Host/Program.cs` |
| `Storage:Root` | `data` (production `/data`) | Root of publications and source snapshots; one filesystem so renames are atomic. | `StorageOptions` (`src/IPAHub.Infrastructure/Storage/FilePublicationStore.cs`) |
| `Storage:SnapshotsPerSource` | 5 | Raw upstream snapshots kept per source. | `StorageOptions` |
| `Storage:MaxPublicationBytes` | 2147483648 (2 GiB) | Upper bound on the bytes all sealed publication generations take together; pruning deletes the oldest beyond it, never the current one. 0 or less: no bound. | `StorageOptions` |
| `Storage:RollbackAnchorHours` | 24 | Pruning also keeps every recent generation and the first generation of each UTC hour for this many hours, as rollback points. 0: neither. | `StorageOptions` |
| `Fetcher:UserAgent` | `Sideload/1.0 (+https://sideload.wacns.com; metadata aggregator)` | Outbound User-Agent. | `FetcherOptions` (`src/IPAHub.Infrastructure/Http/SafeFetcher.cs`) |
| `Fetcher:GlobalConcurrency` | 4 | Concurrent upstream requests overall. | `FetcherOptions` |
| `Fetcher:PerHostConcurrency` | 2 | Concurrent requests per upstream host. | `FetcherOptions` |
| `Fetcher:MaxRedirects` | 5 | Redirect hops, each re-validated. | `FetcherOptions` |
| `Fetcher:AllowHttp` | false | Allow plain-HTTP upstreams. | `FetcherOptions` |
| `Fetcher:AllowPrivateHosts` | `[]` | Test-only: hosts allowed to resolve to non-public addresses. Never set in production. | `FetcherOptions` |
| `Fetcher:QueueTimeoutSeconds` | 120 | How long a request waits for a free global/per-host slot before giving up locally (never counted against the upstream's health). | `FetcherOptions` |
| `Ingestion:MaxResponseBytes` | 20971520 (20 MiB) | Compressed response cap. | `IngestionOptions` (`src/IPAHub.Application/Ingestion/IngestionService.cs`) |
| `Ingestion:MaxDecompressedBytes` | 104857600 (100 MiB) | Decompressed cap. | `IngestionOptions` |
| `Ingestion:MaxJsonDepth` | 64 | JSON nesting limit. | `IngestionOptions` |
| `Ingestion:FetchDeadlineSeconds` | 60 | Deadline per fetch. | `IngestionOptions` |
| `Ingestion:MaxEntriesPerSource` | 20000 | Entries read from one source document. | `IngestionOptions` |
| `Ingestion:MinRetainedShare` | 0.2 | A parse keeping fewer than this share of the previous entry count is not applied. | `IngestionOptions` |
| `Ingestion:ShrinkAutoAcceptObservations` | 3 | Such a suspicious shrink is accepted automatically once the same document (by content hash) was seen this many times in a row; 0 disables (an administrator can still accept it). | `IngestionOptions` |
| `Ingestion:ShrinkAutoAcceptHours` | 24 | The repeated sightings of that document must span at least this many hours before it is accepted. | `IngestionOptions` |
| `Ingestion:DegradedAfterFailures` | 2 | Consecutive failures before a source is Degraded. | `IngestionOptions` |
| `Ingestion:OfflineAfterFailures` | 6 | Consecutive failures before a source is Offline. | `IngestionOptions` |
| `Catalog:AbsentGraceDays` | 7 | Days a listing stays published after its source stopped listing it. | `CatalogOptions` (`src/IPAHub.Infrastructure/Persistence/CatalogReader.cs`) |
| `Catalog:MaxVersionsPerListing` | 25 | Versions per listing in exports. | `CatalogOptions` |
| `Catalog:OfflineFreshnessDays` | 30 | Days the listings of an Offline source stay published after its last successful fetch; Active and Degraded sources are not affected. | `CatalogOptions` |
| `Publication:RepositoryName` | `Sideload` | Name in the exported repositories. | `PublicationOptions` (`src/IPAHub.Application/Publication/PublicationService.cs`) |
| `Publication:RepositoryIdentifier` | `com.wacns.sideload` | Identifier in the exported repositories (installers key a repository by it: do not change it once published). | `PublicationOptions` |
| `Publication:BaseUrl` | `http://localhost:8080` (production: `PUBLIC_BASE_URL`, required) | Public base URL of the exports. | `PublicationOptions` |
| `Publication:IconUrl` | null (not in `appsettings.json`) | Repository icon URL. When unset the feeds use the Sideload logo, `{BaseUrl}/img/logo-512.png`, and a private feed uses the icon of its first listing that has one. SideStore and Feather use it for apps without an icon; when unset those apps get `{BaseUrl}/img/app-placeholder.png`. | `PublicationOptions` |
| `Publication:Description` | `Sideload by WACNS: an aggregated iOS app repository. Listings link to their original, authorized upstream downloads.` | Repository description. | `PublicationOptions` |
| `Publication:Website` | null (not in `appsettings.json`) | Repository website. | `PublicationOptions` |
| `Publication:KeepGenerations` | 10 | Sealed publication generations kept for rollback. | `PublicationOptions` |
| `Publication:CoalesceSeconds` | 60 | Wait after the catalog turns dirty before publishing. | `PublicationOptions` |
| `Publication:MaxDelaySeconds` | 600 | Publish at least this often while dirty. | `PublicationOptions` |
| `Publication:PreviousGenerationGraceSeconds` | 300 | How long after a switch `/g/{generation}/...` keeps serving the generation that was replaced (unless a takedown came after it was built), so a client that read the previous `manifest.json` can finish; also the `max-age` of `/g/` files. Not positive: 300. | `VersionedGenerationPolicy` (`src/IPAHub.Infrastructure/Storage/VersionedGenerations.cs`), read in `src/IPAHub.Host/Publication/PublicationEndpoints.cs` |
| `ReadModels:CacheSeconds` | 300 | How long a whole-catalog answer (statistics, category and tag counts, the first `/updates` page, the first page of an app list without filters other than a category) is reused while the catalog revision is unchanged; 0 disables the cache. | `ReadModelOptions` (`src/IPAHub.Infrastructure/ReadModels/ReadModelCache.cs`) |
| `ReadModels:CacheMaxEntries` | 512 | Entries kept in that cache at most. | `ReadModelOptions` |
| `ReadModels:ProjectionMaxStaleSeconds` | 3600 | A lagging app-ordering projection is served while it refreshes in the background, as long as its last refresh is at most this old; older, a request waits. 0: always wait. | `ReadModelOptions` |
| `ReadModels:ProjectionMinRefreshIntervalSeconds` | 60 | Minimum time between background refreshes of the projection. | `ReadModelOptions` |
| `ReadModels:ProjectionMaxAgeSeconds` | 600 | Refresh the projection at least this often, even without a catalog change. | `ReadModelOptions` |
| `ReadModels:ProjectionBatchSize` | 5000 | Applications per projection refresh batch. | `ReadModelOptions` |
| `ReadModels:SourceCountsMaxStaleSeconds` | 600 | The per-source app counts and categories behind `/sources` are one aggregate over every published listing. Once computed they are served for at most this long while a newer computation runs, so source pages do not wait for it after a catalog change; older, a request waits. 0: always wait. | `ReadModelOptions` |
| `CustomRepos:CacheSizeLimitBytes` | 67108864 (64 MiB) | Upper bound of the `/custom/*` output cache; a larger output is served but not cached. | `CustomRepoOptions` (`src/IPAHub.Application/Publication/Custom/CustomExportService.cs`) |
| `CustomRepos:CacheSeconds` | 300 | How long one built custom repository is reused within a generation (also its client `max-age`). | `CustomRepoOptions` |
| `CustomRepos:MaxConcurrentBuilds` | 2 | Custom repository builds at once on a cache miss. | `CustomRepoOptions` |
| `Worker:Enabled` | true | Background processing on/off. | `WorkerOptions` (`src/IPAHub.Host/Workers/JobWorker.cs`) |
| `Worker:Concurrency` | 4 | Jobs run at once. | `WorkerOptions` |
| `Worker:LeaseSeconds` | 300 | Job lease length. | `WorkerOptions` |
| `Worker:PollMilliseconds` | 2000 | Queue poll interval. | `WorkerOptions` |
| `Worker:OutcomeRetryMilliseconds` | 500 | First delay before retrying to record a job's outcome after a database error; doubles per retry. | `WorkerOptions` |
| `Worker:WorkerId` | `<machine>-<pid>` (not in `appsettings.json`) | Lease owner name. | `WorkerOptions` |
| `Discovery:AutoApproveHosts` | `[]` | Hosts whose validated candidates become sources without review (still with rights `Unknown`, so nothing is published before a human states the rights). | `DiscoveryOptions` (`src/IPAHub.Infrastructure/Operations/OperationsOptions.cs`) |
| `Discovery:MaxCandidatesPerRun` | 200 | New candidates recorded per discovery run. | `DiscoveryOptions` |
| `Discovery:IntervalHours` | 6 | How often active sources are re-read for links to other sources. | `DiscoveryOptions` |
| `Discovery:ValidationAttempts` | 3 | Attempts for transient failures before a candidate is rejected. | `DiscoveryOptions` |
| `DownloadChecks:Enabled` | true | Download link availability checks on/off (an owner setting in the admin UI overrides it). | `DownloadCheckOptions` |
| `DownloadChecks:MaxPerHour` | 600 | Probe budget per rolling hour (overridable in the admin UI). | `DownloadCheckOptions` |
| `DownloadChecks:BatchSize` | 200 | Links per check job. | `DownloadCheckOptions` |
| `DownloadChecks:ProbeDeadlineSeconds` | 20 | Deadline per probe. | `DownloadCheckOptions` |
| `DownloadChecks:ProbeConcurrency` | 4 | Probes in flight per batch (the fetcher limits still apply). | `DownloadCheckOptions` |
| `Retention:FetchHistoryDays` | 90 | Age after which fetch history is pruned. | `RetentionOptions` |
| `Retention:FetchHistoryKeepPerSource` | 50 | Fetch history rows kept per source regardless of age. | `RetentionOptions` |
| `Retention:JobExecutionDays` | 30 | Job execution history kept. | `RetentionOptions` |
| `Retention:FinishedJobDays` | 7 | Succeeded and cancelled jobs kept. | `RetentionOptions` |
| `Retention:DownloadCheckDays` | 30 | Download check history kept. | `RetentionOptions` |
| `Retention:NotificationDays` | 30 | Sent and failed notification outbox rows kept. | `RetentionOptions` |
| `Retention:BatchSize` | 5000 | Rows per `DELETE` statement. Audit logs are never pruned. | `RetentionOptions` |
| `Health:IntervalSeconds` | 60 | Seconds between health evaluations. | `HealthOptions` |
| `Health:SourceFailureThreshold` | 6 | Consecutive source failures that open an incident. | `HealthOptions` |
| `Health:PublicationStaleHours` | 2 | Publication age that opens an incident. | `HealthOptions` |
| `Health:BackupMaxAgeHours` | 36 | Backup age that opens an incident. | `HealthOptions` |
| `Health:OpenAfterEvaluations` | 2 | Consecutive evaluations that must see a condition before its incident opens. | `HealthOptions` |
| `Health:ResolveAfterEvaluations` | 3 | Consecutive evaluations that must not see it before the incident resolves. | `HealthOptions` |
| `Health:DatabaseAlerts:Enabled` | true | Database outage alerts, sent without the database: probed with `SELECT 1`, state in memory, messages straight to the channels. | `DatabaseAlertOptions` (`src/IPAHub.Infrastructure/Operations/OperationsOptions.cs`) |
| `Health:DatabaseAlerts:ProbeSeconds` | 30 | Seconds between database probes. | `DatabaseAlertOptions` |
| `Health:DatabaseAlerts:ProbeTimeoutSeconds` | 10 | Deadline of one probe (connect and query). | `DatabaseAlertOptions` |
| `Health:DatabaseAlerts:FailuresToAlert` | 3 | Consecutive failed probes before the outage is declared (90 s with the defaults). | `DatabaseAlertOptions` |
| `Health:DatabaseAlerts:SuccessesToRecover` | 2 | Consecutive successful probes before the outage is over. | `DatabaseAlertOptions` |
| `Health:DatabaseAlerts:ReminderMinutes` | 360 | While the outage lasts, at most one reminder per channel this often. | `DatabaseAlertOptions` |
| `Health:DatabaseAlerts:MinMessageIntervalSeconds` | 300 | At most one message per channel within this window, whatever happens (flapping coalesces); a failed delivery is retried after it. | `DatabaseAlertOptions` |
| `Health:DatabaseAlerts:UseDatabaseChannels` | true | Also notify the enabled admin-UI channels subscribed to incident events, from a copy cached while the database was up. | `DatabaseAlertOptions` |
| `Health:DatabaseAlerts:ChannelRefreshMinutes` | 5 | Minutes between refreshes of that cached channel list. | `DatabaseAlertOptions` |
| `Health:DatabaseAlerts:Channels` | `[]` | Channels from configuration: `{ "Kind": "Telegram" or "Discord", "SecretRef": "Notifications:...", "Target": chat id }`. `SecretRef` names the configuration key holding the bot token or webhook URL (under `Notifications:SecretRefPrefix`), never the secret itself; in the environment e.g. `Health__DatabaseAlerts__Channels__0__Kind`. | `DatabaseAlertOptions` |
| `Notifications:MaxAttempts` | 8 | Delivery attempts per notification. | `NotificationOptions` |
| `Notifications:BatchSize` | 50 | Outbox rows per delivery run. | `NotificationOptions` |
| `Notifications:TimeoutSeconds` | 15 | Timeout per Telegram/Discord request. | `NotificationOptions` |
| `Notifications:SecretRefPrefix` | `Notifications:` | A channel's secret reference must name a key under this prefix (e.g. `Notifications:TelegramBotToken`, set as `Notifications__TelegramBotToken` in the environment; `deploy/compose.yml` passes `Notifications__TelegramBotToken` and `Notifications__DiscordWebhookUrl` from the optional `.env` values `TELEGRAM_BOT_TOKEN` and `DISCORD_WEBHOOK_URL`); secrets are never stored in the database or in `appsettings.json`. | `NotificationOptions` |
| `Metrics:Enabled` | false | Serve Prometheus text on `/metrics`. | `MetricsOptions` |
| `Metrics:AllowedNetworks` | `[]` | CIDRs allowed to scrape `/metrics` besides loopback. | `MetricsOptions` |
| `Security:RevalidateSeconds` | 60 | How often a cookie session is re-checked against the user's security stamp, disabled flag and roles. | `SecurityOptions` (`src/IPAHub.Host/Security/SecurityOptions.cs`) |
| `Security:ApiKeyTouchSeconds` | 300 | Minimum time between `LastUsedAt` writes for one API key. | `SecurityOptions` |
| `Security:MaxSessionHours` | 24 | Absolute lifetime of a cookie session from sign-in, however actively it is used (sliding renewal never extends past it; the idle expiry is 8 hours); 0 or less: no absolute limit. | `SecurityOptions` |
| `Security:TotpIssuer` | `Sideload by WACNS` | Issuer shown in authenticator apps. | `SecurityOptions` |
| `Admin:InitialPassword` | none (not in `appsettings.json`) | Owner account password used on first start (production: `ADMIN_INITIAL_PASSWORD`, at least 12 characters). The `owner` account is not forced to change it (users an owner creates or resets are); change it under Your account in the admin UI. | `AdminBootstrapOptions` (`src/IPAHub.Host/Security/SecurityOptions.cs`) |
| `Admin:SystemMetrics:ProcStatPath` | `/proc/stat` | CPU sample source for the admin overview. | `SystemMetricsOptions` (`src/IPAHub.Infrastructure/Admin/SystemMetrics.cs`) |
| `Admin:SystemMetrics:CgroupRoot` | `/sys/fs/cgroup` | cgroup v2 root for container memory figures. | `SystemMetricsOptions` |
| `Admin:SystemMetrics:CpuSampleMilliseconds` | 250 | Delay between two CPU samples when no recent sample exists. | `SystemMetricsOptions` |
| `Reports:Salt` | none (not in `appsettings.json`; random per process) | Secret mixed into the daily salt of pseudonymous reporter hashes. | `ReportOptions` (`src/IPAHub.Infrastructure/ReadModels/PublicSubmissions.cs`) |
| `RateLimits:PrivateFeedPerMinute` | 60 (not in `appsettings.json`) | Requests per minute per client network (IPv4 address, IPv6 /64) to the private feed route `/private/{token}/{installer}.json` (policy `private-feed`). | `src/IPAHub.Host/Shared/PrivateFeedRateLimiting.cs` |
| `RateLimits:PrivateFeedFailuresPerWindow` | 20 (not in `appsettings.json`) | Failed lookups (404 answers) of the private feed route per client network and window; once used up, that network gets 429 for every request to the route until the window ends. | `src/IPAHub.Host/Shared/PrivateFeedRateLimiting.cs` |
| `RateLimits:PrivateFeedFailureWindowMinutes` | 10 (not in `appsettings.json`) | Length of that failed-lookup window in minutes. | `src/IPAHub.Host/Shared/PrivateFeedRateLimiting.cs` |
| `ForwardedHeaders:KnownNetworks` | `[]` | CIDRs trusted for `X-Forwarded-For/Proto`. Production: the compose network (`ForwardedHeaders__KnownNetworks__0: ${SIDELOAD_SUBNET:-172.31.250.0/24}` in `deploy/compose.yml`), so cloudflared's `X-Forwarded-Proto: https` marks requests as HTTPS (Secure cookies, HSTS). | `src/IPAHub.Host/HostSetup.cs` |
| `Serilog:MinimumLevel:*` | Information; ASP.NET Core and HttpClient at Warning | Log levels (compact JSON to stdout). | `src/IPAHub.Host/appsettings.json` |
| `AllowedHosts` | `*` | ASP.NET Core host filtering. | `src/IPAHub.Host/appsettings.json` |
| `ASPNETCORE_HTTP_PORTS` (env) | 8080 in the image | Kestrel port; `--healthcheck` probes the first one. | `Dockerfile`, `HostSetup.cs` |
| `APP_COMMIT` (env) | build argument `GIT_SHA`; null when unset | Commit the image was built from, reported as `commit` by `/health/ready` and `/api/v1/status`. | `Dockerfile`, `src/IPAHub.Host/Health/HealthEndpoints.cs` |

`src/IPAHub.Host/appsettings.json` lists every key above with the code's default, except secrets and the values marked
"not in `appsettings.json`"; `tests/IPAHub.IntegrationTests/Host/AppSettingsTests.cs` keeps the file, the Options
classes and this table in step.

## Deployment, operations and policies

- [docs/deploy.md](docs/deploy.md): Sideload on the shared server (`/opt/sideload`, compose project `sideload`), one-time setup (Cloudflare tunnel, GitHub secrets and variables), first deploy,
  verification, rollback.
- [docs/runbooks.md](docs/runbooks.md): upstream outage, bad export, bad deploy, database restore, disk pressure,
  VM loss, compromised source, locked out of the admin UI, credential leak, a private feed address leaked, emergency
  takedown.
- [docs/operations.md](docs/operations.md): memory and disk budget, backups, monitoring, capacity (not benchmarked).
- [docs/security.md](docs/security.md): threat model and where each control lives.
- [docs/privacy-and-rights.md](docs/privacy-and-rights.md): privacy notice, rights policy, takedowns.
- [docs/api-contract.md](docs/api-contract.md): routes and DTOs.
- [docs/design/unlisted-sources.md](docs/design/unlisted-sources.md): unlisted sources and their private feed addresses.

CI: `.github/workflows/ci.yml` (build, tests with MySQL, vulnerable packages, arm64 image build) and
`.github/workflows/deploy.yml` (test, build and push `ghcr.io/wacns-ai/sideload:sha-<12>`, deploy to `/opt/sideload` on
the server as the compose project `sideload`).
