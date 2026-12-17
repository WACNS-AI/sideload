# Security

Threat model from spec §14 and where each control lives. File paths are real files in this repository at the time of
writing. Some controls belong to modules that were being built in parallel (Security, Admin, Operations, Web) and are
**not in this commit**; they are marked "module pending" with what is expected, and must be verified against the code
once merged. Nothing here has been penetration-tested.

## Assets

- The catalog's integrity (what installers are told to download) and the publication pipeline.
- Admin accounts, sessions and API keys; the database and its backups (they contain password hashes).
- Deployment credentials (SSH key to a shared server with sudo, Cloudflare tunnel token, database passwords).
- The other projects on the same server (`kingshot`, `ipabot`): IPAHub must not become a way to harm them.

## Threats and controls

| Threat | Control | Where |
|---|---|---|
| **SSRF / cloud metadata access** | DNS resolved by IPAHub; every resolved address checked; the socket connects to the checked address. Loopback, RFC 1918, link-local incl. `169.254.169.254`, CGNAT, multicast, reserved, documentation ranges and IPv6 equivalents (incl. IPv4-mapped) are refused. Only HTTPS unless `Fetcher:AllowHttp`. | `src/IPAHub.Infrastructure/Http/SafeFetcher.cs` (`ConnectAsync`), `src/IPAHub.Infrastructure/Http/NetworkGuard.cs` |
| **DNS rebinding** | Check and connect use the same resolved address (no second lookup between them). | `SafeFetcher.ConnectAsync` |
| **Redirect abuse** | Redirects followed manually, at most `Fetcher:MaxRedirects` (5); every hop re-canonicalised and re-checked (scheme, userinfo, address). | `SafeFetcher.cs`, `src/IPAHub.Domain/UrlCanonicalizer.cs` (`TryCanonicalize` rejects userinfo and non-HTTPS) |
| **Credential forwarding** | No cookies, no proxy, no credentials, no Authorization header on outbound requests. | `SafeFetcher` constructor (`UseCookies = false`, `UseProxy = false`, `Credentials = null`) |
| **Decompression bombs / oversized bodies** | Compressed bytes capped (`Ingestion:MaxResponseBytes` 20 MiB) and decompressed bytes capped (`Ingestion:MaxDecompressedBytes` 100 MiB) while streaming; response headers capped; per-fetch deadline (`Ingestion:FetchDeadlineSeconds` 60). | `SafeFetcher.cs` (`DecompressAsync`), `src/IPAHub.Application/Ingestion/IngestionService.cs` (`IngestionOptions`) |
| **Parser abuse / malicious metadata** | JSON depth limit (64), entry limit per source (20,000), adapters validate fields; a parse keeping less than `MinRetainedShare` of the previous entries is not applied; a malformed response never replaces the last good snapshot; unknown values stay null. | `IngestionService.cs`, `src/IPAHub.Application/Sources/Adapters/`, `src/IPAHub.Application/Normalization/ListingNormalizer.cs` |
| **Unapproved or abusive sources** | New sources and discovered candidates start outside publication (quarantine/review); only approved, non-quarantined, rights-`Permitted` sources and `Eligible` listings are published. | `src/IPAHub.Domain/PublicationPolicy.cs`, `src/IPAHub.Infrastructure/Persistence/CatalogReader.cs`, `src/IPAHub.Domain/SourceLifecycle.cs` |
| **SQL injection** | Dapper with parameters everywhere; enums stored as names. The only SQL text built by string in production code is in the deploy scripts, which interpolate only script-generated values checked against strict patterns (file name, hex hash, digits, timestamp); `scripts/test-deploy.sh` proves the refusals. | `src/IPAHub.Infrastructure/Persistence/*.cs`, `deploy/backup.sh` (`record_history`), `deploy/restore-drill.sh` |
| **Path traversal in published files** | File and generation names matched against allow-lists; resolved path must stay under the generation folder. | `src/IPAHub.Infrastructure/Storage/FilePublicationStore.cs` (`Resolve`) |
| **Stored XSS** | Frontend rule: static HTML + jQuery, untrusted data only through `.text()`/`textContent`, no inline scripts, CSP. | `AGENTS.md` (rule); Web and Security modules pending (pages, CSP header) |
| **Credential theft (admin)** | Strong password hashing, lockout, login rate limit, secure HttpOnly SameSite cookies, CSRF tokens for cookie-authenticated mutations, optional TOTP MFA, hashed API keys with scopes/expiry/revocation. | Rate limit policy `login` in `src/IPAHub.Host/Shared/RateLimiting.cs`; routes in `docs/api-contract.md`; Security module pending (hashing, cookies, CSRF, MFA, keys) |
| **Unauthorized publication / admin actions** | Role policies: `admin.read`, `admin.operate`, `admin.moderate`, `admin.publish`, `admin.owner` (owner satisfies all); mutations carry a reason and are audited (append-only, size-capped). | `src/IPAHub.Host/Shared/Policies.cs`, `src/IPAHub.Infrastructure/Persistence/AuditLog.cs`; Admin module pending (endpoints) |
| **Denial of service** | Fixed-window rate limits per client IP (`public-read` 300/min, `search` 60/min, `custom-repo` 30/min, `submit` 5/h, `login` 10/15 min); bounded fetch and job concurrency; static exports with ETag/304 and `Cache-Control`; container limits (memory, CPU, pids); only Cloudflare reaches the origin. | `src/IPAHub.Host/Shared/RateLimiting.cs`, `src/IPAHub.Host/Publication/PublicationEndpoints.cs`, `deploy/compose.yml` |
| **Spoofed client IP** | `X-Forwarded-For/Proto` honoured only from the compose network (`ForwardedHeaders:KnownNetworks` = `172.31.250.0/24`), i.e. from cloudflared. | `src/IPAHub.Host/HostSetup.cs`, `deploy/compose.yml` |
| **Abusive proxying** | There is no proxy or binary endpoint at all. | [ADR 0004](adr/0004-no-binary-hosting.md) |
| **Secrets in logs or UI** | Request logs omit query strings; upstream URLs are logged through `UrlCanonicalizer.Redact`; correlation ids accepted only if they match `^[A-Za-z0-9._-]{8,64}$`; deploy scripts and workflows never print secrets (`scripts/lint-deploy.sh` fails a workflow that echoes one). | `src/IPAHub.Host/HostSetup.cs` (`UseSerilogRequestLogging`), `src/IPAHub.Domain/UrlCanonicalizer.cs`, `src/IPAHub.Host/Shared/CorrelationId.cs`, `.github/workflows/*.yml` |
| **Supply-chain compromise** | Central package versions (`Directory.Packages.props`); CI fails on High/Critical known-vulnerable packages, direct or transitive (`scripts/ci/vulnerable-packages.sh`); base images from `mcr.microsoft.com`; MySQL and cloudflared pinned to exact versions; arm64 image built in CI from source, tagged by commit; no attestations (see below). | `.github/workflows/ci.yml`, `Dockerfile`, `deploy/compose.yml` |

## Deployment and server

| Control | Where |
|---|---|
| No published port; the database is reachable only on the private compose network | `deploy/compose.yml` |
| App container: non-root (uid 1654), read-only root filesystem, tmpfs `/tmp`, `cap_drop: ALL`, `no-new-privileges`, 512 pids, memory/CPU limits | `deploy/compose.yml`, `Dockerfile` (`USER $APP_UID`) |
| `.env` root-owned, mode 600, written over SSH stdin (never on the runner's disk outside the job, never in the repository) | `.github/workflows/deploy.yml`, `deploy/setup.sh` |
| SSH with a pinned host key (`StrictHostKeyChecking yes`; malformed `DEPLOY_SSH_HOST_KEY` fails), key deleted after every run | `.github/workflows/deploy.yml`, `scripts/ci/known-hosts.sh` |
| Registry login in a throwaway `DOCKER_CONFIG`, short-lived `GITHUB_TOKEN` with `packages: read` | `deploy/setup.sh` (`registry_login`) |
| Workflows: `permissions: contents: read` by default; `packages: write` only in the build job; deploy only from `main`, in environment `production`; pull requests never see secrets or deploy | `.github/workflows/*.yml` |
| Scope rules for the shared server enforced in CI: no prune, no other project's folder, every compose call `-p ipahub`, no published port, no public IP address in the repository | `scripts/lint-deploy.sh` |
| Backups: root-only folder, optional AES-256-CBC + PBKDF2 encryption, SHA-256 per file, restore drill in an internal-network container with a random password | `deploy/backup.sh`, `deploy/restore-drill.sh` |

## Known gaps and residual risk

- **DataProtection keys.** The container's root filesystem is read-only, so ASP.NET Core DataProtection keys must be
  persisted under `/data` (e.g. `/data/keys`) by the Security module; otherwise keys live in memory and every restart
  signs everyone out and invalidates antiforgery tokens. Verify after the Security module merges.
- **Actions are pinned to major tags, not commit SHAs** (the SHAs could not be verified offline when the workflows were
  written). Pin them to full SHAs.
- **No image signing or SBOM**: attestations are off because the server's containerd failed on them in another
  project. The image is identified by its commit tag only.
- **Backups are encrypted only when `BACKUP_PASSPHRASE` is set**, and AES-256-CBC is not authenticated encryption
  (integrity comes from the SHA-256 file and the `BackupHistory` row).
- **The deploy SSH key is shared** with the owner's other projects and grants sudo on the server: anyone who can change
  `main`'s workflows can act as root there. Protect `main`, require reviews, and use the `production` environment's
  required reviewers if that matters.
- **No egress firewall**: outbound filtering is done in the application (SafeFetcher), not at the network level.
- **Admin protection at the edge** (Cloudflare Access on `/admin*`) is optional and not configured by this repository.
- **No penetration test** has been performed; no installer or device behaviour has been tested
  ([ADR 0007](adr/0007-installer-compatibility-untested.md)).

## Reporting a vulnerability

Open a private security advisory on the GitHub repository (Security -> Report a vulnerability). Do not file public
issues for vulnerabilities.
