# Sideload (code name IPAHub) — working rules

Sideload by WACNS (https://sideload.wacns.com, repository WACNS-AI/sideload; deployed to `/opt/sideload` as the
compose project `sideload`, image `ghcr.io/wacns-ai/sideload`) aggregates iOS app *repository metadata*
(AltStore/ESign/Scarlet-style source JSON) into one canonical catalog and publishes installer-specific static exports.
It never stores or proxies IPA binaries, except files of approved Telegram channels (ADR 0016). The design spec is `docs/spec.md`; architecture decisions are in `docs/adr/`.

User-visible text says "Sideload"; the code keeps its internal names (`IPAHub.*` projects and namespaces,
`IPAHUB_TEST_*` variables, the MySQL database and user `ipahub`). Do not rename those.

## Layout and dependency direction

```
src/IPAHub.Domain          pure rules: enums, lifecycle, version ordering, URL canonicalization, polling, scoring, policy
src/IPAHub.Contracts       API DTOs (records only)
src/IPAHub.Application     use cases + ports (interfaces) + pure adapters/exporters/normalizer. No I/O.
src/IPAHub.Infrastructure  Dapper/MySQL repositories, SafeFetcher (SSRF-safe HTTP), file stores, identity
src/IPAHub.Host            ASP.NET Core: modules (API, admin, security, operations, web), background workers, wwwroot
tests/IPAHub.UnitTests     xUnit, no database
tests/IPAHub.IntegrationTests  xUnit against real MySQL (skipped unless IPAHUB_TEST_MYSQL is set)
database/migrations        NNNN_name.sql, embedded, applied in order; statements separated by a line ";;"
```

Domain ← Application ← Infrastructure ← Host. Never reference upward.

## Rules

- **SQL**: Dapper with parameters only. Never interpolate values into SQL. Enums are stored as their names.
  Times are UTC `DATETIME(6)`; pass `DateTimeOffset.UtcDateTime` or `DateTime` UTC.
- **Migrations**: never edit an applied migration file; add a new `NNNN_*.sql`. The runner refuses edited files.
- **Outbound HTTP**: only through `ISafeFetcher` (ADR 0016 has the one exception, with fixed hosts). Never `new HttpClient()` for upstream URLs.
- **Unknown is valid**: never invent sizes, dates, categories, licenses or modification types. Null means unknown.
- **Publication eligibility** lives in `PublicationPolicy` and `CatalogReader` (SQL copy: `PublishedFilter`). A listing
  is public only if its source is approved (Active/Degraded/Offline), not quarantined/blocked, rights `Permitted`,
  visibility `Listed`, and the listing `Eligible`. An `Unlisted` source that meets the same rights rule
  (`SourceMayServePrivateFeed`) exports only through `/private/{token}/{installer}.json`, never on a public surface.
  Every public reader must use the four-argument `SourceIsPublishable` or `PublishedFilter`; a missing visibility
  parses as `Unlisted` and hides the source (fail closed). Design: `docs/design/unlisted-sources.md`.
- **No secrets in code, logs or UI.** Use `UrlCanonicalizer.Redact` when logging URLs (signed query strings).
- **Frontend**: static HTML/CSS + jQuery + Bootstrap 5 + Lucide from `wwwroot`. No Razor views. Never inject
  untrusted HTML: use `.text()`/`textContent`, never `.html()` with data. No inline scripts (CSP).
- **Tests** for every behaviour you add. Unit tests are pure; MySQL tests use `MySqlFixture` + `[MySqlFact]`.
- **No fake results**: never claim installer/device compatibility or benchmark numbers that were not measured.
- Keep files focused; follow the style of existing code (file-scoped namespaces, records, primary constructors).

## Host modules

`src/IPAHub.Host/Modules/HostModules.cs` declares five modules as `static partial` classes with partial methods
`AddCore`, `UseCore`, `MapCore`. A module implements its partial methods in its own folder
(e.g. `src/IPAHub.Host/Security/SecurityModule.Impl.cs`). Do not edit `HostModules.cs` itself.

## Running

```
dotnet build IPAHub.slnx
dotnet test IPAHub.slnx            # MySQL tests skip without IPAHUB_TEST_MYSQL
```
