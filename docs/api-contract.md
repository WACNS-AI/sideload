# API contract

DTOs: `src/IPAHub.Contracts/PublicContracts.cs` and `AdminContracts.cs`. JSON camelCase, UTC ISO 8601, enums as strings.
Errors are RFC 9457 problem details (`application/problem+json`). Every response carries `X-Correlation-Id`.
The published version for API users is https://sideload.wacns.com/api-docs, rendered from the OpenAPI document
(`/api/openapi/v1.json`). Its summaries and response types stand next to each route (`.Doc<T>(…)`); parameters, access and
sections are described in `src/IPAHub.Host/Shared/ApiDocs.cs`. `ApiDocumentationTests` fails when a route or parameter has
no description. This file adds the rules behind the answers.
List endpoints return `Page<T>`: `?cursor=&limit=` (default 50, max 200), stable order with id tie-break. `GET /admin/sources` has its own limits and cursor, see its row.

## Public (`/api/v1`, anonymous, cacheable, rate-limited `public-read` unless noted)

| Method | Route | Returns | Notes |
|---|---|---|---|
| GET | /apps | Page&lt;AppSummary&gt; | `q, category, tag, source, modification, minOS, updatedWithin (days), minScore, verified, sort (updated\|name\|score\|created), order (asc\|desc)`; a non-empty `q` runs a full-text search and counts against the search budget, not the read budget (see Rate limits) |
| GET | /apps/{id} | AppDetail | 404 if not published; **307** to `/api/v1/apps/{targetId}` when the application was merged into a published one (see "Merged applications") |
| GET | /apps/{id}/variants | VariantDto[] | |
| GET | /apps/{id}/versions | Page&lt;VersionDto&gt; | `variant` filter |
| GET | /apps/{id}/sources | AppSourceDto[] | provenance |
| GET | /search | Page&lt;AppSummary&gt; | `q` required (FULLTEXT + exact bundle ID match first); every request counts against the search budget |
| GET | /categories | CategoryDto[] | |
| GET | /tags | TagDto[] | top 200 |
| GET | /sources | Page&lt;SourceSummary&gt; | `iconUrl` is the source's own icon, or that of its first published app with one; only approved, listed sources (never an unlisted one); `status, q, trust, sort` (`Name` by default, `EntriesDesc`, `EntriesAsc`); also `category` (a category slug: only sources with at least one published app in that category; unknown slug: 400) and the sorts `AppsDesc`, `AppsAsc` (by `publishedAppCount`, then id) and `ChangedDesc` (by `lastChangedAt`, newest first, nulls last, then id). See "Sources directory" |
| GET | /sources/summary | SourcesSummaryDto | `q, status, trust, category`, validated as for `/sources`. `total`: all public sources; `matching`: sources matching all four filters; `byStatus`, `byTrust`, `byCategory`: counts per value, each counted with the other three filters applied and its own left out. See "Sources directory" |
| GET | /sources/{id} | SourceDetail | |
| GET | /sources/{id}/health | SourceHealthDto | last 50 fetches, 7-day availability |
| GET | /sources/{id}/apps | Page&lt;AppSummary&gt; | the `/apps` filters except `source`; a non-empty `q` counts against the search budget |
| GET | /updates | Page&lt;UpdateDto&gt; | newest first; `category, days` |
| GET | /statistics | StatisticsDto | |
| GET | /status | StatusDto | also served as `/status.json`; `Cache-Control: public, max-age=60`. `StatusDto.commit` is the running build's commit (`APP_COMMIT`, null when unset; also in `/health/ready`). 503 problem details with `status: "down"`, `database: "down"`, `generatedAt` and `commit` when the database is unreachable (no stale figures) |
| GET | /publications | PublicationDto[] | last 20 |
| GET | /repositories | RepositoryLinkDto[] | every file of the current publication with its URL |
| POST | /sources/submit | 202 SubmitSourceResponse | policy `submit`; creates a DiscoveryCandidate (never a source). See "Source submissions" |
| POST | /reports | ReportResponse | policy `submit` |
| GET | /custom/{installer}.json | installer JSON | `categories, limit (≤1000), updatedWithin, minScore, sort (updated\|name\|score), sources, verified`; policy `custom-repo`; the same filters in the canonical path form `/custom/{installer}/{filters}.json` (the query form keeps working); GET and HEAD; 200 and 304 answers carry `X-Entries` (app entries written to this output) and `Access-Control-Expose-Headers: X-Entries, X-Generation`. See "Custom repository routes and headers" |

Only published listings are visible (same eligibility as exports: `PublicationPolicy`).

**Unlisted sources are never shown here.** The public API never returns an unlisted source, its listings, its apps
(when no listed source lists them too) or counts that include it. `GET /sources/{id}`, `/sources/{id}/health` and
`/sources/{id}/apps` answer for the id of an unlisted source exactly as for an id that does not exist. The only way out
for an unlisted source's apps is its private feed (see "Private feed route"). Design:
[docs/design/unlisted-sources.md](design/unlisted-sources.md).

### Source submissions (POST /sources/submit)

SubmitSourceRequest `{ url, note?, contact?, rightsConfirmed }`; `url` must be an absolute https URL to a public host,
`rightsConfirmed` must be true (400 problem details otherwise).

- **202** SubmitSourceResponse `{ candidateId, state, message }` for a new URL **and** for a repeated submission of the
  same URL (the existing candidate's id is returned; nothing is queued twice). `state` is always `Received` and
  `message` is always the same sentence, whatever happened to an earlier submission: the candidate's internal review
  state (approved, rejected, duplicate) is never revealed. The URL of a source that is not public (pending,
  quarantined, blocked, retired, unlisted) is answered the same way.
- **409** problem details ("Already listed") only when the URL, or an alias of it, is a source the public `/sources`
  directory already lists.
- **400** (parameter `url`) for a private feed address: a URL that carries a feed token (`ihf_` and 9 or more hex
  characters, as written or percent-decoded), whatever its host. The same URL is refused by `POST /admin/sources`
  (400 "The URL is a private feed address; it cannot be a source."), by `POST /admin/candidates/{id}/approve` (409, same
  message) and skipped by discovery.
- 429 after 5 submissions per hour per client network (policy `submit`).

### AppSummary and AppDetail times

`updatedAt` is the newest release time among the application's **published** listings: per version the upstream
release date, or the time the version was first seen when the source gives none (`Versions.UpdateKey`). It is the key
of `sort=updated` and of the `updatedWithin` filter, so the three always agree, and it never moves because of a listing
that is not published (an unapproved source, an excluded or taken-down listing). It is not the time the catalog row was
last written. `latestVersion` and `latestReleaseDate` belong to the version the exports list first: the highest one a
publisher-verified source links (unless that link is known to be broken), or the highest published one when there is none
(`latestReleaseDate` is null when the upstream gave no date). `createdAt` (AppDetail) is when the
application first entered the catalog.

### Sources directory (GET /sources, GET /sources/summary)

Additions for the Sources directory (design: `docs/design/sources-discovery.md`). Existing parameters, sorts and fields
are unchanged.

`GET /sources`:

- `category=<slug>`: only sources with at least one published app in that category (`games`, `apps`, `emulators`,
  `utilities`, `developer-tools`, `unknown`). Unknown slug: 400, parameter `category`.
- `sort`: `Name` (default), `EntriesDesc`, `EntriesAsc` (by `entryCount`, then id), `AppsDesc`, `AppsAsc` (by
  `publishedAppCount`, then id), `ChangedDesc` (by `lastChangedAt`, newest first, nulls last, then id). Each sort has
  its own cursor namespace: a cursor from another sort is a 400.

SourceSummary gains the fields below after `qualitySamples`, in this order. The API always fills them; clients treat a
missing or null value as unknown. `SourceDetail.source` carries the same fields (`SourceDetail.consecutiveFailures`
existed before and is unchanged).

| Field | Type | Meaning |
|---|---|---|
| `lastFetchAt` | time, nullable | last fetch attempt, success or failure; null = never attempted |
| `consecutiveFailures` | integer, nullable | consecutive failed fetches (the failure streak) |
| `rights` | string, nullable | RightsState name; `Permitted` for every public source |
| `publishedAppCount` | integer, nullable | distinct published apps (merge-resolved) listed by this source under `PublishedFilter`; equals the item count of `/sources/{id}/apps` |
| `categories` | SourceCategoryCount[], nullable | SourceCategoryCount `{ slug, name, appCount }`: only categories with `appCount` > 0, in category display order (`Categories.SortOrder`), e.g. `[{ "slug": "games", "name": "Games", "appCount": 12 }]` |

`GET /sources/summary?q=&status=&trust=&category=` has the same validation as `/sources` and returns SourcesSummaryDto
`{ total, matching, byStatus, byTrust, byCategory, catalogRevision }`. The three lists hold FacetCount `{ key, count }`.

- `total`: all public sources. `matching`: sources matching all four filters (the total of the `/sources` list).
- `byStatus`: keys `Active`, `Degraded`, `Offline` (always all three), counted with `q`, `trust`, `category` applied.
- `byTrust`: keys `PublisherVerified`, `CommunityReviewed`, `Unreviewed`, counted with `q`, `status`, `category`.
- `byCategory`: every category slug in display order (zero counts included), counted with `q`, `status`, `trust`.
- `catalogRevision`: the catalog revision, as in `Page<T>`.

Each list is counted without its own filter, so a count is the number of sources the list would show if that value
were chosen with the other filters kept.

### Source numbers

Three numbers describe a source. Each measures something different and none is derived from another.

| Number | Where | Meaning |
|---|---|---|
| Upstream entries | `entryCount` (SourceSummary) | Entries parsed from the publisher's feed at the last applied fetch |
| Published apps | `publishedAppCount` (SourceSummary) | Distinct apps Sideload lists from this source under the public listing rule (`PublishedFilter`), merged applications counted under their target. Equals the item count of `/sources/{id}/apps` |
| Feed entries | `X-Entries` header of a `/custom/…` answer | App entries written to that one installer file, after the exporter's own rules. Equals the length of the entry array(s) in the body |

Why they can differ:

- **Upstream entries and published apps.** `entryCount` counts what the publisher's file holds. `publishedAppCount`
  counts distinct applications after the public listing rule and after merges, so an entry that is not published, or
  several entries that belong to one application, make the two differ.
- **One preferred link per version.** The catalog snapshot the feeds are built from holds one download link per
  version, the preferred one (`ExportFilter.SourceIds`). A feed filtered by `sources` keeps only the versions whose
  preferred link comes from one of those sources. An app the source lists is therefore missing from that feed when
  another source's link is the preferred one for every version of it.
- **The Offline freshness window applies to exports only.** The listings of an Offline source leave the exports when
  its last successful fetch is older than `Catalog:OfflineFreshnessDays` (`CatalogReader.OfflineFresh`). The public
  API does not apply that window (`PublishedFilter`): such a source keeps its apps and its `publishedAppCount` in the
  API while a feed has no entries from it. This is an exception to "same eligibility as exports" above. It was found
  by reading the SQL, not by a test.
- **Each format's own rules.** AltStore and SideStore keep one entry per bundle ID. Formats that need dates drop
  undated listings. `limit` (1000 by default) caps every `/custom` output. See docs/compatibility.md.
- **Publication time.** Feeds are built from the current publication, the API reads the live catalog, so a feed can
  lag until the next publication.

A client that needs the number of entries in a feed reads `X-Entries` from that feed (a `HEAD` is enough). It does not
estimate it from `entryCount` or `publishedAppCount`.

### Variant, download and provenance fields (app endpoints)

All are optional trailing fields; existing fields are unchanged.

| DTO | Field | Type | Meaning |
|---|---|---|---|
| VariantDto (after `versionCount`) | `bundleId` | string, nullable | bundle id of the application that owns the variant |
| VariantDto | `channel` | string, nullable | null = not stated. Only `Beta` is produced today. Clients show only `Beta`, `Nightly`, `Stable`; a variant without a channel is never called stable |
| VariantDto | `sourceIds` | integer[], nullable | public sources with a published listing of this variant, ascending. A listing of the same application whose files are all files of this one is not returned as a variant of its own; its sources are included here |
| VariantDto | `verifiedSourceIds` | integer[], nullable | the subset for which `PublicationPolicy.IsVerified` holds (publisher-verified trust and verified provenance: provenance only) |
| DownloadDto (after `lastCheckedAt`) | `sourceTrust` | string, nullable | TrustState name of the link's source |
| DownloadDto | `preferred` | boolean, nullable | true for the one link per version the export rule chooses under the current catalog. A published generation can lag: a feed keeps the link chosen when it was published until the next publication |
| AppSourceDto (after `absent`) | `status` | string, nullable | SourceStatus name |
| AppSourceDto | `variantIds` | integer[], nullable | variants of this app the source lists, ascending |

`VersionDto.downloads` order: the preferred link first, then links of publisher-verified sources that are not known to be broken, available links, source id, id.

### Merged applications (GET /apps/{id})

`GET /api/v1/apps/{id}` for an application merged into a published one answers **307** to `/api/v1/apps/{targetId}`.
A client that follows redirects (`fetch` does) receives the target's AppDetail, whose `id` is the target's. Otherwise
404 as before. The sub-resources (`/versions`, `/sources`, `/variants`) do not redirect: call them with the `id` of
the detail body.

### Custom repository routes and headers

Two routes serve the same output, both for GET and HEAD and both under the `custom-repo` policy:

- `/custom/{installer}.json?categories=&limit=&updatedWithin=&minScore=&sort=&sources=&verified=`: the query form.
- `/custom/{installer}/{filters}.json`: the path form, with the same names, values and rules as `name=value` pairs
  separated by `_`, e.g. `/custom/sidestore/limit=1000_sources=12.json`. A query string on a path-form URL is a 400.
  The canonical spelling writes the names in the order `categories`, `limit`, `minScore`, `sort`, `sources`,
  `updatedWithin`, `verified`, with `limit` always written, `verified` only when true and `sort` only when it is not
  the default `updated`; it is the URL sent in the
  `Link: <…>; rel="canonical"` header of both forms for every format, and written as `sourceURL` in the formats that
  have that field (all except Scarlet, whose document has no `sourceURL`).

Answers 200 and 304 carry `X-Entries: <int>` and `Access-Control-Expose-Headers: X-Entries, X-Generation`, next to the
existing `ETag`, `X-Generation` and `Access-Control-Allow-Origin: *`. `X-Entries` is the number of app entries actually
written to this output, after the exporter's own rules: it equals the length of the entry array(s) in the body (see
"Source numbers"). Filters, validation and caching are described in docs/compatibility.md, "Custom repositories".

### Private feed route (unlisted sources)

An **unlisted** source (`visibility: Unlisted`, see "Unlisted sources and private feeds" under Admin) exports its apps
only through a secret per-source address that the operator hands out:

| Method | Route | Returns | Notes |
|---|---|---|---|
| GET, HEAD | /private/{token}/{installer}.json | installer JSON | anonymous; policy `private-feed`; **not in the OpenAPI document**; `installer` is one of the seven installer keys (`altstore`, `sidestore`, `livecontainer`, `feather`, `esign`, `ksign`, `scarlet`) |

`{token}` is `ihf_` followed by 64 lower-case hexadecimal characters. A presented token is lower-cased before it is
checked, and it is looked up by its SHA-256 hash only. A query string is ignored.

| Case | Answer |
|---|---|
| Valid token of an Unlisted source that is approved (Active, Degraded or Offline), not quarantined or blocked, with rights `Permitted`; known installer | **200**, `Content-Type: application/json; charset=utf-8`, the installer's export of this source's own listings. It can hold zero apps (first fetch pending, Offline past `Catalog:OfflineFreshnessDays`, everything taken down). HEAD: the same headers and `Content-Length`, no body |
| Malformed token; unknown, revoked or rotated-away token; source no longer Unlisted; source that fails the rights rule (not approved, quarantined, blocked, rights not `Permitted`); unknown installer | **404**, one constant answer for every case: `Content-Type: application/problem+json`, body exactly `{"type":"about:blank","title":"Not found","status":404}` |
| Over the request budget, or the client network's failed-lookup budget is used up | **429**, `Content-Type: application/problem+json`, `Retry-After` (seconds), body exactly `{"type":"about:blank","title":"Too many requests","status":429}`, whatever the token |

The body of a 200 is the same format as the public files of that installer (docs/compatibility.md), with a per-source
identity: `name` is the source's name, `identifier` is `{Publication:RepositoryIdentifier}.private.{sourceId}.{installer}`
and `sourceURL` (in the formats that have one; Scarlet has none) is the private URL itself,
`{Publication:BaseUrl}/private/{token}/{installer}.json`. It never names a `/repo.*.json` or `/custom` URL. The app
entries prefer what the source itself stated (name, developer, description, icon, screenshots, release date, minimum
OS, changelog). Nothing is cached: a rotation, a revoke, a visibility or rights change, a takedown and a new
observation take effect on the next request.

Headers on **every** response whose path is under `/private`, whatever the status or method (200, 404, 405, 429, 500):
`Cache-Control: private, no-store`, `X-Robots-Tag: noindex, nofollow`, `Referrer-Policy: no-referrer`. Never on these
responses: `Access-Control-Allow-Origin` (no CORS), `Link`, `ETag`, `Last-Modified`, `X-Generation`, `X-Entries`, or
`public` in `Cache-Control`.

Rate limits, per client network (`RateLimits.ClientNetwork`: an IPv4 address on its own, an IPv6 address by its /64;
never keyed by the token, and no `quota.high` bucket):

| Budget | Default | Configuration key |
|---|---|---|
| Requests to the route (policy `private-feed`) | 60 per minute | `RateLimits:PrivateFeedPerMinute` |
| Failed lookups (every 404 of the route) | 20 per window | `RateLimits:PrivateFeedFailuresPerWindow` |
| Length of that window | 10 minutes | `RateLimits:PrivateFeedFailureWindowMinutes` |

Once a network has used up its failed lookups, every request of that network to the route is answered 429 before
any token is looked at, until the window ends, so the answer says nothing about a token. A lookup in progress holds one
unit of its network's failed-lookup budget until it ends (a 404 keeps it as a failure, a 200 gives it back), so a
network's concurrent lookups are capped at its remaining budget: a request with a valid token can get the 429 with
`Retry-After: 1` while other lookups from the same network are running. The three keys are read at
start-up, have these code defaults and are not in `appsettings.json` (README, "Configuration").

### Rate limits

Fixed one-minute windows unless noted, per client: an API key with the `quota.high` scope gets its own, larger bucket;
everyone else is counted by client network, the address cloudflared reports (`ForwardedHeaders:KnownNetworks`): an
IPv4 address on its own, an IPv6 address by its **/64**, so rotating addresses inside one IPv6 assignment does not buy
fresh buckets (`RateLimits.ClientNetwork`). An exceeded limit is a 429 problem details response with `Retry-After`.

| Budget | Requests per client | `quota.high` key | Used by |
|---|---|---|---|
| read (`public-read`) | 300 / min | 3000 / min | every public GET without a full-text search |
| search (`public-read` with a full-text query) | 60 / min | 600 / min | `/search`, and `/apps` and `/sources/{id}/apps` with a non-empty `q`: one shared budget |
| `custom-repo` | 30 / min | 300 / min | `/custom/{installer}.json` and `/custom/{installer}/{filters}.json`, GET and HEAD |
| `submit` | 5 / hour | 5 / hour | `POST /sources/submit`, `POST /reports` |
| `login` | 10 / 15 min | 10 / 15 min | `POST /auth/login`, `POST /auth/password`: one shared budget |
| `private-feed` | 60 / min | 60 / min (no separate bucket) | `/private/{token}/{installer}.json`, GET and HEAD; plus the failed-lookup budget (see "Private feed route") |

Sign-in lockout is separate from the `login` rate limit and is counted per account **and client network**, with
coarser networks than the rate limits: IPv4 /24, IPv6 /64 (`LoginNetwork`, `LockoutPolicy`). After 5 consecutive
failures from one network, that network is locked out of that account for 15 minutes, doubling per further failure up
to 24 hours; other networks can still sign in. 20 failures across all networks within 24 hours restrict the account:
a network that failed recently and has not signed in within 90 days then needs the password and a TOTP code in the
same request (it never gets `mfa_required`, which would confirm the password; the admin sign-in form therefore always
shows an optional code field and sends `totpCode` only when one was typed). A locked
or restricted attempt gets the same `401 invalid_credentials` as a wrong password. A successful sign-in clears the
account counter and its own network's counter. A wrong current password at `POST /auth/password` counts as a failed
sign-in, and a locked network cannot change the password either. Out of band: `--unlock-user <name>` (docs/runbooks.md).

## Auth (`/api/v1/auth`)

All auth DTOs are in `AdminContracts.cs` (namespace `IPAHub.Contracts.Admin`). Responses carry `Cache-Control: no-store`.

| Method | Route | Body → returns | Notes |
|---|---|---|---|
| GET | /auth/csrf | → CsrfTokenDto `{ token }` | also sets the antiforgery cookie; 400 over plain HTTP when that cookie is configured HTTPS-only |
| POST | /auth/login | LoginRequest `{ userName, password, totpCode? }` → LoginResponse `{ success, mfaRequired, error, mustChangePassword }` | **200** with `success: true` and the session cookie (`mustChangePassword: true` when the account must choose a new password first, see below); **401** with `success: false` and `error` from LoginErrors on any refused sign-in; 400 problem details for a malformed body; 429 when rate-limited (policy `login`); lockout after repeated failures |
| POST | /auth/logout | → 204 | ends the session server-side: rotates the user's security stamp, so every session of that user, including a copied cookie, is refused at its next re-validation (`Security:RevalidateSeconds`, default 60 s). Signs the user out everywhere. 204 also for API keys and anonymous callers (nothing rotated). Cookie sessions also end `Security:MaxSessionHours` (default 24) after sign-in however actively they are used |
| GET | /auth/me | → MeDto `{ id, userName, roles, mfaEnabled, csrfToken, scopes, mustChangePassword }` | 401 when signed out; for API keys `id` is 0, `roles` is empty, `scopes` lists the key's scopes, `csrfToken` is empty and `mustChangePassword` is false; for users `scopes` is empty |
| POST | /auth/password | ChangePasswordRequest `{ currentPassword, newPassword, totpCode? }` → **200** MeDto (with a fresh `csrfToken`) | any role, **cookie sessions only** (API keys: 403); CSRF-protected; rate limit `login`. The current password is checked like a sign-in: a wrong one is **400** `code: invalid_current_password` and counts toward the sign-in lockout (a locked network gets the same answer even with the right password). The account-wide soft limit applies too: while the account is restricted after a distributed guessing attack, a network that failed recently and is not known gets that answer without the password being evaluated unless MFA is on and a code is sent (a wrong code then gets the same answer), so a stolen session cookie gives no more guesses than the sign-in form. With MFA on, `totpCode` is required and single-use like at sign-in: missing, wrong or replayed is **400** `code: invalid_code`. A new password that breaks the policy is **400** `code: weak_password` with the reason in `detail` (checked after the current password, so a wrong current password always counts, but before the code, so the same code can be sent again with a corrected password; while the account is restricted it is checked after the code). On success: the hash is replaced, the security stamp rotated (**every other session** of the user ends at its next re-validation), `mustChangePassword` and the sign-in counters and locks cleared, and the caller's own cookie re-issued with the new stamp, so the caller stays signed in. **401** (and the cookie is cleared) when the session was already revoked but not yet re-validated (its security stamp was rotated by a sign-out, an owner reset or disable, an MFA change or reset, or another password change), including when that happens while the request runs: such a session can neither change the password nor take over the new stamp. Audited `user.password_changed` (actor = the user, no password) |
| POST | /auth/mfa/setup | MfaSetupRequest `{ password }` → MfaSetupDto `{ secret, otpAuthUri }` | signed-in users only; 409 when MFA is already on; 400 when the password is missing or wrong (a wrong password counts toward the sign-in lockout); audited `auth.mfa.setup` (no secret). Issuer: `Security:TotpIssuer` (default "Sideload by WACNS") |
| POST | /auth/mfa/enable | MfaEnableWithPasswordRequest `{ password, code }` → 204 | 409 when MFA is already on or no setup is in progress; 400 when the password or code is missing, the password is wrong (counts toward the lockout) or the code is wrong; other sessions of the user end |
| POST | /auth/mfa/disable | MfaDisableRequest `{ password, code }` → 204 | 400 when the password or code is wrong, 409 when MFA is off |

### Must change password at next sign-in

`Users.MustChangePassword` is set when an owner creates a user or resets **another** user's password, and cleared by the
user's own `POST /auth/password`. The bootstrap `owner` account (created or re-armed from `Admin:InitialPassword`) never
gets it: whoever set that secret already knows the password. Sign-in still succeeds (`LoginResponse.mustChangePassword`
is true), but while the flag is set a **cookie session** may only call `GET /auth/me`, `GET /auth/csrf`,
`POST /auth/password` and `POST /auth/logout`. Every other `/api/v1/admin/*` and `/api/v1/auth/*` call, MFA setup
included, answers **403** problem details with `code: password_change_required` (`PasswordChangeGate`, server-side; the
session carries the flag as a claim issued at sign-in and refreshed at every re-validation). API keys are not affected.
The admin UI sends such a session to `/admin/account.html`.

## Admin (`/api/v1/admin`, cookie or API key with admin scope; mutations need `X-CSRF-Token` for cookie auth and a `reason`)

| Method | Route | Policy | Body / returns |
|---|---|---|---|
| GET | /admin/overview | admin.read | AdminOverviewDto |
| GET | /admin/sources | admin.read | AdminSourcePageDto `{ items, nextCursor, total, catalogRevision }` `q, status, trust, rights, visibility` (`Listed` or `Unlisted`; another value: 400 "Unknown visibility."), `limit` (1–1000, default 200), `cursor`, `order` (`asc` by id, the default, or `desc`). Unlike the other lists, `nextCursor` is the id of the last item (null on the last page) and `total` counts every source that matches the filters. `offset` is refused with 400. `Cache-Control: no-store` |
| POST | /admin/sources | admin.operate | CreateSourceRequest → 201 AdminSourceDto (always PendingApproval, rights Unknown; optional `settingsJson`; optional `visibility`, default `Listed`, another value: 400 "Unknown visibility.") |
| GET | /admin/sources/{id} | admin.read | AdminSourceDto (includes `settingsJson`) |
| PATCH | /admin/sources/{id} | admin.operate | UpdateSourceRequest → AdminSourceDto (null fields unchanged; `settingsJson: ""` or `"{}"` clears; optional `visibility`: a change runs the transition described under "Unlisted sources and private feeds"; another value: 400 "Unknown visibility.") |
| POST | /admin/sources/{id}/feed-token | admin.owner | ReasonRequest → 200 PrivateFeedCreatedDto with `Cache-Control: no-store`: creates the private feed token, or rotates it when one exists. The only answer that ever carries the token. 400 bad reason; 404 "Source {id} not found."; 409 "Only an unlisted source can have a private feed." No API key can call it |
| POST | /admin/sources/{id}/feed-token/revoke | admin.operate | ReasonRequest → 200 AdminSourceDto (`privateFeed` null). 400 bad reason; 404 "Source {id} not found."; 409 "Source {id} has no private feed token." |
| POST | /admin/sources/bulk | admin.operate | BulkSourceRequest → BulkResultDto (action: SourceBulkActions) |
| POST | /admin/sources/bulk-update | admin.operate | SourceBulkUpdateRequest `{ filter, set, reason, dryRun, expectedCount }` → SourceBulkUpdateResultDto. `filter` and `set` each take at least one of `status`, `rights`, `verificationStatus` (a TrustState; `Verified` means `PublisherVerified`) and `published` (the visibility: `true` is `Listed`, `false` is `Unlisted`; the other publication rules still apply); any other field is a 400. `dryRun` is true unless sent as false and changes nothing: `{ matched, wouldUpdate, notAllowed, byStatus, byRights, byVerificationStatus }`. A real run needs `expectedCount` and answers `{ matched, updated }`; 409, with nothing changed, when `expectedCount` is not the current `matched` or when a matched source cannot move to the requested status (`notAllowed`). Sources already in the target state are skipped. Rules, side effects and the `source.update` audit row per source are those of PATCH, plus one `source.bulk-update` row. Applied in transactions of 200 sources |
| POST | /admin/sources/{id}/refresh | admin.operate | ReasonRequest → 202 QueuedView |
| GET | /admin/sources/{id}/history | admin.read | AdminFetchSampleDto[] `limit` (1–500, default 100), newest first: the public FetchSampleDto fields plus `contentHash` (64 lowercase hex characters of the document received, null when none or unknown). On a `suspicious_shrink` row `entryCount` is the listing count of the rejected document. The public source health API never carries the hash |
| POST | /admin/sources/{id}/accept-shrink | admin.owner | AcceptShrinkRequest `{ contentHash, reason }` → ShrinkAcceptanceDto `{ sourceId, contentHash, fetchQueued }`. Accepts the suspicious shrink of exactly the document with that hash (from the history row): its next fetch is applied. `fetchQueued` is true when a fetch was queued at once (approved, polled sources); otherwise it applies at the next fetch. 400 for a malformed hash or reason, 404 for an unknown source. Audited as `source.accept_shrink` |
| GET | /admin/candidates | admin.read | Page&lt;CandidateDto&gt; `state` |
| POST | /admin/candidates/{id}/approve | admin.operate | ApproveCandidateRequest → AdminSourceDto (trust: ApprovalTrustStates, empty means Unreviewed; Quarantined and Blocked are refused; optional `visibility`, default `Listed`, another value: 400 "Unknown visibility."; a source approved as Unlisted is never public) |
| POST | /admin/candidates/{id}/reject | admin.operate | RejectCandidateRequest |
| GET | /admin/catalog/apps/{id} | admin.read | AdminCatalogAppDto: any application, published or not, with every variant, eligibility counts and sources |
| POST | /admin/catalog/moderate | admin.moderate | ModerationRequest → ModerationResultView (targetType: ModerationTargetTypes, action: ModerationActions) |
| POST | /admin/catalog/merge | admin.moderate | MergeApplicationsRequest → AdminApplicationView (the merged application) |
| POST | /admin/catalog/unmerge | admin.moderate | UnmergeApplicationRequest `{ applicationId, reason }` → AdminApplicationView; `applicationId` is the application that was merged away; 409 if it is not merged |
| POST | /admin/catalog/split | admin.moderate | SplitApplicationRequest → AdminApplicationView (the new application; a split of a placeholder is a placeholder, `unlistedOnly: true`) |
| PATCH | /admin/catalog/apps/{id} | admin.moderate | CorrectApplicationRequest → AdminApplicationView |
| PATCH | /admin/catalog/variants/{id} | admin.moderate | UpdateVariantRequest → AdminVariantView |
| GET | /admin/reports | admin.read | Page&lt;ReportDto&gt; `state` (ReportStates), `kind` (ReportKinds) |
| POST | /admin/reports/{id}/resolve | admin.moderate | ResolveReportRequest (state: ReportStates.Closed) → ReportDto; 409 if not Open |
| GET | /admin/downloads | admin.read | Page&lt;DownloadHealthDto&gt; `state` |
| GET | /admin/app-files | admin.read | Page&lt;AppFileDto&gt; `state` (AppFileState), `source` (source id), `signs` (true: only files that look copied or modified): every app file found in GitHub and GitLab releases, with what became of it and why; `sign` is what looks copied or modified, also on a listed app |
| POST | /admin/app-files/{id}/decision | admin.operate | DecideAppFileRequest `{ approve, reason }` → AppFileDto. Holds for every file of that app in the source, which is read again at once; 409 for the source's own app or a file without a known app |
| GET | /admin/publications | admin.read | PublicationDto[] |
| GET | /admin/publications/{id}/files | admin.read | PublicationFileDto[] |
| GET | /admin/publications/pin | admin.read | PublicationPinDto `{ pinned, publicationId, generation, pinnedAt, pinnedBy }`: the rollback pin; when not pinned only `pinned` (false) is set, the rest null |
| POST | /admin/publications/generate | admin.publish | ReasonRequest → 202 QueuedView. Marks the catalog dirty and queues a publication even when nothing changed; also **ends a rollback pin** (audited `publication.generate` with the pinned id): fix forward, then generate |
| POST | /admin/publications/{id}/rollback | admin.publish | ReasonRequest → RollbackView `{ publication, republishQueued, pin }`: restores that generation and **pins** it (`pin` is the PublicationPinDto of the new pin); `republishQueued` is always false (a rollback never queues a publication). 404 unknown publication; 409 problem details when the rollback is refused (see "Publication rollback and pin") |
| POST | /admin/publications/unpin | admin.publish | ReasonRequest → 202 QueuedView: removes the rollback pin, marks the catalog dirty and queues a publication now, so the live catalog is published again. Audited `publication.unpin` (before: pinned id, time, actor). 400 without a reason; 409 when publication is not pinned |
| GET | /admin/jobs | admin.read | Page&lt;JobDto&gt; `state, type` |
| POST | /admin/jobs/{id}/retry, /admin/jobs/{id}/cancel | admin.operate | ReasonRequest |
| GET | /admin/audit | admin.read | Page&lt;AuditDto&gt; `actor` (exact), `action` (prefix: `catalog.` lists every catalog action), `targetType` (exact), `targetId` (exact), `from`, `to` (UTC ISO 8601) |
| GET | /admin/incidents | admin.read | IncidentDto[] `state` (IncidentStates), `limit` (1–500, default 200); open first |
| POST | /admin/incidents/{id}/resolve | admin.operate | ReasonRequest |
| GET | /admin/publications/compare | admin.read | PublicationCompareDto: per-file differences between publications `from` and `to` (both required ids); 409 when a generation is no longer on disk |
| GET | /admin/settings | admin.read | SettingsPageDto: every setting with its value, limits and version, and whether a restart is pending |
| PUT | /admin/settings | admin.settings | SaveSettingRequest `{ key, value, expectedVersion, reason }` → SettingDefinitionDto; 409 when `expectedVersion` is not the stored version; 403 for an API key when the setting has `ownerOnly` |
| POST | /admin/settings/reset | admin.settings | ResetSettingRequest `{ key, expectedVersion, reason }` → SettingDefinitionDto: back to the default; 403 as above |
| POST | /admin/system/restart | admin.owner | RestartRequest `{ reason }` → 202 RestartResponse |
| GET/POST/PATCH | /admin/users, /admin/users/{id} | admin.owner | UserDto (`mustChangePassword`: a change is pending), CreateUserRequest, UpdateUserRequest. Passwords follow the password policy (400 `code: weak_password`). **Creating** a user, and **resetting another user's password** (`newPassword`), set `mustChangePassword`; a reset also rotates their stamp (all their sessions end). An owner resetting their **own** password here is not asked to change it again |
| POST | /admin/users/{id}/mfa/reset | admin.owner | ReasonRequest → 204: turns the user's MFA off, clears the active and pending TOTP secrets and rotates their security stamp (all their sessions end); for a lost authenticator or a lost Data Protection key ring. Audited `user.mfa.reset`. 400 without a reason, 404 unknown user, 409 for your own account (use /auth/mfa/disable) |
| GET/POST | /admin/apikeys; POST /admin/apikeys/{id}/revoke | admin.owner | ApiKeyDto, CreateApiKeyRequest (scopes: ApiKeyScopeNames) → 201 CreatedApiKeyDto (secret shown once). A key authenticates only while its creator is enabled and still an Owner; it carries no roles and is authorized by its scopes alone |
| GET | /admin/notifications/channels, /admin/notifications | admin.read | ChannelDto[] (the second address is the older one); never a secret |
| GET | /admin/notifications/channels/{id} | admin.read | ChannelDto |
| POST | /admin/notifications/channels | admin.owner | CreateChannelRequest → 201 ChannelDto |
| PATCH | /admin/notifications/channels/{id} | admin.owner | UpdateChannelRequest → ChannelDto (null fields unchanged) |
| DELETE | /admin/notifications/channels/{id} | admin.owner | `reason` query parameter → 204 |
| POST | /admin/notifications/channels/{id}/test | admin.owner | ReasonRequest → ChannelTestResultDto |
| GET | /admin/backups | admin.read | BackupDto[] |
| GET | /admin/github-tokens | admin.read | GitHubTokenDto[] (name, last four characters, last check, use; never the token) |
| POST | /admin/github-tokens | admin.owner | AddGitHubTokenRequest `{ name, token, reason }` → 201 GitHubTokenDto; 400 when GitHub refuses it or it has scopes or private access; 409 when already stored |
| POST | /admin/github-tokens/{id}/check | admin.owner | ReasonRequest → GitHubTokenDto |
| DELETE | /admin/github-tokens/{id} | admin.owner | `reason` query parameter → 204 |
| GET | /admin/telegram | admin.read | TelegramPageDto: the Telegram account, where files are kept, use, and the channels; never a secret |
| GET | /admin/telegram/channels/{id}/files | admin.read | TelegramFileDto[] (the newest 200 of source `id`, also before its approval); 404 when it is not a Telegram source |
| POST | /admin/telegram/sync | admin.operate | → 202 QueuedView; looks at every channel now |
| POST | /admin/telegram/sign-in | admin.owner | StartTelegramSignInRequest `{ apiId, apiHash, phone, reason }` → TelegramSignInDto `{ next }`: `code`, `password` or `done`; 400 when Telegram refuses |
| POST | /admin/telegram/sign-in/continue | admin.owner | ContinueTelegramSignInRequest `{ value }` → TelegramSignInDto; the same `next` again means the value was wrong; 409 when no sign-in is open (10 minutes) |
| DELETE | /admin/telegram/sign-in | admin.owner | → 204; gives up an unfinished sign-in |
| POST | /admin/telegram/resume | admin.owner | ResumeTelegramRequest `{ reason }` → 204; ends the rest after repeated waits; 409 when there is none |
| GET | /admin/telegram/account/phone | admin.owner | TelegramPhoneDto `{ phone }`, the full number; the page itself has only `phoneHint`, such as `+973 •••• 78`; 404 when not known |
| DELETE | /admin/telegram/account | admin.owner | `reason` query parameter → TelegramSignedOutDto; 404 when none |
| GET | /admin/telegram/private-channels | admin.owner | TelegramPrivateChannelDto[] `{ url, title, protected, sourceId }`: the private channels the account has joined; add one with POST /admin/sources and its `url` (`https://t.me/c/{id}`); 409 when Telegram cannot be asked |
| POST | /admin/telegram/private-channels/join | admin.owner | JoinTelegramChannelRequest `{ link, reason }` → TelegramJoinDto `{ result, title, channel }` with `joined`, `already-joined` or `requested` (the channel's admins must accept the account; `channel` is null); 400 for a link that cannot be used; 409 when Telegram asks to wait |
| PUT | /admin/telegram/cloud | admin.owner | SaveTelegramCloudRequest `{ accountId, bucket, accessKeyId, secretAccessKey, publicBaseUrl, reason }` → TelegramCloudDto, after a test file was stored, read and deleted; 409 for another bucket while files are kept in it |
| DELETE | /admin/telegram/cloud | admin.owner | `reason` query parameter → 204; 404 when none; 409 while files are kept in it |
| PUT | /admin/telegram/channels/{id}/storage | admin.owner | SetTelegramChannelStorageRequest `{ storage, reason }` with `Telegram`, `Cloudflare`, `Both` or null (follow the setting `Telegram:Storage`) → 204; 409 when Cloudflare is not set up |
| GET | /admin/proxies | admin.read | ProxyPageDto: the stored outbound proxies (scheme, host and port; never a login), their last check and use, and the current or last run |
| POST | /admin/proxies/import | admin.owner | ImportProxiesRequest `{ text?, defaultScheme?, urls?, reason }` → 202 ProxyRunDto; checks each proxy and adds the working ones in the background. 409 while a run is going |
| POST | /admin/proxies/check, /admin/proxies/prune | admin.owner | ReasonRequest → 202 ProxyRunDto; prune also removes the ones that do not work. 409 while a run is going |
| POST | /admin/proxies/stop | admin.owner | → 204; ends the current run |
| DELETE | /admin/proxies, /admin/proxies/{id} | admin.owner | `reason` query parameter → 204; 409 while a run is going |

Status codes: 400 invalid input/filter, 401, 403, 404, 409 conflict, 429, 503.

Filters on admin lists are case-insensitive; an unknown filter value is a 400, never an empty list.

AdminApplicationView (merge, unmerge, split, correction) ends with `unlistedOnly` (bool, added later, false when absent):
the application is a placeholder that only unlisted sources list. A placeholder is never public and never a merge
target (409), and the first Listed source that lists it adopts it.

## Enum-like values

Every value below is a constant in `AdminContracts.cs`, mirrored in `wwwroot/admin/js/contract.js`. A unit test
(`AdminContractParityTests`) fails when the two, or the server-side source of a value, drift apart. Domain enums
(source status, trust, rights, format, modification, provenance, category, link, job, candidate and publication
states) are serialized by their C# names (`src/IPAHub.Domain/Enums.cs`).

| Constant class | Used in | Values |
|---|---|---|
| ModerationTargetTypes | ModerationRequest.TargetType | `observation` (a download link id: that version-source pair), `version`, `variant`, `application`, `source` (every listing of the source) |
| ModerationActions | ModerationRequest.Action | `exclude`, `include` (lifts exclude), `takedown` (queues a publication at once), `restore` (lifts takedown) |
| SourceBulkActions | BulkSourceRequest.Action | `enable`, `disable`, `quarantine`, `retire`, `refresh`, `set-rights`, `set-trust`, `set-visibility`. The three set actions take `value` (a RightsState, TrustState or SourceVisibility name); `set-rights` also takes `rightsEvidence`, required for `Permitted`. BulkResultDto.failed counts sources a set action could not change. |
| SourceVisibilities | AdminSourceDto.Visibility, `visibility` filter and request field | `Listed`, `Unlisted` (the C# enum `SourceVisibility`; a request without it means `Listed`) |
| ReportStates | ReportDto.State, `state` filter | `Open`, `Resolved`, `Dismissed`, `Duplicate`; ResolveReportRequest.State is one of the last three (ReportStates.Closed) |
| ReportKinds | ReportDto.Kind, `kind` filter | `abuse`, `correction`, `takedown`, `broken_link`, `other` |
| ReportTargetTypes | ReportDto.TargetType | `application`, `variant`, `version`, `source`, `download`; the moderation target is the same name, except `download` → `observation` |
| IncidentStates | IncidentDto.State, `state` filter | `Open`, `Resolved` |
| IncidentSeverities | IncidentDto.Severity | `Warning`, `Major`, `Critical` |
| BackupStates | BackupDto.State (deploy/backup.sh) | `Succeeded`, `Failed` |
| RestoreStatuses | BackupDto.RestoreStatus (deploy/restore-drill.sh) | `Passed`, `Failed`; null = never restore-tested |
| ApiKeyScopeNames | CreateApiKeyRequest.Scopes, ApiKeyDto.Scopes | `quota.high` (public rate limits only), `admin.read`, `admin.operate`, `admin.moderate`, `admin.publish`, `admin.settings`; every admin scope allows read, the other four each only their own policy (no scope includes another); keys carry no roles and never satisfy owner |
| NotificationChannelKinds | NotificationChannelDto.Kind | `Telegram`, `Discord` (stored names match case-insensitively and are reported in this spelling) |
| LoginErrors | LoginResponse.Error | `invalid_credentials`, `mfa_required` (send `totpCode`), `invalid_code` |
| AuthErrors | `code` extension of problem details | `invalid_current_password`, `invalid_code`, `weak_password` (POST /auth/password; `weak_password` also from the user admin routes), `password_change_required` (403 from the must-change gate) |
| PasswordRules | every new password | 12–256 characters, not blank, not the user name (case-insensitive); for POST /auth/password also not the current password |
| ListingEligibilities | AdminCatalogVariantDto.Eligibility / AdminCatalogSourceDto.Eligibility keys | `PendingReview`, `Eligible`, `Excluded`, `Absent`, `TakenDown` (every key present, zero included) |
| SourceSettingsKeys | keys of `settingsJson` | `bundleId`, `name`, `developer`, `iconUrl`, `category`, `modification`, `includePrereleases`, `assetPattern` |
| SettingValues | SettingDto.Value | `(hidden)` for secret-looking keys (containing secret, token, password, apikey, api_key, webhook, or ending in `key`) |

Incident kinds are produced by the operations checks and are informational: `source_failing`, `publication_stale`,
`disk_usage`, `dead_jobs`, `backup_stale`, `telegram_rest`.

### Publication rollback and pin

A rollback switches the live pointer back to an earlier generation and pins it, so the scheduler does not rebuild the
catalog that produced the bad export a minute later (`PublicationService.RollbackAsync`, `MySqlPublicationControl`).

- **The pin field.** `GET /admin/publications/pin` and `RollbackView.pin` report it as PublicationPinDto: `pinned`,
  and while pinned the `publicationId`, its `generation`, `pinnedAt` and `pinnedBy` (the admin who rolled back). It is
  stored as the system setting `Publication:PinnedGeneration` (value: the pinned publication id; also listed by
  `GET /admin/settings`). While it exists, the pinned publication is the `Current` one in `GET /admin/publications`, newer generations stay `Superseded`
  or `RolledBack`, and automatic publishing is held. A hand-edited value that is not a publication id pins nothing and
  is removed.
- **Ending the pin.** `POST /admin/publications/unpin` or `POST /admin/publications/generate` (both queue a
  publication). The pin is also released automatically when a takedown, an exclusion or a source revocation (rights
  revoked or restricted, quarantine, block) is recorded after the pinned generation was built (the scheduler then
  publishes the live catalog at once), or when the pinned publication is no longer current or its files are gone.
- **Rollback 409 cases** (problem details, nothing changes):
  - a takedown, an exclusion or a source revocation was recorded after the requested generation was built: an
    emergency takedown overrides rollback eligibility; restore a newer generation or fix forward;
  - a publication is being generated (the rollback waits up to 15 s for the publication lock): retry when it has finished;
  - the publication was never current (state `Building`, `Validated` or `Failed`) or its generation folder has been pruned;
  - no publication control is configured (never in the shipped host).

### Unlisted sources and private feeds

Design: [docs/design/unlisted-sources.md](design/unlisted-sources.md). An unlisted source is fetched, reviewed,
approved and moderated like any other source, but it never appears on a public surface (public API, search, counts,
the Sources directory, the static editions, `/sources.json`, `/custom`, the builder, `/g/{generation}`). Its apps are
exported only through `/private/{token}/{installer}.json` (see "Private feed route"), and only while it is approved
with rights `Permitted`: the rights rule is the same as for a listed source.

**AdminSourceDto** gains two trailing fields:

| Field | Type | Meaning |
|---|---|---|
| `visibility` | string | `Listed` or `Unlisted` (SourceVisibilities) |
| `privateFeed` | PrivateFeedInfoDto, nullable | `{ prefix, createdAt }` of the active token: `prefix` is its first 12 characters (`ihf_` and 8 hex characters), safe to show. Null when the source has no token. The token itself and its hash are never in this DTO |

**Request fields.** CreateSourceRequest, UpdateSourceRequest and ApproveCandidateRequest gain an optional trailing
`visibility` (`Listed` or `Unlisted`, case-insensitive). Left out or null: `Listed` on create and approve, unchanged
on update. An unknown value is a 400 "Unknown visibility.".

**POST /admin/sources/{id}/feed-token** (`admin.owner`; an API key never satisfies it), body ReasonRequest
`{ reason }`. In one transaction: the source must exist (404 "Source {id} not found.") and be Unlisted (409 "Only an
unlisted source can have a private feed."); a new token is generated (32 random bytes from the system CSPRNG, written
as `ihf_` + 64 lower-case hex characters) and its SHA-256 hash replaces any earlier hash in the same statement, so the
old address stops working when the call returns. The source does not have to meet the rights rule to get a token; the
address answers 404 until it does. 200 PrivateFeedCreatedDto, sent with `Cache-Control: no-store`:

```json
{
  "sourceId": 42,
  "token": "ihf_<64 hex characters>",
  "prefix": "ihf_1a2b3c4d",
  "createdAt": "2026-12-20T10:00:00Z",
  "rotated": false,
  "feeds": [
    { "installer": "altstore", "url": "https://<site>/private/ihf_.../altstore.json", "addLink": "altstore://source?url=https%3A%2F%2F..." },
    { "installer": "esign", "url": "https://<site>/private/ihf_.../esign.json", "addLink": null }
  ]
}
```

`rotated` is true when a token existed before. `feeds` has one entry per installer key, in the order `altstore`,
`sidestore`, `livecontainer`, `feather`, `esign`, `ksign`, `scarlet` (the example shows two). `url` is
`{Publication:BaseUrl}/private/{token}/{installer}.json`. `addLink` is `altstore://source?url=`,
`sidestore://source?url=` or `livecontainer://source?url=` followed by the percent-encoded URL; `feather://source/` or
`ksign://source/` followed by the raw https URL; null for ESign and Scarlet (copy the URL). This answer is the only
place the token or a token-bearing URL is ever returned: it is not stored, not audited, not logged, and cannot be
shown again. A lost token is replaced by rotating.

**POST /admin/sources/{id}/feed-token/revoke** (`admin.operate`), body ReasonRequest. Clears the token: the address
answers 404 from the next request. 404 "Source {id} not found."; 409 "Source {id} has no private feed token."; 200
AdminSourceDto with `privateFeed` null.

**Visibility changes** (`PATCH /admin/sources/{id}` with a different `visibility`), in the same transaction as the
rest of the update:

- Both directions: the catalog revision is bumped and the catalog marked changed, the source's parse fingerprint is
  deleted (its next fetch re-applies the document even when it is unchanged), and a fetch is queued when the source
  is polled (Active, Degraded, Offline, Validating).
- Listed → Unlisted: a publication is also queued at once (as for a takedown). When the source's rights are
  `Permitted`, its `PendingReview` listings become `Eligible` (only its private feed shows them; `Excluded` and
  `TakenDown` are untouched). After the commit the source's display fields and published tags are reconciled; the
  forced fetch repeats that. The public API hides the source at once; the static files, `/sources.json` and `/custom`
  follow at that publication; `/g/` and rollback treat it as a revoked source.
- Unlisted → Listed: the feed token is cleared (the audit `after` view carries `tokenRevoked: true`), the source's
  stated metadata is deleted, and its `Eligible` listings return to `PendingReview`. They become public only when the
  forced fetch is applied; granting rights in the same or a later request does not promote a listing whose
  application, variant or version so far only unlisted sources have seen. No time of the unlisted period is published:
  the first-seen times of its versions and links become the time of the change, its links' last check is cleared,
  its fetch history from before the change is deleted (`/sources/{id}/health` and the admin fetch log), its quality
  score is reset, and `SourceSummary`/`SourceDetail` give `createdAt` as the time of the change when the stored one is
  earlier and `lastChangedAt`, `lastSuccessAt` and `lastFetchAt` as null while they are earlier than it (the
  `ChangedDesc` sort uses the same value; the published `sources.json` leaves out such a `lastSuccessAt`).

**Audit** (target type `Source`, target id the source id; the views are stored as camelCase JSON):
`source.create` and `source.update` views carry `visibility` and `feedToken` (the token prefix or null).
`source.feed_token.create` and `source.feed_token.rotate` carry `before` = `{ prefix, createdAt }` of the replaced token
(null on create) and `after` = `{ prefix, createdAt }` of the new one; `source.feed_token.revoke` carries `before` =
`{ prefix, createdAt }` and `after` null. No audit row, log line, admin
view or other answer ever holds the token, its hash or a feed URL.

### Limits (AdminLimits)

Reason 3–1000 characters on every mutation; names at most 200; poll override 5–1440 minutes; setting values at most
4000 characters; page size default 50, max 200.

### Source settings (`settingsJson`)

The adapter settings of a source (`Sources.SettingsJson`, docs/formats/source-formats.md), sent and returned as a JSON
string. The admin API accepts only:

- a JSON object of at most 4096 UTF-8 bytes, each key at most once, keys exactly as in SourceSettingsKeys (case-sensitive);
- `bundleId`: a reverse-DNS bundle identifier; `iconUrl`: an absolute https URL; `category`: an `AppCategory` name;
  `modification`: a `ModificationType` name; `name`, `developer`, `assetPattern`: non-empty text of at most 200
  characters without control characters; `includePrereleases`: `true` or `false`. A null value is rejected (omit the key).

The stored form is normalized (keys in the order above, canonical enum spellings, canonical icon URL) and audited with
the icon URL redacted. `null` leaves the settings unchanged; `""` or `{}` clears them. The server does not require any
key; the admin UI requires `bundleId` and `name` when the format is `GitHubReleases` or `GitLabReleases`, because those adapters need them.

### AdminCatalogAppDto (GET /admin/catalog/apps/{id})

`mergedIntoId` is set when this application was merged into another (unmerge it with its own id); `mergedFromIds` lists
the applications merged into this one. Each variant counts its version-source observations by eligibility and reports
`publishableObservations` (Eligible observations on sources that pass PublicationPolicy's source rule). `publishable` is
true when the application is not merged away and at least one observation is publishable; download-link state is not
considered, so it is an indication, not a statement about the current publication files. Source URLs are redacted.

