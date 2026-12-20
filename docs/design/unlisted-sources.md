# Unlisted sources

Status: approved by the owner; this document is the design the release is built from.
Scope: one release, one pull request. Code name of the product in code stays `IPAHub`.

## 1. What it is

An **unlisted** source is fetched, reviewed, approved and moderated exactly like any other source, but it never
appears on a public surface: not in the public API, search, counts, the Sources directory, the static editions,
`/sources.json`, `/custom` feeds, the builder or `/g/{generation}`. Its apps can be exported only through a secret
per-source feed URL that the owner hands to people directly:

```
https://<site>/private/<token>/<installer>.json
```

Two rules hold everywhere:

- **Fail closed.** "Unlisted" is one more reason a source is *not publicly publishable*, inside the single public
  rule. Every existing public reader hides an unlisted source without being edited. A surface that was missed hides
  the source; it cannot leak it.
- **Rights are unchanged.** Unlisted changes visibility only. The secret feed exports only what would be exportable if
  the source were listed.

## 2. Model

| Thing | Where | Notes |
|---|---|---|
| `SourceVisibility { Unlisted = 0, Listed = 1 }` | `src/IPAHub.Domain/Enums.cs` | Stored as its name in `Sources.Visibility`; the column default and the default of `SourceRecord.Visibility` are `Listed`. The zero value is `Unlisted` on purpose (see section 3). |
| Feed token | `Sources.FeedTokenHash`, `FeedTokenPrefix`, `FeedTokenCreatedAt` | One active token per source. Only the SHA-256 hash is stored. |
| Stated listing metadata | table `SourceListingMetadata` (per source and variant), columns `VersionSources.StatedReleaseDate/StatedMinOS/StatedChangelog` | Written only while the source is Unlisted; read only by the private reader. |
| Placeholder flag | `Applications.UnlistedOnly`, `Variants.UnlistedOnly`, `Versions.UnlistedOnly` | 1 on a shared row that so far only unlisted sources created; it then holds nothing a source stated. |

There is still no source owner and no end-user account. "Private" means "whoever holds the URL".

## 3. The public rule (D1)

`PublicationPolicy` (`src/IPAHub.Domain/PublicationPolicy.cs`) becomes:

- `SourceMeetsRightsRule(status, trust, rights)`: today's rule (status Active/Degraded/Offline, trust not
  Quarantined/Blocked, rights `Permitted`).
- `SourceIsPublishable(status, trust, rights, visibility)` = rights rule **and** `visibility == Listed`. The
  three-argument form is removed, so every call site must pass a visibility or fail to compile.
- `SourceMayServePrivateFeed(status, trust, rights, visibility)` = rights rule **and** `visibility == Unlisted`.

Every copy of the rule gets the visibility condition (all read in the code at main `0d3fd8a`):

| Copy | File |
|---|---|
| SQL predicate of every public API query | `ReadModels/PublishedFilter.cs` (`Source`, used by `Listing`, `VersionPublished`, `AppPublished`, facets, status, submissions, `DisplayPublishable`) |
| Export snapshot: listing rows, in-code re-check, display provider, source directory, offline-expiry check | `Persistence/CatalogReader.cs` (lines 265-280, 141-143, 396-403, 455-463) |
| Writer: source state per batch, display provider, field suppliers, "a publishable source lists it", "another source lists the version" | `Persistence/CatalogWriter.cs` (154-160, 509-574, 738-778) |
| Published tags | `Persistence/ApplicationTagSync.cs` (97-109) |
| `/g/{generation}` and its conservative fallback | `Storage/VersionedGenerations.cs` (62-64, 73-85, 88-95) |
| Rollback and pin release | `Admin/PublicationControl.cs` (133-142) |
| Admin catalog "publishable" flags, "affects publication" | `Admin/AdminCatalogService.cs` (445, 525), `Admin/AdminSourceService.cs` (262-266) |
| Quality band changes that mark the catalog dirty | `Operations/QualityService.cs` (27, 75) |

Reading the visibility is fail-closed by construction: `EnumText.Parse` returns an enum's zero value for a missing or
unknown text, and the zero value of `SourceVisibility` is `Unlisted`. A query that forgets to select the column, or a
value the code does not know, therefore hides the source. A unit test pins `default(SourceVisibility) == Unlisted`.

Because the public snapshot is built with this rule, an unlisted listing is never in the published snapshot, the
static editions, `/sources.json`, `/custom` (which reads only that snapshot or the same reader), or any `/api/v1`
answer.

## 4. Shared rows (D6)

`Applications`, `Variants` and `Versions` rows are shared by all sources. Today even a source that may not publish
fills unknown version fields, creates applications under its own name, and sets a shared first-seen time. For an
unlisted source that is not acceptable. The mechanism has two halves.

### 4.1 An unlisted source writes nothing a public reader can show

Decided inside each batch transaction from the `Sources` row read `FOR SHARE` (the same read that already decides
rights), so a visibility change either commits before the batch or waits for it.

While the observing source is Unlisted the writer:

- creates a missing **application** as a placeholder: `Name` = the bundle id, no developer, subtitle, description,
  icon or category, `DisplaySourceId` NULL, `UnlistedOnly = 1`; it never runs display precedence, never updates an
  existing application's display fields, `LatestReleaseDate` or `UpdatedAt`, and never writes screenshots;
- creates a missing **variant** as a placeholder: empty `Label`, modification `Unknown`, provenance `Unverified`,
  `UnlistedOnly = 1`; never changes an existing variant;
- creates a missing **version** as a placeholder: no release date, minimum OS, changelog or metadata hash,
  `UnlistedOnly = 1`; on an existing version it only moves `LastSeenAt` (read by nothing public);
- creates no `Developers` and no `Tags` rows and holds no `ApplicationTagSources` rows (its earlier ones are removed);
- writes its **own** rows as today: `VersionSources` (eligibility, absence, moderation replay) and `DownloadLinks`
  (URL, size, claimed hash, retirement), so moderation, link checks and the grace period work unchanged;
- stores what it states: per variant in `SourceListingMetadata` (name, variant label, developer, subtitle, description,
  icon, category, modification, screenshots, tags) and per version on its own `VersionSources` row (release date,
  minimum OS, changelog).

The checks "a publishable source lists this application" and "another source lists this version" ignore unlisted
sources, so an unlisted co-lister never changes which listed source may correct a value.

### 4.2 Adoption

A row with `UnlistedOnly = 1` is a private placeholder. The first **Listed** source that observes it adopts it exactly
as if it were creating it now: the application gets that source's display metadata, `DisplaySourceId` and a new
`CreatedAt`; the variant gets its label, modification, provenance and a new `CreatedAt`; the version gets its release
date, minimum OS, changelog, metadata hash and a new `FirstSeenAt`. The flag is cleared in the same statement. So
neither the name nor the first-seen time of anything an unlisted source created can ever be published.

Invariant: a row with `UnlistedOnly = 1` holds no stated metadata, and a row a Listed source ever created or adopted
has `UnlistedOnly = 0` for good.

### 4.3 What the secret feed shows

The private reader prefers the source's own stated values (4.1, last bullet) and its own first-seen time
(`VersionSources.FirstSeenAt`). Only when no stated row exists yet (the first minutes after a Listed source was made
Unlisted, before its forced refresh) does it fall back to the shared rows, and then to exactly what the public reader
would show for that application. For a version's release date, minimum OS and changelog this holds field by field: a
variant with a stated row shows only the source's own values (a NULL stays NULL, the shared value never fills it); a
variant without one shows the shared `Versions` values only while the public reader publishes that version
(`PublishedFilter.VersionPublished`), and nothing otherwise.

### 4.4 Quality score, visibility of apps and versions

The public score of a listing is the best score among the sources *publishing* it, and an app or version is visible
only through a published listing; both are computed with the public rule, so an unlisted source contributes to
neither.

## 5. The private reader (D2)

`IPrivateFeedReader.LoadAsync(sourceId, now)` (implemented by `PrivateFeedReader` in Infrastructure) reads the **live
database**, never the published snapshot, in one REPEATABLE READ transaction:

- only rows of that one source: `VersionSources` and `DownloadLinks` with `SourceId = @id`;
- the source must be Unlisted and meet the rights rule at read time (re-checked in the transaction), else null;
- the listing rules are today's: `Eligibility = Eligible`, not absent beyond the grace period, link state not
  Blocked/Expired, link rights Permitted/Unknown, link not retired, and an Offline source only within
  `Catalog:OfflineFreshnessDays`;
- the newest `Catalog:MaxVersionsPerListing` versions per variant, one link per version (the source's own; an
  Available one first);
- merges are not followed: a listing is shown under its own application with the source's stated name.

The result is a `CatalogSnapshot` with only this source in `Sources`. `PrivateFeedService` hands it to the existing
exporter of the requested installer, with the private URL as `sourceURL` and a per-source repository identity (the
source's name; identifier `<RepositoryIdentifier>.private.<sourceId>.<installer>`). Nothing is cached, so a token
rotation, a revoke, a visibility or rights change, a takedown and a new observation take effect on the next request.

## 6. The route (D4, D5)

`GET` and `HEAD /private/{token}/{installer}.json`. Not in the OpenAPI document.

| Case | Answer |
|---|---|
| Valid token of an Unlisted source that meets the rights rule, known installer | 200, the installer's JSON (possibly with zero apps) |
| Malformed token, unknown token, revoked or rotated-away token, source no longer Unlisted, source that fails the rights rule (not approved, quarantined, blocked, rights not Permitted), unknown installer | **the same 404**: `application/problem+json`, body `{"type":"about:blank","title":"Not found","status":404}` |
| Over the request budget, or the network's failed-lookup budget is used up | 429 with `Retry-After`, `application/problem+json`, the same body whatever the token: `{"type":"about:blank","title":"Too many requests","status":429}` |

**Decision for D3:** an unlisted source that is not approved with rights `Permitted` has a **404** feed, not an empty
one. An approved source with nothing exportable right now (first fetch pending, Offline past its freshness window,
everything taken down) has a 200 feed with zero apps.

Headers on **every** response under `/private/` (set by path in the outermost security-headers step, so errors, 429,
405 and unmatched paths carry them too): `Cache-Control: private, no-store`, `X-Robots-Tag: noindex, nofollow`,
`Referrer-Policy: no-referrer`. Never: `Cache-Control: public`, `Access-Control-Allow-Origin`, `Link`, `ETag`,
`Last-Modified`, `X-Generation`, `X-Entries`.

Where the token must never go, and how:

| Place | Measure |
|---|---|
| Request log (`HostSetup.cs`, `{RequestPath}`), the hosting log scope (`RequestPath` on every event of the request, written by the compact JSON formatter), any other log property | A Serilog enricher in the logger pipeline (`Program.cs`) rewrites `RequestPath` under `/private/` to `/private/[redacted]/...` and replaces every token-shaped string in any property with `ihf_[redacted]`. |
| Exception text | The handler hashes the token first and passes only the hash on; no exception message is built from the token. |
| Database | Only the hash; the lookup is one indexed equality on `FeedTokenHash`. |
| Rate-limiter keys | The client network only. |
| Metrics | No instrument is labelled by path, token or source. `/metrics` exports only the application's own meter. |
| Audit rows, admin views, other responses | Prefix (12 characters) and creation time only. |
| The feed's own body | `sourceURL` is the private URL: the client already has it (AltStore, SideStore and LiveContainer ignore the field and keep the address that was added). `identifier` carries no token and `website` is the public site. |

Timing: the token is looked up by its hash, so how many leading characters are right has no effect on the time. A
malformed token is refused without a query; the format is public.

Rate limits, per client network (IPv6 by /64, as elsewhere): 60 requests per minute; 20 failed lookups per 10 minutes,
after which every request of that network to the route gets 429 until the window ends, before any token is looked at
(so the answer says nothing about a token). All three numbers are configurable (`RateLimits:PrivateFeedPerMinute`,
`RateLimits:PrivateFeedFailuresPerWindow`, `RateLimits:PrivateFeedFailureWindowMinutes`).

The failed-lookup budget is reserved before the lookup, in one locked step (`PrivateFeedFailureThrottle.TryBeginLookup`):
a lookup in progress holds one unit of its network's budget until it ends, a 404 then records the failure and a 200 (or
an error) gives the unit back. So concurrent wrong guesses never get more lookups than the budget. The cost: a network's
concurrent lookups are capped at its remaining budget, and a request with a valid token can get the 429 with
`Retry-After: 1` while other lookups from the same network are running. Once the budget is used up, `Retry-After` is
the time until the window ends.

## 7. Token lifecycle (D4)

- Format: `ihf_` + 64 lower-case hex characters (32 bytes from the system CSPRNG). Hex, not base64url: AltStore and
  SideStore identify a source by its lower-cased host and path, so tokens must stay unique when case is ignored (they
  fetch the address in its original case). A presented token is lower-cased before it is checked.
- Stored: SHA-256 (hex) of the token, the first 12 characters as a display prefix, and the creation time.
- Created or rotated by `POST /api/v1/admin/sources/{id}/feed-token` (Owner only; API keys can never do it). The
  answer carries the token and the ready URLs **once**; rotation replaces the hash in the same statement, so the old
  URL is dead when the call returns.
- Revoked by `POST /api/v1/admin/sources/{id}/feed-token/revoke` (Operator). Also cleared when the source is made
  Listed.
- Only an Unlisted source can have a token (409 otherwise).
- A lost token cannot be shown again: rotate.

## 8. Transitions

### Listed -> Unlisted

In the admin transaction: `Visibility = Unlisted`; the catalog revision is bumped and marked dirty; an **immediate
publication** is queued (as a takedown does); the source's parse fingerprint is deleted and a fetch is queued, so the
next fetch re-applies the document even if it is unchanged and writes the stated metadata. When the source's rights are
`Permitted`, its `PendingReview` listing rows become `Eligible` (the writer's promotion; nothing of it is public now),
so an Unlisted -> Listed -> Unlisted round trip before the forced observation does not leave the private feed empty;
`Excluded` and `TakenDown` rows are untouched and other rights keep the rows held. After the commit the existing
`SourcePublicationSweep` runs for the source: display fields it filled under another provider are dropped, and
published tags are reconciled. The sweep is best effort; the forced observation repeats it durably, because the writer's
Unlisted branch withholds the display fields the observing source filled under a publishable provider
(`DisplayPrecedence.Withhold`, the sweep's rule) and removes its tags.

Effect: the public API hides the source and the apps only it lists at once (live SQL; revision-keyed caches are
invalidated). The static editions, `/sources.json` and `/custom` follow at the queued publication. The previous
generation under `/g/` is refused at once, a rollback to a generation that contains the source is refused, and a
rollback pin on such a generation is released, exactly as for a rights revoke (those checks use the same rule).

What stays (also listed under "Not covered"): the application name, developer and category it supplied as display
provider and the version dates, minimum OS and changelogs it filled, until a listed source's next applied observation
replaces them. All of that was already public.

### Unlisted -> Listed

In the admin transaction: `Visibility = Listed`; the feed token is cleared; the source's stated metadata is deleted;
its `Eligible` listing rows are set back to `PendingReview`; the catalog is marked dirty; the parse fingerprint is
deleted and a fetch is queued. **A refresh is forced, and the source's listings become public only when that
observation applies them**: the writer first adopts the placeholders (real names, dates, a new first-seen time) and
only then promotes the rows to `Eligible`, in the same transaction per batch. If the source cannot be fetched, its
listings stay unpublished until it can. Granting rights never promotes a row whose application, variant or version is
still a placeholder.

Nothing about the unlisted period is published afterwards: the `FirstSeenAt` of its `VersionSources` and
`DownloadLinks` rows becomes the time of the change; its links' `LastCheckedAt` is cleared and `NextCheckAt` set to now
(state kept); its `SourceFetchHistory` rows started before the change are deleted (the admin fetch log of that period
goes too) and `QualityScore`/`QualitySamples` reset; `Sources.ListedSince` (migration 0170) is set to the time of the
change. The public source answers (`SourceQueries`) report `createdAt` as `ListedSince` when that is later and
`lastChangedAt`, `lastSuccessAt` and `lastFetchAt` as null while they are earlier, and the change-date order uses the
same value; the published source directory leaves out a `lastSuccessAt` earlier than it. The stored columns are kept
for the admin views, the offline window and the scheduler.

## 9. Admin (D7)

API (all under `/api/v1/admin`, existing policies unless stated):

- `GET /sources` gains the filter `visibility=Listed|Unlisted`; `AdminSourceDto` gains `visibility` and `privateFeed`
  (`{ prefix, createdAt }` or null).
- `POST /sources`, `PATCH /sources/{id}`, `POST /candidates/{id}/approve` accept `visibility` (default `Listed`).
- `POST /sources/{id}/feed-token` and `POST /sources/{id}/feed-token/revoke` as in section 7.
- Audit: `source.update` and `source.create` views carry `visibility` and the token prefix; token actions are
  `source.feed_token.create`, `source.feed_token.rotate`, `source.feed_token.revoke`. Never the token or its hash.

UI (`/admin/sources.html`, `/admin/discovery.html`): a visibility control in the Add, Edit and Approve dialogs, an
"Unlisted" badge and a visibility filter in the list, and a private-feed panel in the source panel: state (no token /
token `ihf_1a2b3c4d...` created at ...), Generate, Rotate and Revoke with a reason and a confirmation, and after
Generate or Rotate a one-time block with Copy for the token-bearing feed URL of each installer and its add-link
(AltStore, SideStore, LiveContainer: scheme + percent-encoded URL; Feather, KSign: scheme + raw https URL; ESign,
Scarlet: copy only). Leaving or reloading the page discards the block.

Admin assets: `/admin/**` scripts and styles are referenced without a release token and served with
`public, max-age=3600` (`WebPages.CacheControlFor`); there is no token rule for them. So for up to an hour a browser
can pair the new page with the old script or the reverse. The new script therefore creates the elements it needs and
tolerates their absence, and the new HTML works with the old script.

## 10. Other surfaces checked (D9)

| Surface | Finding | Decision |
|---|---|---|
| Notification channels | The only events are `incident.opened` / `incident.resolved`; the text is "Source #<id> failed N consecutive fetches" or a count, never a name or URL (`HealthMonitor.cs`, `NotificationText.cs`). Channels are the owner's own Telegram/Discord targets. | No change. An unlisted source's id can appear in the owner's channel. |
| Discovery | Links in an unlisted source's snapshot become candidates with `DiscoveredFrom` = its URL. `DiscoveredFrom` and `ParentSourceId` are read only by admin views. | Discovery stays on. A child source is Listed unless the approver chooses otherwise. A link that carries a private feed token is skipped (`PrivateFeedUrlGuard`). |
| Public submit | "Already listed" uses the public rule, so the URL of an unlisted source is answered like a new URL (202). | No change; covered by the acceptance test. |
| A private feed URL as a source | Stored as a candidate or source URL, the token would sit in clear in the database and its backups, and an approved source would publish it. | Refused wherever a URL can become a candidate or a source, by the token's shape (`ihf_` and 9 or more hex characters, as written or percent-decoded), whatever the host: public submit 400, admin "Add a source" 400, approving a stored candidate 409, discovery skips it. |
| Public reports | The target is not checked for existence. | No change. |
| `/api/v1/status` queue depth | Counts every due job, including fetches of non-public sources. A number without identity; already true for pending and quarantined sources. | Accepted, documented. |
| Download checks, quality | Both run for approved sources whatever their visibility; the feed needs link states. They contact only the upstream. Public link and score figures use the public rule. | No change. |
| `/metrics` | Restricted by client address; only the `IPAHub` meter; labels are outcomes. | No change; the private route adds no labelled instrument. |
| `/g/{generation}` | Serves the current generation and, briefly, the previous one unless a source in it is no longer publishable. | Covered by the rule change. |
| Catalog revision | An unlisted source's ingestion bumps the revision like any non-public source's, which can cause a publication with identical content. | Accepted, documented. |
| OpenAPI document | Generated from mapped routes. | The private route is excluded; the new admin routes appear like the existing admin routes. |
| Cloudflare edge | Not configurable from the repository. | The route relies on `private, no-store`; see "Not covered". |

Nothing public changes visibly (D8) beyond wording. The wording of `/transparency`, `docs/privacy-and-rights.md` and the README is corrected to say that unlisted
sources exist, are held to the same rights rule, and are not shown publicly. Two other public pages had sentences that
became untrue and were corrected in their HTML only: `app.html` ("every public source that lists this app") and
`builder.html` ("all public sources", twice). The builder's script says "All public sources" in its source counter and
"from all public sources" in its summary, and `source.js` says an unknown or unlisted source's id is "not a public
source"; because those two scripts changed, the asset token of every public page moved from `?v=20261220` to
`?v=20261221`.

## 11. Migration and deployment (D10)

`database/migrations/0160_unlisted_sources.sql`, additive only: the columns of section 2 with defaults
(`Visibility = 'Listed'`, flags 0, everything else NULL), a unique index on `FeedTokenHash`, and the table
`SourceListingMetadata`. Every live source stays Listed. The previous image runs unchanged against the new schema
(it names its columns in every INSERT and never selects `*`), which is what the deploy needs: `--migrate` runs before
the new image serves.

`database/migrations/0170_source_listed_since.sql`, additive: the nullable `Sources.ListedSince` (section 8, Unlisted ->
Listed). The previous image ignores it.

**Rollback warning:** the previous image does not know `Visibility`. Rolling the image back after a source was made
Unlisted would publish that source. Before such a rollback, disable every Unlisted source (or set its rights to
something other than `Permitted`). The runbook says so.

## 12. Tests

- Foundation: unit tests of the policy, the token format and the SQL predicate; MySQL tests of the migration, the
  reader rule, the writer mechanism in both orders (unlisted first, listed first), adoption, the token store and both
  transitions.
- Private feed: unit and MySQL tests of the reader, the uniform 404, headers on every status, HEAD, rate limits and
  log redaction.
- Admin API: MySQL tests of create/update/approve with visibility, the list filter, token create/rotate/revoke, audit
  rows without the token, and the side effects of both transitions.
- Admin UI: static and Node-harness tests.
- **Acceptance (D11), the marker sweep**: public sources plus one approved Unlisted source whose name, bundle id, app
  name, developer, description, changelog, icon URL, download URL host and feed URL each carry a marker; one bundle id
  and version shared with a public source, in both observation orders, and one app only the unlisted source lists;
  publish; the marker and the token appear in no public surface (every `/api/v1` route, every file of the generation on
  disk, `/custom` for every installer with and without `sources=<id>` in both forms, `/g/{generation}`, the OpenAPI
  document, the submit answer). Positive side: every installer format carries the source's own stated metadata; wrong
  and nonexistent tokens get the same 404; rotation and revoke kill the old URL at once; both transitions behave as
  in section 8; the token is absent from captured logs.

## 13. Not covered

- **Real installers.** Adding a `/private/...` URL to AltStore, SideStore, LiveContainer, Feather, KSign, ESign or
  Scarlet on an iPhone was not tested. The formats are the ones the public feeds already use.
- **The Cloudflare edge.** It cannot be configured from this repository. The route sends `private, no-store`, which
  Cloudflare honours by default; a zone rule that caches everything would override it. Cloudflare's own request logs
  contain the full path, token included; that is outside the application.
- **The URL is the secret.** Anyone who receives it can use and forward it. There is one token per source, so access
  cannot be withdrawn from one person without rotating for everyone: rotation is the only control. The installers do
  not treat the URL as a secret (read in their source code, `docs/compatibility.md`, "Private feeds"): Feather and
  KSign show it and copy or export it in one tap, LiveContainer shows it, all of them store it on the device, AltStore
  hands it to its analytics service and SideStore logs a received add link. A device that already read the feed can
  keep its app list after a rotation or revoke (AltStore does; LiveContainer keeps the last file on disk).
- **Data contributed before a source was unlisted stays** in shared rows (name, developer, category, version dates,
  minimum OS, changelog) until a listed source's observation replaces it, and remains in copies of earlier public
  files that others already hold.
- **Caches after Listed -> Unlisted.** Browser and edge copies of the static editions and `/custom` feeds live out
  their cache lifetime (a few minutes by the headers the site sends: `max-age=300` for `/custom`, `max-age=60` plus
  `stale-while-revalidate=300` for the static files). Aggregate per-source counts behind `/api/v1/sources` can lag up
  to `ReadModels:SourceCountsMaxStaleSeconds`.
- **Image rollback** after a source was unlisted publishes it unless it is disabled first (section 11).
- **Side channels.** Queue depth, the catalog revision and gaps in application and source ids move with unlisted
  activity; an observer can see that something exists or happened, not what.
- **Admin catalog pages** show an application only an unlisted source lists under its placeholder name (the bundle
  id); the stated name is in the feed.
- **Stated metadata of a source that was never fetched while Unlisted** does not exist; the feed falls back to the
  shared rows, and only to what the public reader publishes, until the forced refresh succeeds (4.3).
- **After Unlisted -> Listed, until the forced observation,** the public source answers still show the entry count and
  the consecutive failures from the unlisted period (no dates: section 8). The admin loses the source's fetch log of the
  unlisted period, which is deleted.
- **No Playwright test of the admin flow** was added: the end-to-end suite is skipped without a running site and its
  admin coverage is the signed-out sign-in page.
- **Same-network lockout.** A client that burns the failed-lookup budget locks the route for its own network for up
  to ten minutes.
