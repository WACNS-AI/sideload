# IPAHub — System Design and Architecture Specification

**Version:** 1.0.0 | **Date:** 2026-12-17 | **Status:** Proposed, not implemented

## 1. Purpose and scope
Build a self-maintaining iOS repository metadata aggregator comparable in scope to zxcvbn AIO, IPARR and FastSign. Support original, open-source and authorized modified applications and games, emulators and utilities. Preserve provenance, variants and version history. Provide public or private catalogs, installer-specific exports, source discovery, administration and operational monitoring. Target zero additional monthly infrastructure cost using an existing Oracle Always Free VM and optional GitHub services. No assumption that upstream availability grants redistribution rights. Do not bypass licensing, authentication, paywalls or download restrictions.

### Requirements and status
- Confirmed: existing Oracle Always Free server; GitHub may be considered; detailed architecture and alternatives required.
- Proposed baseline: C# .NET 10, MySQL, Dapper, jQuery, Docker Compose, Nginx; direct upstream downloads; modular monolith with separate worker processes.
- Proposed targets: 150–300 initial eligible sources, 500+ eventual sources, 500,000 listing capacity, five-minute minimum polling, 99.9% availability aspiration, zero additional cost. These are not benchmarks or guarantees.
- Open: actual VM shape, OS, free disk/RAM, existing workloads, domain, public/private access, source inclusion rules, retention, installer versions, hosting permissions and current provider quotas.

## 2. Architecture alternatives and decision records
| Option | Advantages | Limitations | Decision |
|---|---|---|---|
| Oracle only | Persistent DB, continuous workers, full API | Single VM failure domain | Viable minimum |
| GitHub Actions + Pages only | No server administration, static distribution | Scheduling delays, quotas, limited persistent state, hosting policy | Alternative for small catalogs |
| Oracle + GitHub | Continuous processing plus CI and optional static backup | More deployment and synchronization complexity | Recommended |
| Oracle + CDN/object storage | Efficient static delivery and offsite backups | Quotas, cache behavior, potential charges | Optional after validation |
| Modular monolith | Simple deployment, shared contracts, low overhead | Shared failure domains | Recommended |
| Microservices | Independent scaling | Operational overhead on one VM | Defer |
| Serverless | Low idle cost | Execution, storage and scheduling limits | Optional small auxiliary tasks |

Use independently executable API, worker and publisher from a shared solution. Initially they may run in one process if resources demand it. No Kubernetes or Redis dependency; add Redis or a durable external queue only after measurement. SQLite is a viable single-writer prototype; MySQL is preferred for concurrent production access. PostgreSQL is an alternative if operationally preferred. TypeScript, Python and Rust are viable implementation alternatives, but C# is the proposed baseline. Frontend is static HTML/CSS/jQuery, no Razor Views or Entity Framework.

```mermaid
flowchart TD
 U[Approved upstream sources] --> F[Discovery and fetch workers]
 F --> V[Validation and normalization]
 V --> D[(MySQL canonical catalog)]
 D --> P[Publication worker]
 D --> A[REST API and admin]
 P --> S[Atomic static snapshots]
 S --> N[Nginx / optional CDN]
 A --> N
 S --> G[Optional GitHub mirror]
 N --> C[Installers and web clients]
 G --> C
 U -. Authorized direct IPA downloads .-> C
```

## 3. Infrastructure and capacity
Design against a conservative planning envelope of 2 ARM64 OCPUs, 12 GiB RAM and up to 200 GB aggregate block storage; historical larger 4 OCPU/24 GiB allocations may exist. These are assumptions, not verified current entitlements or available VM resources. Verify OCI console, actual shape, architecture, disk, quotas, idle reclamation policy and existing services before deployment. Never enable paid resources without approval.

| Service | Proposed RAM MiB | Role |
|---|---:|---|
| API | 768 | REST, administration |
| Worker | 1536 | Discovery, ingestion, checks |
| Publisher | 512 | Export and mirror |
| MySQL | 2048 | Canonical persistence |
| Nginx | 128 | TLS, static files, proxy |
| Monitoring | 512 | Metrics and alerts |
| Backup job | 256 | Scheduled backups |
| OS/Docker | 1024 | Host overhead |
| Total | 6784 | Approx. 6.625 GiB |

These are planning budgets, not hard limits validated by tests. Start with bounded concurrency (4 fetches globally, 1–2 per host), tune CPU and memory under load. ARM64 images must be verified. Storage budget example (GB): OS 15, images 10, DB 20, source snapshots 25, publications 10, logs 5, backups 15, temp 10, reserve 90. Scale to actual free space; enforce high-water marks at 75/85/95%, stop nonessential ingestion before exhaustion. No binary storage by default.

Bandwidth formulas (decimal units): upstream GB/day = sources × 1440 / interval_minutes × average_MB / 1000; origin TB/month = daily clients × refreshes/day × compressed_MB × 30 × (1-cache_hit_rate) / 1,000,000. Example 150 sources at 15 min and 2 MB = 28.8 GB/day uncached; 5,000 clients × 4 × 3 MB × 30 = 1.8 TB/month before CDN. Confirm provider egress and CDN policies; do not assume unlimited free service.

## 4. Technology and repository layout
.NET 10 LTS; ASP.NET Core controllers; Dapper/MySqlConnector; MySQL; System.Text.Json; IHttpClientFactory; .NET resilience/Polly; BackgroundService; bounded Channels for in-process dispatch; durable MySQL job records; Serilog; OpenTelemetry; OpenAPI; xUnit; Testcontainers; Playwright; Bootstrap 5, jQuery, Lucide; Nginx; Docker Compose; GitHub Actions/GHCR; optional Pages, Cloudflare and OCI Object Storage. Pin supported versions and image digests after compatibility review.

```text
IPAHub/
  src/
    IPAHub.Domain/           # entities and invariants
    IPAHub.Application/      # use cases and interfaces
    IPAHub.Contracts/        # API and export DTOs
    IPAHub.Infrastructure/   # HTTP, storage, security, telemetry
    IPAHub.Persistence/      # Dapper repositories and transactions
    IPAHub.Discovery/
    IPAHub.Ingestion/
    IPAHub.Normalization/
    IPAHub.Deduplication/
    IPAHub.Validation/
    IPAHub.Classification/
    IPAHub.Exporters/
    IPAHub.Publication/
    IPAHub.Monitoring/
    IPAHub.Notifications/
    IPAHub.Api/
    IPAHub.Worker/
    IPAHub.Cli/
  web/{public,admin,shared}/
  tests/{Unit,Integration,Compatibility,Security,Performance,EndToEnd}/
  database/{migrations,seeds}/
  config/{sources,schemas,environments}/
  infrastructure/{docker,nginx,monitoring,backup}/
  scripts/
  docs/
  .github/workflows/
  docker-compose.yml
  docker-compose.prod.yml
  Directory.Build.props
  Directory.Packages.props
  IPAHub.sln
  .env.example
  README.md
  LICENSE
```
Dependency direction: domain has no infrastructure dependencies; application depends on domain/contracts; infrastructure implements ports; hosts compose dependencies. Split projects only where useful; modules can initially be folders to avoid overengineering.

## 5. Source registry and discovery
Source types: AltStore-compatible JSON, ESign-style JSON, Scarlet and other documented schemas, authorized GitHub release feeds, approved directory listings and administrator submissions. Adapters must be fixture-driven; do not assume all installers share a schema. Discovery may read approved public directories and manifests, not bypass access restrictions. Candidate URLs are canonicalized without stripping signed query parameters; deduplicate aliases, record parent aggregator and original upstream, avoid aggregation cycles. Record discovery origin, first/last seen, permission evidence, schema, trust review and approval state. New sources enter quarantine until approved; automated approval only for explicitly allowlisted publishers under policy.

Lifecycle: Discovered → Validating → PendingApproval → Active → Degraded → Offline → Active on recovery; Disabled, Quarantined and Retired are administrative states. Keep last successful data subject to freshness and eligibility limits. Never infer retirement from a single failure. Separate reachability, metadata freshness, link availability and security trust.

## 6. Ingestion and scheduling
Pipeline: claim due job with lease → resolve and validate destination → conditional HTTP GET → bounded decompression and parse → adapter mapping → field validation → staging → transactional upsert → record observation → mark changed catalog dirty → publish asynchronously. A 304 updates fetch health but not content-change timestamp. A malformed response must not replace a good snapshot. Persist raw response hash, schema version, fetch timestamp, ETag and Last-Modified. Treat 429/503 Retry-After as authoritative within safe bounds; use exponential backoff with jitter for transient failures. Do not retry permanent 401/403/404 indiscriminately; classify and review. Enforce per-host limits, request deadlines and cancellation.

| Activity | Proposed schedule |
|---|---|
| Extremely active source | 5 min |
| Highly active | 10 min |
| Active | 15 min |
| Normal | 30 min |
| Low activity | 1 hour |
| Inactive | 6 hours |
| Dormant | 24 hours |
| Failed | Backoff with jitter |
| Discovery | 6 hours |
| Download checks | Staggered daily, subject to permission/rate limits |
| Publication | On material change, coalesced |
| Mirror | Every 30 min if changed |
| Backup | Daily |
| Health sampling | 1 min |

Persist NextRunAt, lease owner/expiry, attempts and idempotency key. Recover expired leases after crash. At-least-once execution with idempotent writes; do not claim exactly-once processing. Use bounded queues and backpressure. Prioritize approved sources and stale critical exports. Manual refresh must respect the same limits. Adapt intervals using observed change frequency, failure history and upstream policies.

## 7. Canonical data model and database
Use UTC DATETIME(6), utf8mb4, BIGINT identifiers, foreign keys, parameterized SQL, migrations and explicit transactions. Store raw version strings; parsed version ordering is best-effort and never substitutes for original values. Use BIGINT for byte sizes; SHA-256 binary or fixed hex; nullable unknown fields rather than invented values. Preserve source-specific fields in bounded JSON. Do not store secrets in public metadata.

| Table | Key fields and constraints |
|---|---|
| Sources | Id PK, Name, CanonicalUrl unique, Format, Status, TrustState, PermissionState, NextRunAt, LastSuccessAt, LastChangedAt, ETag, LastModified, SettingsJson |
| SourceAliases | Id, SourceId FK, Url unique |
| DiscoveryCandidates | Id, Url unique, DiscoveredFrom, State, Evidence, ReviewedAt |
| SourceFetchHistory | Id, SourceId, StartedAt, DurationMs, HttpStatus, Result, Bytes, ErrorCode, ContentHash |
| SourceSnapshots | Id, SourceId, ContentHash, StorageKey, CreatedAt; unique SourceId+hash |
| Developers | Id, Name, PublisherIdentity nullable |
| Applications | Id, CanonicalBundleId, DeveloperId nullable, Name, Description, IconUrl, CategoryId, CreatedAt, UpdatedAt |
| ApplicationAliases | Id, ApplicationId, AliasType, Value, SourceId |
| Variants | Id, ApplicationId, VariantKey, Label, ModificationType, ProvenanceState; unique AppId+VariantKey |
| Versions | Id, VariantId, VersionRaw, BuildRaw, ReleaseDate nullable, MinOS nullable, MetadataHash, FirstSeenAt, LastSeenAt |
| VersionSources | VersionId, SourceId, ExternalEntryId, LastSeenAt, Eligibility, RawMetadata; composite uniqueness |
| DownloadLinks | Id, VersionId, SourceId, Url, UrlHash, SizeBytes nullable, Sha256 nullable, LastCheckedAt, State, PermissionState |
| DownloadChecks | Id, DownloadId, CheckedAt, HttpStatus, Result, LatencyMs |
| Categories / Tags / ApplicationTags | Category and tag IDs, unique slugs, many-to-many join |
| Publications | Id, CatalogRevision, CreatedAt, State, ManifestHash, PreviousId |
| PublicationFiles | Id, PublicationId, Format, FilterKey, StorageKey, SizeBytes, Sha256, EntryCount |
| ScheduledJobs / JobExecutions | Job type, entity, due time, lease, attempt, outcome, correlation ID |
| Users / Roles / UserRoles / ApiKeys | Identity, role memberships, hashed keys, expiry, revocation |
| Subscriptions / NotificationChannels / NotificationOutbox | Filters, destination reference, deduplication key, delivery state |
| AuditLogs / ModerationActions / SystemSettings | Actor, action, target, before/after redacted data, timestamp, settings version |
| Incidents / BackupHistory | State, timestamps, evidence, storage key, checksum, restore status |

Add indexes on Sources(Status,NextRunAt), fetch history(SourceId,StartedAt), Applications(bundle ID), Variants(ApplicationId), Versions(VariantId,ReleaseDate), DownloadLinks(VersionId,State), jobs(State,DueAt), publications(State,CreatedAt). MySQL FULLTEXT for initial search; external search only if benchmarks require it. Bundle IDs are not globally unique evidence of identity; conflicts must be retained and reviewed. Use explicit migration rollback or forward-fix plans; backups before destructive changes.

## 8. Normalization, classification and deduplication
Canonical model: application → variant → version/build → download alternatives; retain many-to-many provenance. Normalize Unicode and whitespace, preserve original strings, validate dates, URL schemes and numeric ranges. Classify games, apps, emulators, utilities, developer tools, original builds, open source and modified variants using source metadata and reviewed rules. Unknown category is valid. Never infer open-source license or modification type solely from a name.

Deduplication hierarchy: matching verified binary hash is strongest evidence; same publisher identity + bundle ID + variant + version/build is a candidate match; identical URL may indicate duplicate listing but not immutable content; fuzzy names are suggestions only. Never merge distinct mods merely because bundle IDs match. Keep alternative URLs and conflicting metadata, choose display fields by documented precedence (publisher provenance, verified metadata, freshness, completeness), and allow reversible manual merge/split. Track rule version and decision evidence. Missing upstream entries become absent observations, not immediate deletion; retire after configurable grace period and policy checks. Security or rights takedowns override grace periods.

## 9. IPA hosting and download architecture
| Mode | Storage | Egress | Independence | Policy |
|---|---|---|---|---|
| Direct upstream URL | None | Metadata only | Low | Default |
| HTTP redirect resolver | None | Tiny | Can select alternative | Optional, test installer redirects |
| Streaming proxy | Temporary buffers | Full binary traffic | Low | Disabled by default; authorized hosts only |
| Bounded cache | Limited disk/object storage | Full binary traffic | Temporary | Optional, explicit rights and quota |
| Selective mirror | Selected binaries | Full binary traffic | Higher | Explicit permission and admin approval |
| Full mirror | Multi-terabyte potential | Very high | Highest | Not recommended on free VM |

Default: repository downloadURL points directly to authorized upstream; our server hosts metadata, source snapshots, database, website, API and exports. Icons/screenshots may be cached only with permission and bounded retention. No IPA binary storage by default (0 GB). Example 25,000 × 150 MB × 1 version = 3.75 TB, far beyond a 200 GB planning envelope. Proxy traffic example 10,000 downloads × 150 MB = 1.5 TB. GitHub Pages is not an IPA file mirror.

Download manager: preserve original URL, source, availability and optional hash; select eligible alternative only for equivalent build, never silently substitute another mod. Prefer verified publisher provenance, known availability and compatible URLs. Use HEAD only where supported; a bounded range GET may be used where authorized, stop reading if server ignores range; classify unknown separately from dead. Signed URLs may expire; do not expose private tokens or bypass authentication. Do not download entire files solely for link checks. Hash verification requires actual bytes or trusted upstream attestation; distinguish observed hash from claimed hash. No claim of malware-free status. Direct links do not permit measuring completed downloads; resolver measures redirects only. Client-side fallback is not guaranteed; regenerate exports or use tested redirect resolver. Proxy/cache if enabled: allowlisted destinations, range handling, byte/time/concurrency quotas, cancellation, no open proxy, no credential forwarding, explicit cache eviction and takedown purge.

## 10. Quality, trust and moderation
Operational score = 0.25 availability + 0.25 freshness + 0.20 metadata validity + 0.20 link availability + 0.10 provenance completeness, each 0–100. Bands: excellent 90+, good 80+, moderate 60+, poor 40+, unreliable below 40. Proposed weights; calibrate against observations, display sample count and unknown metrics rather than misleading precision. Trust is independent: unreviewed, publisher-verified, community-reviewed, quarantined, blocked. Rights state: unknown, permitted, restricted, revoked. Only eligible entries are published; unknown permission must be reviewed. Provide reporting, correction, appeal, takedown and repeat-abuse policy; remove affected entries from all mirrors and caches promptly. Record moderation actions. No automatic certification of binaries.

## 11. Publication and installer compatibility
Generate from consistent catalog revision; use deterministic ordering, stable IDs, invariant serialization and explicit adapter versions. Build staging directory, validate schema and invariants, compute hashes, compress gzip/Brotli where supported, atomically switch manifest/current pointer on same filesystem. Keep last-known-good generation on any failure; retain bounded rollback snapshots. ETag, Last-Modified, conditional GET, cache-control and immutable versioned files. Do not publish partial catalog due to failed source fetch. Exclude blocked/expired entries under policy. Emergency takedown overrides rollback eligibility. Mirror only approved snapshots, validate manifest and checksums, record mirror lag; no accumulating large JSON history in Git. GitHub mirror is separate URL, not transparent failover unless routing is implemented and tested.

Proposed endpoints (actual format compatibility must be tested):
- /repo.json (default), /repo.full.json, /repo.lite.json (1000), /repo.mini.json (250).
- /repo.esign.json, /repo.altstore.json, /repo.sidestore.json, /repo.livecontainer.json, /repo.feather.json, /repo.ksign.json, /repo.scarlet.json.
- /repo.games.json, /repo.apps.json, /repo.tweaked.json, /repo.emulators.json, /repo.utilities.json, /repo.opensource.json, /repo.original.json, /repo.recent.json, /repo.verified.json (explicit verification criteria, not safety guarantee).
- /sources.json, /status.json, /manifest.json.
- /custom/{installer}.json?categories=games,apps&limit=1000&updatedWithin=30&minScore=70; validate filters, cap limits, canonicalize cache key, rate-limit generation; optional source allowlist and saved presets. Support installer-specific filtered editions, not just generic category exports.

Adapters must verify required fields, version arrays vs flat listings, bundle ID uniqueness constraints, dates, sizes, icons, screenshots, download URLs, supported OS fields and import/deep-link behavior. Maintain real-device compatibility matrix for ESign, AltStore Classic, SideStore, LiveContainer, Feather, KSign and Scarlet. Unknown fields must not break export. No claim that a compatible repository implies runtime compatibility of individual apps.

## 12. REST API and contracts
Base /api/v1; JSON UTF-8; OpenAPI; cursor pagination (default 50, max 200); stable sorting with ID tie-break; UTC ISO 8601; RFC 9457 problem details; request correlation IDs. GET endpoints cacheable when public; mutations authenticated, audited and idempotent where appropriate. Use 400 invalid filters, 401 unauthenticated, 403 forbidden, 404 absent, 409 conflict, 429 rate limit, 503 temporarily unavailable. Never expose internal stack traces or credentials.

| Method | Route | Purpose |
|---|---|---|
| GET | /apps | Catalog and filters |
| GET | /apps/{id} | Canonical details |
| GET | /apps/{id}/variants | Variants |
| GET | /apps/{id}/versions | Version history |
| GET | /apps/{id}/sources | Provenance |
| GET | /search | Full-text and exact bundle search |
| GET | /categories, /tags | Classification |
| GET | /sources, /sources/{id} | Directory and details |
| GET | /sources/{id}/health | Health history |
| GET | /sources/{id}/apps | Source catalog |
| GET | /updates | Recent releases |
| GET | /statistics, /status | Public metrics |
| GET | /publications, /repositories | Publication metadata |
| POST | /sources/submit | Candidate submission, throttled |
| POST | /reports | Abuse or correction report |
| GET | /health/live, /health/ready | Operational probes (minimal public details) |
| GET/POST/PATCH | /admin/sources | Source administration |
| POST | /admin/sources/bulk-update | Set the same values on every source that matches a filter, dry run first |
| POST | /admin/sources/{id}/refresh | Queue refresh |
| POST | /admin/candidates/{id}/approve | Approve after review |
| POST | /admin/candidates/{id}/reject | Reject with reason |
| POST | /admin/publications/generate | Queue publication |
| POST | /admin/publications/{id}/rollback | Policy-checked rollback |
| GET | /admin/jobs, /admin/audit, /admin/incidents | Operations |
| GET/PATCH | /admin/settings | Versioned settings |

Public filters: query, category, tag, source, variant, minimum OS, updated date, operational score, provenance and sort. Use allowlisted sort fields. Example response envelope: {"items":[],"nextCursor":null,"catalogRevision":123}. API keys optional for higher quotas; store hashes, scopes, expiry, revocation. Admin roles: owner, operator, moderator, read-only auditor. Separate permissions for source approval, deployment, publication and backup restoration.

## 13. UI/UX design
Mobile-first, dark/light/system theme, Inter or system fonts, Lucide icons, Bootstrap 5, jQuery, 12–16 px radii, WCAG 2.2 AA target. Palette: primary #6366F1, secondary #8B5CF6, dark background #09090B, dark surface #18181B, light background #FAFAFA, success #22C55E, warning #F59E0B, error #EF4444. Check contrast rather than relying on color alone. Responsive layouts at 360, 768, 1024 and 1440 px; keyboard navigation, visible focus, reduced motion, accessible labels, skeleton/loading/error/empty states. Avoid fake statistics and misleading verified badges.

Public pages: Home (real counts, search, categories, recent releases); Explore (filters, sort, pagination); App detail (variants, versions, sources, compatibility, authorized links, reports); Games; Apps; Emulators; Utilities; Sources directory; Source detail (freshness, health, provenance); Updates feed; Repository builder (installer, categories, source selection, limit, freshness, score, copy URL); Install instructions and tested deep links; Status; API docs; Submit source; About; Transparency and rights policy. Bottom navigation on mobile, header/sidebar on desktop. App icons use safe fallback; never inject untrusted HTML.

Admin pages: Overview (CPU/RAM/disk, source counts, publication age, queue lag); Sources (search, bulk enable/disable, polling override, fetch history); Discovery queue (review evidence, approve/reject); Catalog (merge/split, metadata correction, variant moderation); Download health; Publication history (generate, compare, rollback); Jobs (leases, retry, cancellation); Notifications; Users/roles/API keys; Settings; Audit; Incidents; Backups and restore status. Destructive actions require confirmation and reason. Bulk changes preview affected count. Never expose secret URLs or tokens in logs or UI.

## 14. Security and privacy
Threat model: malicious upstream metadata, SSRF/cloud metadata access, DNS rebinding, redirects, decompression bombs, parser abuse, stored XSS, SQL injection, credential theft, unauthorized publication, supply-chain compromise, abusive proxying and denial of service. Validate all outbound destinations at connection time and each redirect; block loopback, private, link-local, metadata and other nonpublic ranges including IPv6; enforce egress firewall where feasible. Restrict schemes to HTTPS by default, reject URL userinfo, enforce TLS validation, cap redirects, payload/decompressed bytes, nesting depth, entry counts, timeout and concurrency. Example initial limits: 20 MiB compressed, 100 MiB decompressed, depth 64, 60-second deadline; tune for eligible large sources. Do not execute IPA files. Sanitize text, encode HTML, CSP, CSRF for cookie-auth mutations, secure HttpOnly SameSite cookies, MFA for admins where available, strong password hashing, login throttling, RBAC, least privilege. Database private network only; no public admin port; SSH key authentication; secrets outside Git; nonroot containers, read-only filesystem where feasible, dependency and image scanning, pinned versions, security updates. Restrict proxy/cache to approved destinations. Minimize personal data; define log retention and redact IPs/tokens where possible. Never log signed query credentials. Provide privacy notice and rights/takedown contact. Backups encrypted and access restricted.

## 15. Reliability, observability and recovery
Proposed SLO 99.9% (about 43.2 minutes downtime per 30 days), not guaranteed on one free VM. RPO 24h for DB, RTO 60 min aspiration, publication rollback under 1 min, mirror lag under 30 min. Measure availability separately for API, static catalog, source freshness and upstream downloads. Metrics: request rate/errors/latency, fetch status/bytes/duration, queue depth/oldest job, publication age/size/count, mirror lag, DB connections, CPU/RAM/disk, backup age. Structured logs with correlation IDs; alerts on repeated source failure, no successful publication, disk thresholds, DB failure, backup failure, certificate expiry. Optional Telegram/Discord notifications with deduplication, backoff and secret storage. Do not send private metadata to notification providers.

Daily consistent DB backup plus settings, manifests and required snapshots; checksum, encrypt, upload to approved offsite destination within quota. Proposed retention 7 daily + 4 weekly, subject to storage; 30-day target. Test restore to isolated instance monthly and before major changes. Keep publication snapshots bounded by count/size. Graceful shutdown stops claiming jobs, completes or releases leases. Runbooks: upstream outage (retain eligible snapshot, backoff); bad export (rollback eligible manifest); DB failure (restore, replay ingestion); disk pressure (pause discovery, prune eligible cache); VM loss (restore on replacement, publish mirror URL); compromised source (quarantine, purge, audit); credential leak (rotate, invalidate, investigate). GitHub mirror is not a database backup.

## 16. Deployment and CI/CD
GitHub private or public source repo (decision pending), protected main, reviewed PRs, branch checks. Pipeline: restore locked dependencies → build → unit tests → MySQL integration tests → adapter fixture tests → security/dependency scan → ARM64 container build → image registry → staging smoke tests → approved production deploy → health check → rollback on failure. Use least-privilege deployment credentials, pinned action versions, no secrets in PR workflows. Docker Compose services: API, worker, publisher, MySQL, Nginx, optional monitoring/backup. Persistent volumes for DB, snapshots and publications; private network; only Nginx 80/443 exposed; TLS via Let's Encrypt or approved provider. Migration job with lock and backup; backward-compatible changes before app rollout. Keep previous image digest. Single VM rolling deployment may have downtime. Optional GitHub Pages mirror publishes only eligible static metadata and must comply with current service terms and limits; verify Pages size/bandwidth and Actions/GHCR quotas before activation. Optional Cloudflare CDN requires policy and cache validation; custom domain may cost money. OCI Object Storage backup quota must be confirmed. No actual server or repository deployment performed.

## 17. Performance and testing
Proposed targets to validate: 500k listings, 500 sources, public cached JSON p95 < 500 ms at origin under agreed load, search p95 < 1 s, no unbounded memory growth, bounded job backlog, generation within 5 minutes at target scale (or revise after benchmark). Benchmark on actual ARM64 VM with existing workloads; use synthetic metadata, not mass downloads from upstream. Test 10k/100k/500k listings, 10/50/100 concurrent API clients, cold/warm cache, large/malformed sources, upstream latency, 304/429/5xx, interrupted writes, duplicate jobs, DB restart, disk exhaustion, invalid publication, restore and rollback. Unit tests for parsing, normalization, version comparison, dedup, scoring, scheduling and URL validation. Integration tests with MySQL and mock HTTP. Golden JSON fixtures per installer and real-device import tests; verify redirects, duplicate bundle handling, version lists, filters and large payloads. Security tests for SSRF, redirect validation, XSS, SQL injection, auth, CSRF, limits and secret redaction. End-to-end browser tests for public/admin workflows and accessibility. Record results, failures, hardware and versions; no production-ready claim without evidence.

## 18. Implementation roadmap and acceptance gates
0. Research: inspect actual VM, verify current quotas and terms, inventory eligible sources, capture schemas and installer versions, compare competitors, establish rights policy and threat model. Gate: approved architecture and fixtures.
1. Foundation: solution, migrations, config validation, Docker, CI, auth, logging, health, test harness. Gate: ARM64 smoke deployment and restore baseline.
2. Aggregation: source registry, fetch, adapters, normalization, dedup, persistence, adaptive scheduler. Gate: fixture tests and failure recovery; initial eligible sources ingested.
3. Publication: exporters, static delivery, filtering, atomic snapshots, rollback. Gate: actual installer import matrix and failure tests.
4. Public platform: search, app details, source directory, custom builder, status, documentation. Gate: responsive/accessibility and API tests.
5. Admin: source approval, moderation, jobs, publication, audit and RBAC. Gate: authorization and audit tests.
6. Advanced: discovery, notifications, quality scoring, version history, optional mirror and authorized download resolver. Gate: operational and policy tests.
7. Production readiness: capacity benchmark, security review, disaster recovery, monitoring, runbooks, deployment rollback, cost verification. Gate: all mandatory acceptance criteria signed off.

Acceptance checklist: [ ] 150 eligible sources or revised approved target; [ ] canonical model validated; [ ] distinct variants retained; [ ] supported installers tested on real clients; [ ] discovery quarantine; [ ] adaptive polling and conditional requests; [ ] last-known-good recovery; [ ] atomic exports; [ ] responsive public site; [ ] admin and custom builder; [ ] security controls tested; [ ] 500k benchmark or documented revised capacity; [ ] ARM64 deployment; [ ] optional mirror tested if enabled; [ ] backup restore; [ ] deployment rollback; [ ] no mandatory paid resources; [ ] complete code without placeholder logic; [ ] operational documentation and permissions policy.

## 19. Open decisions and implementation rules
Working name IPAHub is not final. Confirm domain, public/private mode, actual VM resources and OS, source approval policy, eligible upstream permissions, installer versions, GitHub mirror policy, notification channels, retention and target load. Recommended defaults are proposals, not user approvals. Do not assume previous repository URLs are currently working or authorized. Do not hardcode unverified statistics. Every implementation phase must include complete source files, migrations, tests, configuration examples, setup and rollback instructions; no omitted business logic or fake test results. Maintain architecture decision records and versioned schemas. This document is a design specification, not an implementation or proof of compatibility.

## 20. Research references to validate before implementation
- Oracle Always Free: https://docs.oracle.com/en-us/iaas/Content/FreeTier/freetier_topic-Always_Free_Resources.htm
- GitHub Actions scheduled events: https://docs.github.com/en/actions/using-workflows/events-that-trigger-workflows#schedule
- GitHub Pages limits: https://docs.github.com/en/pages/getting-started-with-github-pages/github-pages-limits
- AltStore documentation: https://faq.altstore.io/
- LiveContainer upstream: https://github.com/LiveContainer/LiveContainer
- SideStore upstream: https://github.com/SideStore/SideStore
- IPARR reference: https://iparr.amirulandalib.eu.org/
- FastSign reference: https://fastsign.dev/
- ASP.NET Core: https://learn.microsoft.com/en-us/aspnet/core/
- OWASP SSRF prevention: https://cheatsheetseries.owasp.org/cheatsheets/Server_Side_Request_Forgery_Prevention_Cheat_Sheet.html

These are research starting points, not newly verified evidence in this document. Current availability, limits, licenses and schemas must be checked in Phase 0.
