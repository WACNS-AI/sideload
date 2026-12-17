# Installer compatibility

What each installer export writes and why (spec §11). The formats were worked out from the documents and source code
listed below, read on 2026-12-17. **No export has been imported on a real device yet.** The last column of the matrix
says so for every row, and it must only change after someone has imported the file on a device and written down
the installer version, the iOS version and the result.

A repository that imports cleanly says nothing about whether the apps it lists run on a given device (spec §11).

## Matrix

| Installer | File | Format reference | Fields we write | Unique bundle ids required | Real-device import tested |
|---|---|---|---|---|---|
| AltStore Classic | `repo.json`, `repo.altstore.json`, category editions | [AltStore "Make a Source"][altstore] (official docs) | Source: `name`, `identifier`, `subtitle`, `description`, `iconURL`, `website`, `tintColor`, `sourceURL`, `apps`, `news` (empty). App: `name`, `bundleIdentifier`, `developerName`, `subtitle`, `localizedDescription`, `iconURL`, `category`, `screenshots`, `versions[]` (`version`, `buildVersion`, `date`, `localizedDescription`, `downloadURL`, `size`, `minOSVersion`, `sha256`), legacy flat `version`, `versionDate`, `downloadURL`, `size`, empty `appPermissions` | Yes. The docs say a bundle identifier must be unique within a source. We keep the most recently updated variant. (`identifier` and `sourceURL` are not on the current docs page. We write them for older AltStore Classic clients and for SideStore, which reads `identifier`.) | Not tested |
| AltStore (all variants) | `repo.full.json` | Same as above | Same as AltStore | No, deliberately. Every variant is kept, so installers that enforce uniqueness may reject or collapse this file | Not tested |
| SideStore | `repo.sidestore.json` | SideStore source code [`StoreApp.swift`][ss-app], [`AppVersion.swift`][ss-ver], [`FetchSourceOperation.swift`][ss-fetch] | Same as AltStore | Yes. SideStore keeps the first app per bundle ID and drops the rest. We apply the AltStore rule first, so which variant survives is decided by us, not by file order | Not tested |
| LiveContainer | `repo.livecontainer.json` | LiveContainer source code [`LCAltStoreSourcesView.swift`][lc] | AltStore fields plus `screenshotURLs` (the only screenshot key LiveContainer reads) and `buildNumber` in each version (the key it reads the build from). `size` is left out when unknown | No. Each app gets its own UUID, so every variant is kept | Not tested |
| Feather | `repo.feather.json` | Feather source code [`AltSourceKit/…/ASRepository.swift`][feather] | AltStore fields. `size` is left out when unknown | Not rejected by the decoder, so every variant is kept. How the app lists duplicates is unverified (see notes) | Not tested |
| KSign | `repo.ksign.json` | KSign source code [`AltSourceKit/…/ASRepository.swift`][ksign]: the same decoder as Feather | AltStore fields plus the ESign-style flat `versionDescription` alongside `version`, `versionDate`, `downloadURL` and `size`. `size` is left out when unknown | Not rejected by the decoder (same as Feather), so every variant is kept. How the app lists duplicates is unverified | Not tested |
| ESign | `repo.esign.json` | No official specification. Community sample sources: [DouDuo][es1], [CN-CodeMan/AppStore][es2], [IPALibrary][es3], [Minecraft_Downloads][es4] | Source: `name`, `identifier`, `sourceURL`, `sourceicon`, `message`, `payURL` (empty), `unlockURL` (empty), `apps`. App (one entry per listing, its latest build): `name`, `bundleIdentifier`, `version`, `versionDate` (`yyyy-MM-dd`), `versionDescription`, `subtitle`, `localizedDescription`, `downloadURL`, `iconURL`, `size` (string of bytes) | No. The samples repeat bundle IDs (one entry per build), so every variant is kept | Not tested |
| Scarlet | `repo.scarlet.json` | No official specification. Sample repositories [`repo.json`][sc1] and [`scarlet.json`][sc2] in DebianArch64/Scarlet | `META` (`repoName`, `repoIcon`) and one array per section. Item: `name`, `version`, `down`, `category`, `bundleID`, `icon`, `dev`, `description`, `changelog`, `screenshots` | No. The samples repeat bundle IDs, so every variant is kept | Not tested |

Every format writes the variant label into the name (`YouTube (uYou+)`), so distinct mods of one bundle ID stay
distinguishable in installers that keep them all (`ExportJson.DisplayName`).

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
- An app with no icon gets the repository icon (`Publication:IconUrl`) as a placeholder. When no repository icon is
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

`GET /custom/{installer}.json?categories=games,apps&limit=1000&updatedWithin=30&minScore=70&sources=1,2&verified=true`

- `installer` must be one of `altstore`, `sidestore`, `livecontainer`, `feather`, `esign`, `ksign` or `scarlet`.
  Anything else returns 404.
- `categories`: comma-separated category slugs (`games`, `apps`, `emulators`, `utilities`, `developer-tools`,
  `unknown`).
- `limit`: 1 to 1000, default 1000. When the limit applies, the most recently updated listings are kept.
- `updatedWithin`: 1 to 365 days, counted from the time the output is built.
- `minScore`: 0 to 100.
- `sources`: up to 50 source ids.
- `verified`: `true` or `false`.

Unknown parameters, repeated parameters and bad values return 400 with RFC 9457 problem details, with errors listed
per parameter. Validation runs before any cache or conditional-request handling.

The output is the same document as the installer's static file, built with the same filter code. It has two
differences: `sourceURL` is the canonical custom URL, and the identifier is
`{RepositoryIdentifier}.custom.{installer}.{hash}`, so installers that key sources by identifier can add it next to
the static file. Equivalent queries (any order, case of names, defaults written or omitted) share one canonical form,
one cache entry and one ETag.

How outputs are built and cached:

- Outputs are cached in memory, bounded by `CustomRepos:CacheSizeLimitBytes` (default 64 MiB). Each output is
  reused for `CustomRepos:CacheSeconds` (default 300) within the current publication generation.
- The catalog snapshot is loaded at most once per catalog revision and shared by all builds.
- Responses send `Cache-Control: public, max-age=300` and a strong ETag over generation, canonical query and content.
  A matching `If-None-Match` gets 304.
- Before the first publication the endpoint answers 503.
- The endpoint is rate-limited by the `custom-repo` policy.

## Updating this document

When an installer is tested on a device, record the installer version, the iOS version, the file and the date, and
replace "Not tested" with the result. Re-check the referenced source files when an installer releases a new version.
The links are pinned to the commits that were read.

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
