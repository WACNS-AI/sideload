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
| `Publication:IconUrl` | null | Repository icon URL. | `PublicationOptions` |
| `Publication:Description` | built-in sentence | Repository description. | `PublicationOptions` |
| `Publication:Website` | null | Repository website. | `PublicationOptions` |
| `Publication:KeepGenerations` | 10 | Sealed publication generations kept for rollback. | `PublicationOptions` |
| `Publication:CoalesceSeconds` | 60 | Wait after the catalog turns dirty before publishing. | `PublicationOptions` |
| `Publication:MaxDelaySeconds` | 600 | Publish at least this often while dirty. | `PublicationOptions` |
| `Worker:Enabled` | true | Background processing on/off. | `WorkerOptions` (`src/IPAHub.Host/Workers/JobWorker.cs`) |
| `Worker:Concurrency` | 4 | Jobs run at once. | `WorkerOptions` |
| `Worker:LeaseSeconds` | 300 | Job lease length. | `WorkerOptions` |
| `Worker:PollMilliseconds` | 2000 | Queue poll interval. | `WorkerOptions` |
| `Worker:WorkerId` | `<machine>-<pid>` | Lease owner name. | `WorkerOptions` |
| `ForwardedHeaders:KnownNetworks` | none | CIDRs trusted for `X-Forwarded-For/Proto` (production: the compose network, `172.31.250.0/24` by default). | `src/IPAHub.Host/HostSetup.cs` |
| `Admin:InitialPassword` | none | Owner account password used on first start (production: `ADMIN_INITIAL_PASSWORD`). Read by the Security module. | set in `deploy/compose.yml` |
| `Serilog:MinimumLevel:*` | Information; ASP.NET Core and HttpClient at Warning | Log levels (compact JSON to stdout). | `src/IPAHub.Host/appsettings.json` |
| `AllowedHosts` | `*` | ASP.NET Core host filtering. | `src/IPAHub.Host/appsettings.json` |
| `ASPNETCORE_HTTP_PORTS` (env) | 8080 in the image | Kestrel port; `--healthcheck` probes the first one. | `Dockerfile`, `HostSetup.cs` |
| `APP_COMMIT` (env) | build argument `GIT_SHA` | Commit the image was built from. | `Dockerfile` |

This table reflects the foundation code. Feature modules (security, admin, operations, web) may add keys; check
their Options classes after they merge.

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
