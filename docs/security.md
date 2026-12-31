# Security

Threat model from spec §14 and where each control lives. File paths are real files in this repository at the time of
writing. Some controls belong to modules that were being built in parallel (Security, Admin, Operations, Web) and are
**not in this commit**; they are marked "module pending" with what is expected, and must be verified against the code
once merged. Nothing here has been penetration-tested.

## Assets

- The catalog's integrity (what installers are told to download) and the publication pipeline.
- Admin accounts, sessions and API keys; the database and its backups (they contain password hashes).
- Deployment credentials (SSH key to a shared server with sudo, Cloudflare tunnel token, database passwords).
- The other projects on the same server (`kingshot`, `ipabot`): Sideload must not become a way to harm them.

## Threats and controls

| Threat | Control | Where |
|---|---|---|
| **SSRF / cloud metadata access** | DNS resolved by Sideload; every resolved address checked; the socket connects to the checked address. Loopback, RFC 1918, link-local incl. `169.254.169.254`, CGNAT, multicast, reserved, documentation ranges and IPv6 equivalents (incl. IPv4-mapped) are refused. Only HTTPS unless `Fetcher:AllowHttp`. | `src/IPAHub.Infrastructure/Http/Proxies/ProxyConnections.cs` (`ConnectAsync`, used by `SafeFetcher`), `src/IPAHub.Infrastructure/Http/NetworkGuard.cs` |
| **DNS rebinding** | Check and connect use the same resolved address (no second lookup between them). | `ProxyConnections.ConnectAsync` |
| **Redirect abuse** | Redirects followed manually, at most `Fetcher:MaxRedirects` (5); every hop re-canonicalised and re-checked (scheme, userinfo, address). | `SafeFetcher.cs`, `src/IPAHub.Domain/UrlCanonicalizer.cs` (`TryCanonicalize` rejects userinfo and non-HTTPS) |
| **Credential forwarding** | No cookies and no credentials on outbound requests, with one exception: a stored GitHub token, set per request, only for https `api.github.com`; a redirect elsewhere does not carry it. A proxy login goes only to its own proxy. | `SafeFetcher` constructor (`UseCookies = false`, `UseProxy = false`, `Credentials = null`), `ProxyConnections.CreateClient` |
| **App IDs sent to Apple** | For a new app in a GitHub or GitLab project whose ID does not share the prefix of the source's own app, only the bundle ID goes to the App Store's public lookup (`itunes.apple.com`), through `ISafeFetcher`. Nothing about visitors, users or this server's sources is sent. | `src/IPAHub.Infrastructure/Icons/AppFileReader.cs`, [ADR 0017](adr/0017-app-files-by-content.md) |
| **GitHub tokens** (Owner-managed) | Encrypted (purpose `Sideload.GitHubToken.v1`), write-only, absent from logs, audit and errors. A token with scopes or with access to a private repository is refused when added and when checked, so a submitted source address cannot expose private content. Access added on GitHub later is noticed only at the next check. | `GitHubTokenChecker`, `GitHubTokenStore` |
| **Outbound proxies** (Owner-managed, off until one is stored) | Only for hosts in `Proxies:Hosts` and only over https, so TLS runs end to end and a proxy cannot read or change a document. The proxy's own address must be public; the destination's address is checked here too before each proxied hop, but the proxy resolves it again itself. Logins are encrypted (purpose `Sideload.OutboundProxy.v1`), write-only, and absent from logs, audit and errors. | `src/IPAHub.Infrastructure/Http/Proxies/`, [ADR 0014](adr/0014-outbound-proxies.md) |
| **Decompression bombs / oversized bodies** | Compressed bytes capped (`Ingestion:MaxResponseBytes` 20 MiB) and decompressed bytes capped (`Ingestion:MaxDecompressedBytes` 100 MiB) while streaming; response headers capped; per-fetch deadline (`Ingestion:FetchDeadlineSeconds` 60). | `SafeFetcher.cs` (`DecompressAsync`), `src/IPAHub.Application/Ingestion/IngestionService.cs` (`IngestionOptions`) |
| **Parser abuse / malicious metadata** | JSON depth limit (64), entry limit per source (20,000), adapters validate fields; a parse keeping less than `MinRetainedShare` of the previous entries is not applied; a malformed response never replaces the last good snapshot; unknown values stay null. | `IngestionService.cs`, `src/IPAHub.Application/Sources/Adapters/`, `src/IPAHub.Application/Normalization/ListingNormalizer.cs` |
| **Unapproved or abusive sources** | New sources and discovered candidates start outside publication (quarantine/review); only approved, non-quarantined, rights-`Permitted`, **listed** sources and `Eligible` listings are published. | `src/IPAHub.Domain/PublicationPolicy.cs`, `src/IPAHub.Infrastructure/Persistence/CatalogReader.cs`, `src/IPAHub.Domain/SourceLifecycle.cs` |
| **An unlisted source leaking onto a public surface** | Visibility is one more condition inside the single public rule (`PublicationPolicy.SourceIsPublishable` and the SQL copy in `PublishedFilter`), so every public reader hides an unlisted source without its own code. Fail closed: the zero value of `SourceVisibility` is `Unlisted`, so a missing or unknown stored value hides the source. While a source is unlisted, the writer adds nothing to shared rows that a public reader could show (placeholders only). | `src/IPAHub.Domain/PublicationPolicy.cs`, `src/IPAHub.Domain/Enums.cs`, `src/IPAHub.Infrastructure/ReadModels/PublishedFilter.cs`, `src/IPAHub.Infrastructure/Persistence/CatalogWriter.cs`; [design](design/unlisted-sources.md) sections 3 and 4 |
| **Private feed token theft or guessing** | See "Private feed tokens" below: 256-bit random tokens, stored only as a SHA-256 hash, one constant 404 for every refusal, per-network request and failed-lookup budgets, redaction in logs, `private, no-store`. | `src/IPAHub.Application/Publication/PrivateFeed/PrivateFeedContracts.cs`, the private feed endpoint and its rate limits and log redactor (`src/IPAHub.Host`) |
| **SQL injection** | Dapper with parameters everywhere; enums stored as names. The only SQL text built by string in production code is in the deploy scripts, which interpolate only script-generated values checked against strict patterns (file name, hex hash, digits, timestamp); `scripts/test-deploy.sh` proves the refusals. | `src/IPAHub.Infrastructure/Persistence/*.cs`, `deploy/backup.sh` (`record_history`), `deploy/restore-drill.sh` |
| **Path traversal in published files** | File and generation names matched against allow-lists; resolved path must stay under the generation folder. | `src/IPAHub.Infrastructure/Storage/FilePublicationStore.cs` (`Resolve`) |
| **Stored XSS** | Frontend rule: static HTML + jQuery, untrusted data only through `.text()`/`textContent`, no inline scripts, CSP. | `AGENTS.md` (rule); Web and Security modules pending (pages, CSP header) |
| **Credential theft (admin)** | Strong password hashing, lockout, login rate limit, secure HttpOnly SameSite cookies, CSRF tokens for cookie-authenticated mutations, optional TOTP MFA, hashed API keys with scopes/expiry/revocation. | Rate limit policy `login` in `src/IPAHub.Host/Shared/RateLimiting.cs`; routes in `docs/api-contract.md`; Security module pending (hashing, cookies, CSRF, MFA, keys) |
| **Unauthorized publication / admin actions** | Role policies: `admin.read`, `admin.operate`, `admin.moderate`, `admin.publish`, `admin.settings`, `admin.owner` (owner satisfies all; `admin.settings` is for owners and for API keys an owner gave it, and refuses keys the `ownerOnly` settings, [ADR 0018](adr/0018-settings-scope-for-api-keys.md)); mutations carry a reason and are audited (append-only, size-capped). | `src/IPAHub.Host/Shared/Policies.cs`, `src/IPAHub.Infrastructure/Persistence/AuditLog.cs`; Admin module pending (endpoints) |
| **Denial of service** | Fixed-window rate limits per client IP (`public-read` 300/min, `search` 60/min, `custom-repo` 30/min, `private-feed` 60/min, `submit` 5/h, `login` 10/15 min); bounded fetch and job concurrency; static exports with ETag/304 and `Cache-Control`; container limits (memory, CPU, pids); only Cloudflare reaches the origin. | `src/IPAHub.Host/Shared/RateLimiting.cs`, `src/IPAHub.Host/Publication/PublicationEndpoints.cs`, `deploy/compose.yml` |
| **Spoofed client IP** | `X-Forwarded-For/Proto` honoured only from the compose network (`ForwardedHeaders:KnownNetworks` = `172.31.250.0/24`), i.e. from cloudflared. | `src/IPAHub.Host/HostSetup.cs`, `deploy/compose.yml` |
| **Abusive proxying** | There is no proxy for visitors: no endpoint fetches an address a visitor names. `/files/` serves only stored files of approved Telegram channels, by an unguessable key. | [ADR 0004](adr/0004-no-binary-hosting.md), [ADR 0016](adr/0016-telegram-channels.md) |
| **Telegram sign-in and storage keys** (Owner-managed) | Encrypted (purpose `Sideload.Integration.v1`), write-only, absent from logs, audit and errors; no API key can change them. The session gives full access to the Telegram account, so a separate account is used. The R2 token is limited to one bucket, and its host is built from the account ID. App files are untrusted: only their directory, `Info.plist` and icon are parsed, with size limits; a stored file is only ever sent as a download (`Content-Disposition: attachment`, `application/octet-stream`), and every request checks the rights rule and takedowns again. `/files/` reads only files of the storage channel, takes no address from the visitor, and limits downloads at once, per visitor and in all. | `src/IPAHub.Infrastructure/Telegram/*.cs`, [ADR 0016](adr/0016-telegram-channels.md) |
| **Secrets in logs or UI** | Request logs omit query strings; upstream URLs are logged through `UrlCanonicalizer.Redact`; correlation ids accepted only if they match `^[A-Za-z0-9._-]{8,64}$`; deploy scripts and workflows never print secrets (`scripts/lint-deploy.sh` fails a workflow that echoes one). | `src/IPAHub.Host/HostSetup.cs` (`UseSerilogRequestLogging`), `src/IPAHub.Domain/UrlCanonicalizer.cs`, `src/IPAHub.Host/Shared/CorrelationId.cs`, `.github/workflows/*.yml` |
| **Supply-chain compromise** | Central package versions (`Directory.Packages.props`); CI and the deploy workflow's test job fail on High/Critical known-vulnerable packages, direct or transitive (`scripts/ci/vulnerable-packages.sh`), so a push to `main` cannot deploy one; base images from `mcr.microsoft.com`; MySQL and cloudflared pinned to exact versions and by digest; arm64 image built in CI from source, tagged by commit; no attestations (see below). | `.github/workflows/ci.yml`, `.github/workflows/deploy.yml`, `Dockerfile`, `deploy/compose.yml` |

## Private feed tokens

An **unlisted** source exports only through `/private/<token>/<installer>.json`
([design](design/unlisted-sources.md), [API contract](api-contract.md), "Private feed route"). The token is the only
thing that protects that address.

| Aspect | Rule |
|---|---|
| Format | `ihf_` followed by 64 lower-case hexadecimal characters: 32 bytes from the system CSPRNG (`RandomNumberGenerator`). Hex rather than base64url because AltStore and SideStore identify a source by its lower-cased host and path, so tokens must stay unique when case is ignored (no installer was found to change the case of the path it fetches); a presented token is lower-cased before it is checked. The format is public; a malformed token is refused without a database query. |
| Storage | Only the SHA-256 hash (`Sources.FeedTokenHash`, unique index), the first 12 characters as a display prefix (`FeedTokenPrefix`) and the creation time. The token cannot be recovered from the database or a backup; a lost token is replaced by rotating. |
| Lookup | One indexed equality on the hash. How many leading characters of a guess are right has no effect on the time taken. |
| Issue | `POST /api/v1/admin/sources/{id}/feed-token`, Owner only (`admin.owner`, which no API key satisfies). The token and the ready URLs are in that one answer only (`Cache-Control: no-store`). Rotation replaces the hash in one statement, so the old address is dead when the call returns. Revoke (`admin.operate`) clears it, and so does making the source Listed. Only an unlisted source can have a token. |
| Where it can appear | The issuing answer, and the feed's own body: `sourceURL` is the private URL, because the client already has it (AltStore and SideStore ignore that field and identify a source by the address that was added, which is the same URL). `website` is the public site and `identifier` carries no token, so neither leaks it. |
| Where it must not appear | Audit rows, admin views and other answers carry only the prefix and the creation time. Rate-limiter keys use the client network only. No metric is labelled by path, token or source. The handler hashes the token first and passes only the hash on, so no exception text is built from it. A URL that carries a token (`ihf_` and 9 or more hex characters, as written or percent-decoded, any host) is never stored as a candidate or source URL: the public submission and the admin "Add a source" refuse it with 400, approving a candidate stored with one with 409, and discovery skips it (`PrivateFeedUrlGuard`). |
| Logs | A Serilog enricher in the logger pipeline rewrites `RequestPath` (and `Path`) under `/private/` to `/private/[redacted]/...` and replaces every token-shaped string (`ihf_` and 9 or more hex characters) in any log property with `ihf_[redacted]`, before any sink sees the event. So the request log, the hosting log scope and the app log lines that the deploy job copies into its job log carry no token. |
| Answers | Every refusal (malformed, unknown, revoked or rotated token, source not unlisted, source failing the rights rule, unknown installer) is the same 404 body and headers. Every response under `/private` carries `Cache-Control: private, no-store`, `X-Robots-Tag: noindex, nofollow` and `Referrer-Policy: no-referrer`, and never CORS, `ETag`, `Last-Modified`, `Link`, `X-Generation` or `X-Entries`. |
| Rate limits | Per client network (IPv4 address, IPv6 /64): 60 requests per minute (`RateLimits:PrivateFeedPerMinute`) and 20 failed lookups per 10 minutes (`RateLimits:PrivateFeedFailuresPerWindow`, `RateLimits:PrivateFeedFailureWindowMinutes`). Once the failed-lookup budget is used up, every request of that network to the route gets 429 before any token is looked at, until the window ends. The budget is reserved before each lookup: a lookup in progress holds one unit until it ends (a 404 records it as a failure, a 200 gives it back), so concurrent wrong guesses never get more lookups than the budget; a valid request can get the 429 with `Retry-After: 1` while other lookups from its network are running. |

Residual risk:

- **The URL is the secret.** Whoever receives it can use and forward it. There is one token per source, so access
  cannot be withdrawn from one person without rotating for everyone: rotation (or revoke) is the only control.
- **The installers do not treat the URL as a secret** (read in their source code, not tested on a device; details in
  [compatibility.md, "Private feeds"](compatibility.md#private-feeds-unlisted-sources)). Feather and KSign show it under
  the source's name and copy or export it in one tap; LiveContainer shows it, selectable; AltStore and SideStore show it
  when the feed has no `subtitle` (Sideload always writes one: `Publication:Description`, or the source's name when that
  is empty). The installers store it
  in plain text in their own data, which device backups probably include. AltStore's code hands it to its third-party
  analytics service on app install, update and refresh, AltStore PAL also sends it in a CloudKit query and can build a
  share link to `altstore.io` with it, and SideStore writes an add link it receives to its log file. So the token
  must be assumed to reach installer vendors and anyone the person shows the device to.
- **Rotation does not reach into devices.** It stops further reads at once, but AltStore keeps the app list it last
  read after the address starts answering 404 (SideStore probably too; its failure path was not read), and
  LiveContainer keeps the last file on disk and decodes it again at each launch.
  The download links in it are the upstream ones, which Sideload never controlled.
- **The Cloudflare edge** is outside the application and cannot be configured from this repository. The route sends
  `private, no-store`, which Cloudflare honours by default; a zone rule that caches everything would override it.
  Cloudflare's own request logs contain the full path, token included.
- **Same-network lockout.** A client that burns the failed-lookup budget locks the route for its whole network (an
  IPv4 address or an IPv6 /64) for up to the window length.
- **Image rollback.** An image older than this release does not know the visibility column and would publish an
  unlisted source; [runbooks.md, Bad deploy](runbooks.md#bad-deploy) says to disable every unlisted source first.
- **Side channels.** Queue depth in `/api/v1/status`, the catalog revision and gaps in application and source ids move
  with unlisted activity: an observer can tell that something exists or happened, not what.

## Deployment and server

| Control | Where |
|---|---|
| No published port; the database is reachable only on the private compose network | `deploy/compose.yml` |
| App container: non-root (uid 1654), read-only root filesystem, tmpfs `/tmp`, `cap_drop: ALL`, `no-new-privileges`, 512 pids, memory/CPU limits | `deploy/compose.yml`, `Dockerfile` (`USER $APP_UID`) |
| `.env` root-owned, mode 600, written over SSH stdin (never on the runner's disk outside the job, never in the repository) | `.github/workflows/deploy.yml`, `deploy/setup.sh` |
| SSH with a pinned host key (`StrictHostKeyChecking yes`; malformed `DEPLOY_SSH_HOST_KEY` fails), key deleted after every run | `.github/workflows/deploy.yml`, `scripts/ci/known-hosts.sh` |
| Registry login in a throwaway `DOCKER_CONFIG`, short-lived `GITHUB_TOKEN` with `packages: read` | `deploy/setup.sh` (`registry_login`) |
| Workflows: `permissions: contents: read` by default; `packages: write` only in the build job; deploy only from `main`, in environment `production`; pull requests never see secrets or deploy | `.github/workflows/*.yml` |
| Scope rules for the shared server enforced in CI: no prune, no other project's folder, every compose call `-p sideload`, no published port, no service named `app`/`app-staging` (kingshot's heal cron restarts those in every project), no public IP address in the repository | `scripts/lint-deploy.sh` |
| Migrations only after a backup: the app never migrates on start (`Database__MigrateOnStart=false`); only the health-check-free `migrate` one-off does, run by `setup.sh` after the pre-deploy backup, and `.env` names a new image only once its migrations succeeded | `deploy/compose.yml`, `deploy/setup.sh` |
| Supply chain: every GitHub Action pinned to a full commit SHA; both .NET base images, the default MySQL and cloudflared images of `deploy/compose.yml` and the workflows' MySQL service pinned by digest; CI refuses a tag alone in any of these places | `.github/workflows/*.yml`, `Dockerfile`, `deploy/compose.yml`, `scripts/lint-deploy.sh` |
| Database credentials in scripts: `backup.sh`, the restore drill's bookkeeping and the runbooks' SQL helpers pass the root password from `.env` to the db container on stdin (`db_root`), never as a command-line argument other users of the shared server could read in the process list | `deploy/backup.sh` |
| Backups: root-only folder, optional AES-256-CBC + PBKDF2 encryption, SHA-256 per file, the Data Protection key ring saved with every dump (copied off-site only when encrypted), restore drill in an internal-network container with a random password | `deploy/backup.sh`, `deploy/restore-drill.sh` |

## Known gaps and residual risk

- **DataProtection keys** are persisted under `/data/keys` (`/opt/sideload/data/keys` on the server) and are not
  encrypted at rest there (Linux, no key-encryption certificate). `backup.sh` saves them next to every dump; without
  `BACKUP_PASSPHRASE` that archive sits unencrypted in the root-only backup folder and is not copied off-site, so a
  lost VM then means re-enrolling every MFA user ([runbooks.md, VM loss](runbooks.md#vm-loss)).
- **Pins need bumping by hand**: actions and base images are pinned (SHA/digest) but nothing proposes updates yet;
  security fixes in them arrive only when someone bumps the pin. Dependabot or Renovate would do it through reviewed
  pull requests. The runtime images in `deploy/compose.yml` (mysql, cloudflared) are pinned by tag and digest by
  default; an override through the `MYSQL_IMAGE` or `CLOUDFLARED_TAG` variable is pinned only when it carries
  `@sha256:<digest>` too.
- **No image signing or SBOM**: attestations are off because the server's containerd failed on them in another
  project. The image is identified by its commit tag only.
- **Backups are encrypted only when `BACKUP_PASSPHRASE` is set**, and AES-256-CBC is not authenticated encryption
  (integrity comes from the SHA-256 file and the `BackupHistory` row). After a rotation the previous passphrase stays
  in `.env` as `BACKUP_PASSPHRASE_PREVIOUS` (when set) so older backups remain restorable: rotating because of a leak
  does not protect the backups made with the leaked one ([runbooks.md, Credential leak](runbooks.md#credential-leak)).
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
