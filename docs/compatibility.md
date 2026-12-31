# Installer compatibility

What each installer export writes and why (spec §11). The formats were worked out from the documents and source code
listed below, read on 2026-12-17. **No export has been imported on a real device yet.** The last column of the matrix
says so for every row, and it must only change after someone has imported the file on a device and written down
the installer version, the iOS version and the result.

A repository that imports cleanly says nothing about whether the apps it lists run on a given device (spec §11).

## Matrix

| Installer | File | Format reference | Fields we write | Unique bundle ids required | Real-device import tested |
|---|---|---|---|---|---|
| AltStore Classic | `repo.json`, `repo.altstore.json`, category editions | [AltStore "Make a Source"][altstore] (official docs) | Source: `name`, `identifier`, `subtitle`, `description`, `iconURL`, `website`, `tintColor`, `sourceURL`, `apps`, `news` (empty). App: `name`, `bundleIdentifier`, `developerName`, `subtitle`, `localizedDescription`, `iconURL`, `category`, `screenshots`, `versions[]` (`version`, `buildVersion`, `date`, `localizedDescription`, `downloadURL`, `size`, `minOSVersion`, `sha256`), legacy flat `version`, `versionDate`, `downloadURL`, `size`, empty `appPermissions` | Yes. The docs say a bundle identifier must be unique within a source. We keep the variant of the official source, then of any verified publisher, then a build that is not marked beta, then a numbered version over a bare tag such as `nightly`, then the highest version (the newest one between equal versions). (`identifier` and `sourceURL` are not on the current docs page. We write them for older AltStore Classic clients and for SideStore, which reads `identifier`.) | Not tested |
| AltStore (all variants) | `repo.full.json` | Same as above | Same as AltStore | No, deliberately. Every variant is kept, so installers that enforce uniqueness may reject or collapse this file | Not tested |
| SideStore | `repo.sidestore.json` | SideStore source code [`StoreApp.swift`][ss-app], [`AppVersion.swift`][ss-ver], [`FetchSourceOperation.swift`][ss-fetch] | Same as AltStore | Yes. SideStore keeps the first app per bundle ID and drops the rest. We apply the AltStore rule first, so which variant survives is decided by us, not by file order | Not tested |
| LiveContainer | `repo.livecontainer.json` | LiveContainer source code [`LCAltStoreSourcesView.swift`][lc] | AltStore fields plus `screenshotURLs` (the only screenshot key LiveContainer reads) and `buildNumber` in each version (the key it reads the build from). `size` is left out when unknown | No. Each app gets its own UUID, so every variant is kept | Not tested |
| Feather | `repo.feather.json` | Feather source code [`AltSourceKit/…/ASRepository.swift`][feather] | AltStore fields. `size` is left out when unknown | Not rejected by the decoder, so every variant is kept. How the app lists duplicates is unverified (see notes) | Not tested |
| KSign | `repo.ksign.json` | KSign source code [`AltSourceKit/…/ASRepository.swift`][ksign]: the same decoder as Feather | AltStore fields plus the ESign-style flat `versionDescription` alongside `version`, `versionDate`, `downloadURL` and `size`. `size` is left out when unknown | Not rejected by the decoder (same as Feather), so every variant is kept. How the app lists duplicates is unverified | Not tested |
| ESign | `repo.esign.json` | No official specification. Community sample sources: [DouDuo][es1], [CN-CodeMan/AppStore][es2], [IPALibrary][es3], [Minecraft_Downloads][es4] | Source: `name`, `identifier`, `sourceURL`, `sourceicon`, `message`, `payURL` (empty), `unlockURL` (empty), `apps`. App (one entry per listing, its latest build): `name`, `bundleIdentifier`, `version`, `versionDate` (`yyyy-MM-dd`), `versionDescription`, `subtitle`, `localizedDescription`, `downloadURL`, `iconURL`, `size` (string of bytes) | No. The samples repeat bundle IDs (one entry per build), so every variant is kept | Not tested |
| Scarlet | `repo.scarlet.json` | No official specification. Sample repositories [`repo.json`][sc1] and [`scarlet.json`][sc2] in DebianArch64/Scarlet | `META` (`repoName`, `repoIcon`) and one array per section. Item: `name`, `version`, `down`, `category`, `bundleID`, `icon`, `dev`, `description`, `changelog`, `screenshots` | No. The samples repeat bundle IDs, so every variant is kept | Not tested |

Every format writes the variant label into the name (`YouTube (uYou+)`), so distinct mods of one bundle ID stay
distinguishable in installers that keep them all (`ExportJson.DisplayName`).

## Order of the listings

Every file, custom repository and private feed lists the most recently updated apps first
(`ExportOrder.MostRecentFirst`): by the date of the latest version (its release date, else the date we first saw it),
then by ids. Installers show a feed in file order, and LiveContainer's code ([`LCAltStoreSourcesView.swift`][lc], read 2026-12-31, not
tested on a device) shows only the first 50 listings of a source and reaches the rest through its search, so the start of the file is what people see. Scarlet's order applies within each
section. Only custom repositories can ask for another order (`sort`).

## Format notes

### AltStore (base of SideStore, LiveContainer, Feather, KSign)

- `size` is required by AltStore. When the size is unknown we write `0` and never estimate it. The AltStore adapter
  reads `0` back as unknown.
- `appPermissions` is required by AltStore and is written as `{}`, because we do not know the entitlements. AltStore
  compares permissions with the downloaded IPA, so it may refuse an install whose IPA declares permissions.
- All editions share the repository `identifier`. Community AltStore documentation describes `identifier` as what
  keeps one source separate from another. That suggests AltStore Classic may not let a user add two editions (for
  example `repo.games.json` and `repo.apps.json`) side by side. This is unverified: the current official page does not
  list `identifier`. Custom repositories get their own identifier (see below).

### SideStore

From the decoder: `name`, `bundleIdentifier`, `developerName`, `localizedDescription` and `iconURL` are required on
each app, and `date`, `downloadURL` and `size` on each version. A missing required key fails the whole source.

- A version with no known release date is left out of this file. A listing with no dated version is left out
  entirely. Dates are never invented.
- The repository's own icon is `Publication:IconUrl`. When that is empty it is the Sideload logo,
  `{Publication:BaseUrl}/img/logo-512.png` (`src/IPAHub.Host/wwwroot/img/logo-512.png`, a square PNG drawn from
  `logo.svg`), or, in the private feed of one source, the icon of the first listing by name that has one (every format that has
  a repository icon field).
- An app with no icon gets the configured repository icon (`Publication:IconUrl`) as a placeholder. When no repository icon is
  configured, it gets `{Publication:BaseUrl}/img/app-placeholder.png` instead, so the listing is not dropped. That file
  is a **placeholder**: a plain indigo rounded square with no text (`src/IPAHub.Host/wwwroot/img/app-placeholder.png`,
  128x128 PNG). It stands for "icon unknown" and is not the app's icon.
- `developerName` falls back to `Unknown` and `localizedDescription` to the app name, as in the AltStore file.
- `tintColor` is accepted without `#` (the decoder strips non-alphanumerics). `appPermissions: {}` decodes to no
  permissions: both the entitlement and privacy parsers return an empty list when their key is absent
  ([`AppPermission.swift`][ss-perm]).
- SideStore takes the source's identity from its URL. The `identifier` field becomes a group id.

### Feather and KSign

Both apps use AltSourceKit `ASRepository`. The decoder accepts `size` as a number or a string, and `date`/`versionDate`
in ISO 8601, date-only and several other formats. A source with an empty `apps` array fails to load ("This source
does not contain any apps"). That can only happen when an edition or a custom filter matches nothing. An app with a
non-empty `marketplaceID` (AltStore PAL) is rejected. We never write that field.

- Feather decodes the app's `iconURL` as required. Apps without an icon get the repository icon, or the placeholder
  icon `{Publication:BaseUrl}/img/app-placeholder.png` when none is configured (same rule as SideStore). The
  placeholder is not the app's icon.
- KSign decodes `iconURL` optionally (`try?`), so the field is simply omitted when unknown.
- Duplicate bundle IDs are not rejected while decoding. The decoded `App` is `Identifiable` with its id taken from
  `bundleIdentifier`, though, so whether both variants show up correctly in the app's lists is unverified until
  someone tests it on a device.
- The task described KSign as ESign-style. Its source code shows the AltSourceKit decoder, which reads the AltStore
  `versions[]` shape *and* the ESign-style flat app fields. The KSign export therefore writes both, so it works
  with either reading. KSign can also import ESign-encrypted lists of source URLs; that is a list of repositories, not a
  repository format, and we do not produce it.

### LiveContainer

The built-in source browser decodes only `name`, `bundleIdentifier`, `developerName`, `subtitle`,
`localizedDescription`, `iconURL`, `tintColor`, `screenshotURLs`, `beta`, the flat legacy fields and `versions[]`
(`version`, `buildNumber`, `date`, `localizedDescription`, `downloadURL`, `size` as an optional integer). Everything
is optional except a version string and download URL. The LiveContainer+SideStore build adds sources inside
SideStore. Those users should use `repo.sidestore.json`.

### ESign

There is no published specification. The fields above are the ones common to the four community samples. We do not
write fields whose meaning is not documented anywhere: `type` (values `1` and `2` appear, meaning unknown), `lock`,
`isLanZouCloud` and per-app `tintColor`. `payURL` and `unlockURL` appear in every sample. We write them as empty
strings, meaning no payment or unlock page.

Unverified conventions:

- Every sample gives `size`. We omit it when unknown instead of writing a guess. Whether ESign accepts an entry
  without `size` is **unverified**.
- `versionDate` is written date-only (`2026-11-20`). The samples use both forms: the CN-CodeMan sample is date-only,
  and the other three use full timestamps with a numeric offset. Which forms ESign accepts is **unverified**. The
  date-only form loses only the time of day. It is omitted when unknown.
- `iconURL` is omitted when unknown.

### Scarlet

There is no published specification. The structure follows the two sample files: a `META` object and top-level
arrays named after sections. We only use section names that appear in those samples:

| Catalog listing | Section |
|---|---|
| Category Games | `Games` |
| Category Emulators | `Emulators` |
| Any other category, variant modification `Modified` | `Tweaked` |
| Everything else (Apps, Utilities, Developer Tools, Unknown) | `Other` |

Empty sections are not written, and an empty catalog produces a document with `META` only. The per-item `category`
is a free-text label (`Games`, `Emulators`, `Apps`, `Utilities`, `Developer Tools`, `Other`). Scarlet items have no
size or date field and hold a single build, the latest. Fields seen in the samples but not written, because we have
no data for them: `appstore`, `contact`, `debs`, `enableBackup`.

## Custom repositories

`GET /custom/{installer}.json?categories=games,apps&limit=1000&updatedWithin=30&minScore=70&sort=name&sources=1,2&verified=true`

- `installer` must be one of `altstore`, `sidestore`, `livecontainer`, `feather`, `esign`, `ksign` or `scarlet`.
  Anything else returns 404.
- `categories`: comma-separated category slugs (`games`, `apps`, `emulators`, `utilities`, `developer-tools`,
  `unknown`).
- `limit`: 1 to 1000, default 1000. When the limit applies, the most recently updated listings are kept, whatever
  `sort` is.
- `sort`: the order of the listings. `updated` (default) is most recently updated first; `name` is letters, then
  digits, then symbols, ignoring case; `score` is highest source quality first, unknown last. Equal names or scores
  stay most recently updated first.
- `updatedWithin`: 1 to 365 days, counted from the time the output is built.
- `minScore`: 0 to 100.
- `sources`: up to 50 source ids.
- `verified`: `true` or `false`.

Unknown parameters, repeated parameters and bad values return 400 with RFC 9457 problem details, with errors listed
per parameter. Validation runs before any cache or conditional-request handling.

The output is the same document as the installer's static file, built with the same filter code. It has two
differences: `sourceURL` is the canonical custom URL, and the identifier is
`{RepositoryIdentifier}.custom.{installer}.{hash}`, so installers that key sources by identifier can add it next to
the static file. Scarlet's format has neither field (its root holds only `META` and the section arrays), so a Scarlet
output names no URL and no identifier of its own. Equivalent queries (any order, case of names, defaults written or
omitted) share one canonical form, one cache entry and one ETag.

How outputs are built and cached:

- Outputs are cached in memory, bounded by `CustomRepos:CacheSizeLimitBytes` (default 64 MiB). Each output is
  reused for `CustomRepos:CacheSeconds` (default 300) within the current publication generation.
- The catalog snapshot is loaded at most once per catalog revision and shared by all builds.
- Responses send `Cache-Control: public, max-age=300` and a strong ETag over generation, canonical query and content.
  A matching `If-None-Match` gets 304.
- Before the first publication the endpoint answers 503.
- The endpoint is rate-limited by the `custom-repo` policy.

### Path form (the canonical URL)

`GET /custom/{installer}/{filters}.json`, for example `/custom/sidestore/limit=1000_sources=12.json` or
`/custom/altstore/categories=apps,games_limit=1000_minScore=60_sources=3,12_updatedWithin=30_verified=true.json`

- `{filters}` carries the same names, values and rules as the query form, as `name=value` pairs separated by `_`.
  `installer` follows the same rule as above.
- The canonical spelling writes the names in the order `categories`, `limit`, `minScore`, `sort`, `sources`,
  `updatedWithin`, `verified`. Lists are sorted and de-duplicated, `limit` is always written (1000 by default), `verified` is written
  only when true, `sort` only when it is not `updated`, and `minScore` has at most 3 decimals (`CustomRepoQuery.CanonicalPath`). It uses only letters,
  digits and `-._,=`, so nothing in it needs percent-encoding.
- A query string on a path-form URL returns 400 ("This URL has its filters in the path; remove the query string.").
- Both forms name the canonical path-form URL in a `Link: <…>; rel="canonical"` response header, for every format.
  The formats that have a `sourceURL` field also carry the same URL inside the document. That is every format except
  Scarlet: `ScarletExporter` writes `META` and the section arrays only, so for Scarlet the header is the only place
  that names the canonical URL.
- Both forms answer GET and HEAD and share the `custom-repo` rate limit, the cache and the ETag rules listed above
  ("How outputs are built and cached").

**What the site generates.** From the Sources discovery release on (`docs/design/sources-discovery.md`), every
filtered feed link the site builds uses the path form: on the Sources page, a source page, the builder and an app
page. A feed without filters stays `/custom/{installer}.json`. The query form keeps working, so links that were copied
or added earlier keep answering.

**Why the path form.** The reason is the one stated in the server code (`CustomRepoEndpoints.Impl.cs`,
`CustomExportService.SourceUrl`): AltStore and SideStore identify a source by its URL without the query string, so
two query-form feeds that differ only in their query would share one identity there, while the path form gives every
filter its own path. This is **not reproduced on a device**. It is taken from the code comments. Nobody has added two
query-form feeds to AltStore or SideStore on an iPhone and seen them collide, and nobody has confirmed on a device
that two path-form feeds stay separate. Whether Feather and KSign keep a query string is untested as well. A Scarlet
document names neither a URL nor an identifier, and every custom Scarlet feed carries the same `META.repoName`, so
whether Scarlet keeps two feeds apart depends only on how it treats the pasted URL. That is untested too. The manual
checks are listed in `docs/testing/iphone-handoff-checklist.md`.

### `X-Entries` header

GET and HEAD answers 200 and 304 of both forms carry `X-Entries: <int>` and
`Access-Control-Expose-Headers: X-Entries, X-Generation`, so a script in a browser can read both headers.

- `X-Entries` is the number of app entries actually written to this output, after the exporter's own rules (AltStore
  and SideStore keep one entry per bundle ID; formats that need dates drop undated listings). It equals the length of
  the entry array(s) in the body.
- It is not the source's upstream entry count and not its published app count (docs/api-contract.md, "Source
  numbers").
- The site reads it with a `HEAD` request to say how many app entries a feed contains, or that the feed is currently
  empty. An empty feed matters for at least Feather and KSign, whose decoder fails on an empty `apps` array (see
  "Feather and KSign" above; a source-code reading, not a device result).

## Add links (deep links)

The "Add to {Installer}" links the site builds (`ui.feeds.addLink`, also exported as `ui.repositoryAddLink`, in
`src/IPAHub.Host/wwwroot/js/ui.js`). A link is built only for an http(s) feed URL without credentials; for Feather and
KSign only for an https URL.

| Installer | Scheme as generated | What follows the scheme | URL format checked in a browser | Handoff tested on an iPhone |
|---|---|---|---|---|
| AltStore | `altstore://source?url=` | the feed URL, percent-encoded | Yes | No |
| SideStore | `sidestore://source?url=` | the feed URL, percent-encoded | Yes | No |
| LiveContainer | `livecontainer://source?url=` | the feed URL, percent-encoded | Yes | No |
| Feather | `feather://source/` | the raw https feed URL, not encoded | Yes | No |
| KSign | `ksign://source/` | the raw https feed URL, not encoded | Yes | No |
| ESign | None | No add link. The page says so and offers the feed URL to copy | Yes (no link is generated) | No |
| Scarlet | None | No add link. The page says so and offers the feed URL to copy | Yes (no link is generated) | No |

- **Installer handoff on an iPhone is not tested.** "URL format checked in a browser" means only that an end-to-end
  test in Chromium read the link's `href` and compared it with the format in this table (test names ending in
  `_browser_check_only`). The tests never tap a link. Whether AltStore, SideStore, LiveContainer, Feather or KSign
  opens from the link and adds the feed has not been confirmed on a device, for any installer version or iOS version.
  The pages say so next to the Add buttons.
- The schemes are the ones shipped with the first Add links (pull request #1). This release does not change them.
  The forms below were read in the installers' source code (see "What the installers do with a private address");
  none was tried on a device.
- **LiveContainer.** `livecontainer://source?url=`, with the host `source` (singular, compared case-sensitively) and
  the query name `url`, is the form the code of LiveContainer 3.7.0, 3.8.0 and nightly 8db9124 accepts, and the one
  its documentation gives. The plural `livecontainer://sources?url=` from the 3.7.0 release notes is ignored by that
  code. It needs LiveContainer 3.7.0 or later: earlier versions have no Sources tab.
- **Feather and KSign.** Their link validators take everything after the first `/source/` and drop it unless it starts
  with the literal `https://`, so the URL goes in raw, not percent-encoded, and only an https URL works.
  `ksign://source?url=` does not work. The public pages and the admin page offer no Feather or KSign link for an
  http feed URL.
- This table is about opening the installer from a link. Whether the installer then imports the file is the matrix's
  last column, "Real-device import tested", and is a separate result.
- ESign and Scarlet users copy the feed URL and add it inside the installer. Every feed URL is shown in a field, so
  copying by hand always works.

Checklist for the device checks: `docs/testing/iphone-handoff-checklist.md`.

## Private feeds (unlisted sources)

An unlisted source exports through `/private/<token>/<installer>.json` (docs/api-contract.md, "Private feed route";
design: [docs/design/unlisted-sources.md](design/unlisted-sources.md)). For each installer the file is written by
the same exporter as the public files and `/custom` feeds, so the matrix above applies to it unchanged. What differs:

| Field | Public files and `/custom` | Private feed |
|---|---|---|
| `name` (Scarlet: `META.repoName`) | `Publication:RepositoryName` | the source's name |
| `identifier` (formats that have one) | `Publication:RepositoryIdentifier` | `{Publication:RepositoryIdentifier}.private.{sourceId}.{installer}`: its own identifier per source and installer, because Feather and KSign de-duplicate repositories by it |
| `sourceURL` (all formats except Scarlet) | the file's own public URL | the private URL itself, token included. AltStore, SideStore and LiveContainer do not read the field; they keep the address that was added, which is the same URL |
| `website` (formats that have one) | `Publication:Website` when set | the public site: `Publication:Website`, or `Publication:BaseUrl` when that is empty; never the private URL (Feather's share button sends `website`) |
| Apps | every published listing | only this source's own exportable listings, with the names, descriptions, icons, screenshots, dates, minimum OS and changelogs the source itself stated |

- A private feed can have **zero apps** (an approved source whose first read is pending, an Offline source past
  `Catalog:OfflineFreshnessDays`, everything taken down). Feather and KSign refuse such a file ("This source does
  not contain any apps", see "Feather and KSign" above).
- The add links are the same forms as in the table above: `altstore://source?url=`, `sidestore://source?url=`,
  `livecontainer://source?url=` with the percent-encoded URL; `feather://source/` and `ksign://source/` with the raw
  https URL, and no link for them when the site's address is http; none for ESign and Scarlet (copy only). The admin
  page builds them (`PrivateFeedRoutes.AddLink`); they are handed out by the operator, not shown on the public site.
- **Not tested on a device.** Adding a private address to AltStore, SideStore, LiveContainer, Feather, KSign, ESign
  or Scarlet on an iPhone, and the handoff of its add links, have not been tested, for any installer version or iOS
  version. The formats are the ones the public feeds already use, whose "Real-device import tested" column above is
  also "Not tested".

### What the installers do with a private address

Read in each installer's public source code (AltStore Classic and PAL, SideStore develop, LiveContainer 3.7.0 to
nightly, Feather, KSign) as of December 2026; **none of it was tested on a device**. ESign and Scarlet are closed
source and nothing about them is known beyond the community add forms. The token is in the path, so everything an
installer does with the address it does with the token.

| Installer | Address shown / copyable | Stored on the device | Sent elsewhere | Add link | After a rotation or revoke |
|---|---|---|---|---|---|
| AltStore (Classic, PAL) | Shown as the source's subtitle when the feed has none (Sideload always writes `subtitle`: `Publication:Description`, or the source's name when that is empty, so the address is not shown there) | In its Core Data store | Passed to its analytics service (TelemetryDeck) on app install, update and refresh. PAL also sends the lower-cased host and path in a CloudKit query on every fetch and has a share action that builds an `altstore.io/source/...` link from it. PAL refuses apps without a `marketplaceID`, so a private feed is in practice for AltStore Classic | `altstore://source?url=`: fetches a preview, then asks before adding | A failed refresh keeps the app list it already had. A new address is a new source; the old one stays, failing, until removed |
| SideStore | As AltStore | In its Core Data store | Writes a `sidestore://` add link it receives, token included, to its console log file. No analytics found | `sidestore://source?url=`: preview, then add. Its fetch times out after 3 seconds | A new address is a new source; the old one stays until removed. Its failure path was not read: it probably keeps the app list it had, as AltStore does |
| LiveContainer (3.7.0 or later; the Sources tab does not exist before) | Full address, selectable, in the Add Source sheet (the main list shows the name only) | Plain text in its preferences; the last feed file on disk | Nothing found | `livecontainer://source?url=` (singular `source`): adds at once, no question | A failed refresh hides the source's apps, but the last feed file stays on disk and is decoded again at the next launch, before the refresh; removing the source deletes it. A new address is a new source |
| Feather, KSign | Full address as the row subtitle; per-source "Copy", "Export" (every source address, one per line) and "Copy" in the source's app view | In a local Core Data store | Nothing found; the share button of an app sends `website`, not the address | `feather://source/`, `ksign://source/` + the raw https address: adds at once, no question | De-duplicates by `identifier`, which does not change with the token: the new address is refused ("Repository already added.") until the old entry is deleted |
| ESign, Scarlet | Unknown | Unknown | Unknown | None offered (copy the address) | Unknown |

Whether these stores are in iCloud or computer backups of the device was not established; standard iOS behaviour
would include them. Never hand out an address in the `https://altstore.io/source/...` web form: that sends the token
to AltStore's web server.

Consequences, also stated in the admin guide (2.3.9) and in docs/security.md: the address must be assumed to reach
installer vendors and anyone the person shows the device to; there is one token per source, so rotation is the only
control; and rotating or revoking stops further reads but does not take back an app list a device already read.

## Updating this document

When an installer is tested on a device, record the installer version, the iOS version, the file and the date, and
replace "Not tested" with the result. Re-check the referenced source files when an installer releases a new version.
The links are pinned to the commits that were read.

Add links are recorded separately, in the "Add links (deep links)" table: when a handoff has been checked on an iPhone
with `docs/testing/iphone-handoff-checklist.md`, replace "No" in "Handoff tested on an iPhone" with the result, the
installer version, the iOS version, the device and the date. A handoff result does not change "Real-device import
tested" in the matrix, and an import result does not change the handoff column.

[altstore]: https://faq.altstore.io/developers/make-a-source
[ss-app]: https://github.com/SideStore/SideStore/blob/452e5f97796e8feae1725e7b15f4b1b0923c8a08/AltStore/Core/Model/StoreApp.swift
[ss-ver]: https://github.com/SideStore/SideStore/blob/452e5f97796e8feae1725e7b15f4b1b0923c8a08/AltStore/Core/Model/AppVersion.swift
[ss-perm]: https://github.com/SideStore/SideStore/blob/452e5f97796e8feae1725e7b15f4b1b0923c8a08/AltStore/Core/Model/AppPermission.swift
[ss-fetch]: https://github.com/SideStore/SideStore/blob/452e5f97796e8feae1725e7b15f4b1b0923c8a08/SideStore/Core/Operations/StandaloneOperations/FetchSourceOperation.swift
[lc]: https://github.com/LiveContainer/LiveContainer/blob/5c4900e1f20d802c043646f55c93c66dcd131db0/LiveContainerSwiftUI/Views/LCAltStoreSourcesView.swift
[feather]: https://github.com/khcrysalis/Feather/blob/dcd33d8483120d6c59cf20add4993e9920c39226/AltSourceKit/Sources/AltSourceKit/Models/ASRepository.swift
[ksign]: https://github.com/Nyasami/Ksign/blob/c14dedc0c9dadb669021cce83435b14f781b8412/AltSourceKit/Sources/AltSourceKit/Models/ASRepository.swift
[es1]: https://github.com/81199000/DouDuo/blob/8b75c76a6fc11df30b26bfd3985dafca8430c10c/docs/source/douduo.json
[es2]: https://github.com/CN-CodeMan/AppStore/blob/822ee14cf85cde8c3279953c3f428091c34fc2fa/index.json
[es3]: https://github.com/Yarmukhamedov/IPALibrary/blob/a8d1a764f1651f97b9115f986ecf2c9fe1fe368a/Esign.json
[es4]: https://github.com/LittleCuteCommunity/Minecraft_Downloads/blob/785cffd2dc2c331fbadb4e02c438bdc039afac0d/app.json
[sc1]: https://github.com/DebianArch64/Scarlet/blob/467baa08f76f37160f7ae8e0528d4d46c1f93ef6/repo.json
[sc2]: https://github.com/DebianArch64/Scarlet/blob/467baa08f76f37160f7ae8e0528d4d46c1f93ef6/scarlet.json
