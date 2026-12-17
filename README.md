# IPAHub

IPAHub collects the **metadata** that iOS app repositories publish (AltStore, SideStore, ESign, Scarlet and similar
source JSON), merges it into one catalog with provenance and version history, and publishes installer-specific static
repository files plus a REST API and a website.

## What IPAHub is not

- **It does not host, mirror, cache or proxy IPA files.** Every download link in the catalog and in the exports points
  to the original upstream URL that the source published. The server stores metadata only (0 GB of binaries).
- **It does not grant redistribution rights.** An app being reachable upstream does not make it eligible here. Only
  sources an administrator has approved, with rights state `Permitted`, are published.
- **It does not bypass anything:** no licence checks, logins, paywalls or download restrictions are worked around.
- **It does not vouch for apps.** "Verified" means publisher-verified provenance under documented criteria, not a
  safety or malware-free claim. Installer and device compatibility is **not tested** yet
  ([ADR 0007](docs/adr/0007-installer-compatibility-untested.md)).
- **It does not invent data.** Unknown sizes, dates, categories, licences and modification types stay unknown.

## Rights policy (summary)

New sources start in quarantine and are reviewed before anything from them is published. Each source carries a
rights state (`Unknown`, `Permitted`, `Restricted`, `Revoked`); only `Permitted` sources from approved,
non-quarantined, non-blocked sources reach public output (`src/IPAHub.Domain/PublicationPolicy.cs`). Takedown
requests are handled through the report flow and override every grace period and rollback. The full policy, the
privacy notice and the takedown procedure are in [docs/privacy-and-rights.md](docs/privacy-and-rights.md).

## Architecture

One process (ASP.NET Core on .NET 10) runs the API, the website, the background workers and the publisher, against
its own MySQL 8.0. A Cloudflare tunnel carries all web traffic; no port is published on the server.

```mermaid
flowchart LR
  U[Approved upstream sources] -->|HTTPS via SafeFetcher| W
  subgraph server [Oracle VM, compose project ipahub]
    subgraph app [app container: IPAHub.Host]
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
docker run -d --name ipahub-mysql -p 127.0.0.1:3306:3306 \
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

CLI modes of the host: `--migrate` applies migrations and exits; `--healthcheck` probes `/health/live` (the Docker
`HEALTHCHECK`).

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
| `Fetcher:UserAgent` | `IPAHub/1.0 (+metadata aggregator; ...)` | Outbound User-Agent. | `FetcherOptions` (`src/IPAHub.Infrastructure/Http/SafeFetcher.cs`) |
| `Fetcher:GlobalConcurrency` | 4 | Concurrent upstream requests overall. | `FetcherOptions` |
| `Fetcher:PerHostConcurrency` | 2 | Concurrent requests per upstream host. | `FetcherOptions` |
| `Fetcher:MaxRedirects` | 5 | Redirect hops, each re-validated. | `FetcherOptions` |
| `Fetcher:AllowHttp` | false | Allow plain-HTTP upstreams. | `FetcherOptions` |
| `Fetcher:AllowPrivateHosts` | `[]` | Test-only: hosts allowed to resolve to non-public addresses. Never set in production. | `FetcherOptions` |
| `Ingestion:MaxResponseBytes` | 20971520 (20 MiB) | Compressed response cap. | `IngestionOptions` (`src/IPAHub.Application/Ingestion/IngestionService.cs`) |
| `Ingestion:MaxDecompressedBytes` | 104857600 (100 MiB) | Decompressed cap. | `IngestionOptions` |
| `Ingestion:MaxJsonDepth` | 64 | JSON nesting limit. | `IngestionOptions` |
| `Ingestion:FetchDeadlineSeconds` | 60 | Deadline per fetch. | `IngestionOptions` |
| `Ingestion:MaxEntriesPerSource` | 20000 | Entries read from one source document. | `IngestionOptions` |
| `Ingestion:MinRetainedShare` | 0.2 | A parse keeping fewer than this share of the previous entry count is not applied. | `IngestionOptions` |
| `Ingestion:DegradedAfterFailures` | 2 | Consecutive failures before a source is Degraded. | `IngestionOptions` |
| `Ingestion:OfflineAfterFailures` | 6 | Consecutive failures before a source is Offline. | `IngestionOptions` |
| `Catalog:AbsentGraceDays` | 7 | Days a listing stays published after its source stopped listing it. | `CatalogOptions` (`src/IPAHub.Infrastructure/Persistence/CatalogReader.cs`) |
| `Catalog:MaxVersionsPerListing` | 25 | Versions per listing in exports. | `CatalogOptions` |
| `Publication:RepositoryName` | `IPAHub` | Name in the exported repositories. | `PublicationOptions` (`src/IPAHub.Application/Publication/PublicationService.cs`) |
| `Publication:RepositoryIdentifier` | `com.ipahub.repo` | Identifier in the exported repositories. | `PublicationOptions` |
| `Publication:BaseUrl` | `http://localhost:8080` (production: `PUBLIC_BASE_URL`, required) | Public base URL of the exports. | `PublicationOptions` |
| `Publication:IconUrl` | null (not in `appsettings.json`) | Repository icon URL. SideStore and Feather use it for apps without an icon; when unset they use `{BaseUrl}/img/app-placeholder.png`. | `PublicationOptions` |
| `Publication:Description` | built-in sentence | Repository description. | `PublicationOptions` |
| `Publication:Website` | null (not in `appsettings.json`) | Repository website. | `PublicationOptions` |
| `Publication:KeepGenerations` | 10 | Sealed publication generations kept for rollback. | `PublicationOptions` |
| `Publication:CoalesceSeconds` | 60 | Wait after the catalog turns dirty before publishing. | `PublicationOptions` |
| `Publication:MaxDelaySeconds` | 600 | Publish at least this often while dirty. | `PublicationOptions` |
| `CustomRepos:CacheSizeLimitBytes` | 67108864 (64 MiB) | Upper bound of the `/custom/*` output cache; a larger output is served but not cached. | `CustomRepoOptions` (`src/IPAHub.Application/Publication/Custom/CustomExportService.cs`) |
| `CustomRepos:CacheSeconds` | 300 | How long one built custom repository is reused within a generation (also its client `max-age`). | `CustomRepoOptions` |
| `CustomRepos:MaxConcurrentBuilds` | 2 | Custom repository builds at once on a cache miss. | `CustomRepoOptions` |
| `Worker:Enabled` | true | Background processing on/off. | `WorkerOptions` (`src/IPAHub.Host/Workers/JobWorker.cs`) |
| `Worker:Concurrency` | 4 | Jobs run at once. | `WorkerOptions` |
| `Worker:LeaseSeconds` | 300 | Job lease length. | `WorkerOptions` |
| `Worker:PollMilliseconds` | 2000 | Queue poll interval. | `WorkerOptions` |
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
| `Notifications:MaxAttempts` | 8 | Delivery attempts per notification. | `NotificationOptions` |
| `Notifications:BatchSize` | 50 | Outbox rows per delivery run. | `NotificationOptions` |
| `Notifications:TimeoutSeconds` | 15 | Timeout per Telegram/Discord request. | `NotificationOptions` |
| `Notifications:SecretRefPrefix` | `Notifications:` | A channel's secret reference must name a key under this prefix (e.g. `Notifications__TelegramToken` in the environment); secrets are never stored in the database or in `appsettings.json`. | `NotificationOptions` |
| `Metrics:Enabled` | false | Serve Prometheus text on `/metrics`. | `MetricsOptions` |
| `Metrics:AllowedNetworks` | `[]` | CIDRs allowed to scrape `/metrics` besides loopback. | `MetricsOptions` |
| `Security:RevalidateSeconds` | 60 | How often a cookie session is re-checked against the user's security stamp, disabled flag and roles. | `SecurityOptions` (`src/IPAHub.Host/Security/SecurityOptions.cs`) |
| `Security:ApiKeyTouchSeconds` | 300 | Minimum time between `LastUsedAt` writes for one API key. | `SecurityOptions` |
| `Security:TotpIssuer` | `IPAHub` | Issuer shown in authenticator apps. | `SecurityOptions` |
| `Admin:InitialPassword` | none (not in `appsettings.json`) | Owner account password used on first start (production: `ADMIN_INITIAL_PASSWORD`, at least 12 characters). | `AdminBootstrapOptions` (`src/IPAHub.Host/Security/SecurityOptions.cs`) |
| `Admin:SystemMetrics:ProcStatPath` | `/proc/stat` | CPU sample source for the admin overview. | `SystemMetricsOptions` (`src/IPAHub.Infrastructure/Admin/SystemMetrics.cs`) |
| `Admin:SystemMetrics:CgroupRoot` | `/sys/fs/cgroup` | cgroup v2 root for container memory figures. | `SystemMetricsOptions` |
| `Admin:SystemMetrics:CpuSampleMilliseconds` | 250 | Delay between two CPU samples when no recent sample exists. | `SystemMetricsOptions` |
| `Reports:Salt` | none (not in `appsettings.json`; random per process) | Secret mixed into the daily salt of pseudonymous reporter hashes. | `ReportOptions` (`src/IPAHub.Infrastructure/ReadModels/PublicSubmissions.cs`) |
| `ForwardedHeaders:KnownNetworks` | `[]` | CIDRs trusted for `X-Forwarded-For/Proto`. Production: the compose network (`ForwardedHeaders__KnownNetworks__0`, `172.31.250.0/24` by default), so cloudflared's `X-Forwarded-Proto: https` marks requests as HTTPS (Secure cookies, HSTS). | `src/IPAHub.Host/HostSetup.cs` |
| `Serilog:MinimumLevel:*` | Information; ASP.NET Core and HttpClient at Warning | Log levels (compact JSON to stdout). | `src/IPAHub.Host/appsettings.json` |
| `AllowedHosts` | `*` | ASP.NET Core host filtering. | `src/IPAHub.Host/appsettings.json` |
| `ASPNETCORE_HTTP_PORTS` (env) | 8080 in the image | Kestrel port; `--healthcheck` probes the first one. | `Dockerfile`, `HostSetup.cs` |
| `APP_COMMIT` (env) | build argument `GIT_SHA`; null when unset | Commit the image was built from, reported as `commit` by `/health/ready` and `/api/v1/status`. | `Dockerfile`, `src/IPAHub.Host/Health/HealthEndpoints.cs` |

`src/IPAHub.Host/appsettings.json` lists every key above with the code's default, except secrets and the values marked
"not in `appsettings.json`"; `tests/IPAHub.IntegrationTests/Host/AppSettingsTests.cs` keeps the file, the Options
classes and this table in step.

## Deployment, operations and policies

- [docs/deploy.md](docs/deploy.md): one-time setup (Cloudflare tunnel, GitHub secrets and variables), first deploy,
  verification, rollback.
- [docs/runbooks.md](docs/runbooks.md): upstream outage, bad export, bad deploy, database restore, disk pressure,
  VM loss, compromised source, credential leak, emergency takedown.
- [docs/operations.md](docs/operations.md): memory and disk budget, backups, monitoring, capacity (not benchmarked).
- [docs/security.md](docs/security.md): threat model and where each control lives.
- [docs/privacy-and-rights.md](docs/privacy-and-rights.md): privacy notice, rights policy, takedowns.
- [docs/api-contract.md](docs/api-contract.md): routes and DTOs.

CI: `.github/workflows/ci.yml` (build, tests with MySQL, vulnerable packages, arm64 image build) and
`.github/workflows/deploy.yml` (test, build and push `ghcr.io/wacns-ai/ipahub:sha-<12>`, deploy to the server).
