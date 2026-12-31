# Source formats: detection and field mapping

This page covers the upstream document formats IPAHub reads (spec §5, §6 and §14). The adapters are in
`src/IPAHub.Application/Sources/Adapters/` and the tests in `tests/IPAHub.UnitTests/Adapters/`. Every fixture in
`tests/IPAHub.UnitTests/Fixtures/{esign,scarlet,github}/` is synthetic: the names, bundle IDs and URLs are made up,
and none of them are copied from a real repository.

## Rules common to all adapters

| Concern | Behaviour |
|---|---|
| Unusable root | `SourceFormatException`. This covers the wrong root type, a missing `apps` array (AltStore/ESign), no `META` object and no sections (Scarlet), a root that is not a release (GitHub), and a missing bundle ID or name in the source settings (GitHub). |
| Bad entry | Skipped and reported as a `ParseIssue`, never thrown. Codes: `not_object`, `missing_name`, `bad_bundle_id`, `bad_version`, `no_versions`, `missing_tag`, `no_ipa_asset`, `multiple_ipa_assets`, `drafts_skipped`, `duplicate_bundle_id`, `entry_limit`, `version_limit`, `issue_limit`. |
| Wrong JSON types | Read as null. Strings may also be given as numbers (`"size": "123"`, `"version": 2`). |
| Strings | Trimmed and capped at the field cap or `ParseLimits.MaxStringLength`, whichever is smaller. A cap never splits a surrogate pair. An escape that is not valid UTF-16 (`"\ud800"`) reads as null. |
| URLs | Must be https and absolute, with no userinfo and at most 2048 chars. `http:`, `javascript:`, `data:`, `ftp:`, `itms-services:`, relative and `user:pw@` URLs read as null. The canonical form keeps the query string byte for byte, because signed URLs depend on it. |
| Sizes | Only positive integers are kept. Zero, negative, out-of-range and non-numeric sizes are unknown (null). |
| Dates | ISO-8601 and common date-only forms, or unix seconds/milliseconds. Dates before 2007, after now + 2 years, or unparseable read as null. When several keys are allowed, the first key with a usable date wins. |
| SHA-256 | 64 hex characters, optionally prefixed with `sha256:`. Stored in lower case. Anything else is null. |
| Duplicate bundle IDs | Kept and reported as `duplicate_bundle_id`. Different names under one bundle ID are legitimate variants (spec §8), and the normalizer merges exact repeats. |
| Modification | Set to `Modified` only from an explicit upstream label, such as a section or category that is whole-word `tweaked`, `tweaks`, `tweak`, `modded`, `mods`, `modified`, `hacked` or `hacks`, or from the GitHub source's settings. App names never set it. |
| Limits (`ParseLimits`) | `MaxEntries` (counted across all Scarlet sections), `MaxVersionsPerEntry` (per variant for GitHub), `MaxScreenshotsPerEntry`, `MaxStringLength`, `MaxIssues` (then one `issue_limit` issue), `MaxLinkedSources`. `MaxDepth` is enforced by `JsonDocument` during ingestion. |
| Linked sources | https URLs from `sources` / `repos` arrays, given as strings or objects with `url`/`sourceURL`/`source`/`link`/`repoURL`. Scarlet also reads `linkedSources` and `META.sources`/`META.repos`. They are de-duplicated and used for discovery only. |
| Raw JSON | A bounded subset of source-specific keys, at most 4 KiB, with no value over 1 KiB and no invalid UTF-16. |

## Detection

`AdapterRegistry.Detect` asks every adapter for a confidence score from 0 to 100. It picks the highest score, but
never one below 50 (`AdapterRegistry.MinConfidence`). When two scores tie, it uses a fixed order: AltStore, ESign,
Scarlet, GitHubReleases, GitLabReleases. The order does not depend on DI registration order. An adapter that throws while detecting
scores 0.

| Document shape | AltStore | ESign | Scarlet | GitHub |
|---|---|---|---|---|
| `apps[]`, at least one app has `versions[]` | 70–100 | ≤ 40 | 5 | 0 |
| `apps[]`, all flat, with no ESign markers or `sourceURL` (AltStore legacy) | 55 | 45 | 5 | 0 |
| `apps[]`, all flat, with a root `sourceURL` | 55 | 60+ | 5 | 0 |
| `apps[]`, all flat, with `down` links or ESign root/app keys | 25 | 75–100 | 5 | 0 |
| `apps: []` with a name or identifier | 55 | 0 | 5 | 0 |
| Object with `META` and section arrays of `down`/`bundleID`/`dev` items | 0 | 0 | 90 | 0 |
| Array of objects with `tag_name` and `assets[]` | 0 | 0 | 0 | 90 (60 if only some match) |
| Single object with `tag_name` and `assets[]` | 0 | 0 | 0 | 80 |

The `apps` and `META` keys are matched case-sensitively for detection, because a Scarlet section named `Apps` is not
an AltStore `apps` array. A root `META` object caps AltStore and ESign at 20. In a document with `META`, a section
literally named `apps` is still read as a Scarlet section.

ESign markers (unverified, see Research sources): app keys `down`, `lock`, `isLanZouCloud` and `versionType`; root keys
`sourceicon`, `payURL` and `unlockURL`.

A flat document can be read as either AltStore legacy or ESign. The ESign parser accepts every app and version field
the AltStore flat mapping reads, and keeps every raw key it keeps, so the parsed entries come out identical either way
(this is tested). What differs is `ParsedSource.Format`, the schema label (`v1` versus `esign-flat`) and the root icon
keys. ESign reads `sourceicon` as well as `iconURL`. Note that IPAHub's own AltStore export carries `sourceURL`, so a
flat AltStore document with `sourceURL` is labelled ESign; this is harmless because the entries are the same.

## AltStore (`AltStoreAdapter`, `altstore/3`)

| Upstream | Parsed |
|---|---|
| root `name`, `identifier`, `description`/`subtitle`, `iconURL`, `website` | `Meta`; schema `v2` if any app has `versions[]`, else `v1` |
| `name`, `bundleIdentifier`/`bundleID` | `Name`, `BundleId`, `ExternalEntryId` |
| `developerName`, `subtitle`, `localizedDescription`/`description`, `iconURL`, `category` | `Developer`, `Subtitle`, `Description`, `IconUrl`, `CategoryHint` |
| modification label in `category` (not part of AltStore's own category set, so normally absent) | `ModificationHint = Modified` |
| `beta: true` | `VariantHint = "beta"` |
| `screenshots` (array of strings or `{imageURL}`, or `{iphone:[], ipad:[]}`), `screenshotURLs` | `Screenshots` |
| `versions[].version`, `buildVersion`, `date`/`versionDate`, `downloadURL`, `size`, `minOSVersion`, `sha256`, `localizedDescription` | `ParsedVersion` |
| legacy flat `version`, `versionDate`, `downloadURL`, `size`, `versionDescription` | one `ParsedVersion` |
| `tintColor`, `category`, `beta`, `patreon`, `appPermissions`, `headerURL`, `marketplaceID` | `RawJson` |

## ESign (`ESignAdapter`, `esign/1`)

| Upstream | Parsed |
|---|---|
| root `name`, `identifier`, `description`/`subtitle`/`message`, `sourceicon`/`iconURL`/`sourceIcon`/`icon`, `website` | `Meta`; schema `esign-flat` |
| `name`/`appName` | `Name` |
| `bundleIdentifier`/`bundleID`/`bundleId` | `BundleId`, `ExternalEntryId` |
| `developerName`/`developer`/`dev` | `Developer` |
| `localizedDescription`/`description`/`desc` | `Description` |
| `iconURL`/`icon`/`iconUrl` | `IconUrl` |
| `category`, else a non-numeric `type`/`appType` | `CategoryHint`; a numeric `type` code goes only to `RawJson`, because its meaning is undocumented |
| modification label in that category | `ModificationHint = Modified` |
| `beta: true` | `VariantHint = "beta"` |
| `version`/`versionString`, `buildVersion`/`build`, `versionDate`/`date`/`updated`/`updateDate`, `downloadURL`/`down`/`download`, `size` (number or numeric string), `minOSVersion`/`minOS`, `sha256`, `versionDescription`/`changelog` | one flat `ParsedVersion` |
| `versions[]` (same keys; changelog also `localizedDescription`) | `ParsedVersion`s; the flat fields are used only when no nested version is usable |
| `screenshots`, `screenshotURLs` | `Screenshots` |
| the AltStore raw keys plus `type`, `lock`, `isLanZouCloud`, `versionType`, `appType` | `RawJson` |

## Scarlet (`ScarletAdapter`, `scarlet/2`)

| Upstream | Parsed |
|---|---|
| `META.repoName`/`name`, `repoIdentifier`/`identifier`, `repoDescription`/`description`, `repoIcon`/`icon`, `repoWebsite`/`website` | `Meta`; schema `scarlet` |
| every other top-level array (except the case-sensitive keys `META`, `sources`, `repos`, `linkedSources`, `apps`, `news`, `featured`) | a section; its items are entries |
| section name | `CategoryHint` and a tag. In a modification-labelled section such as `Tweaked`, an item's own `category` is the hint instead, because the section describes how the build was made. In a section named `apps`, an item with `type` 2 is hinted `Games` (observed at AppTesters, where every such item is a game; other codes have no known meaning) |
| section or item `category` with a modification label | `ModificationHint = Modified` |
| item `category` | tag (and the hint, as above) |
| `name`, `bundleID`/`bundleIdentifier`/`bundleId` | `Name`, `BundleId`; `ExternalEntryId = "<section>/<bundleID>"` |
| `dev`/`developer`/`developerName`, `description`/`localizedDescription`, `icon`/`iconURL`, `subtitle` | `Developer`, `Description`, `IconUrl`, `Subtitle` |
| `version`, `down`/`downloadURL`/`download`, `build`/`buildVersion`, `date`/`versionDate`, `size`, `minOS`/`minOSVersion`, `sha256`, `changelog`/`versionDescription` | one flat `ParsedVersion` (Scarlet items usually carry no date or size, so those stay null) |
| `versions[]` (same keys; changelog also `description`) | `ParsedVersion`s |
| `screenshots` | `Screenshots` |
| `banner`, `appstore`, `contact`, `enableBackup`, `category`, `devIcon`, `debs` | `RawJson` |

## GitHub releases (`GitHubReleasesAdapter`, `github-releases/4`)

The input is the response of `GET https://api.github.com/repos/{owner}/{repo}/releases`, which is an array. A single
release object, as returned by `/releases/latest` or `/releases/tags/{tag}`, is also accepted.

| Upstream | Parsed |
|---|---|
| `draft: true` | skipped (counted in `drafts_skipped`) |
| `prerelease: true` | a second entry with `VariantHint = "beta"` and `ExternalEntryId = "<bundle>#beta"`; omitted when the settings say `includePrereleases: false` |
| `tag_name` | `VersionRaw` (raw, not stripped of `v`) |
| `published_at`, else `created_at` | `ReleaseDate` |
| `body` | `Changelog` |
| every asset whose `name` ends in `.ipa` (case-insensitive), has `state` `uploaded` if a state is given, and has an https `browser_download_url` | opened by ingestion; one file per app and release is that app's `DownloadUrl` (see below) |
| the asset's `size` | `SizeBytes` |
| the asset's `digest` (`sha256:<hex>`) | `Sha256Claimed` |
| `html_url` of the newest listed release | `RawJson` |

Which app a file holds is read from the file, never guessed from its name ([ADR 0017](../adr/0017-app-files-by-content.md)).
A file with the bundle ID of the settings is the source's own app, under any name. A file with another bundle ID is an entry
of its own, named by the file, unless it is held back. `assetPattern` only chooses between several files of the same app.
A file that cannot be opened is taken for the source's own app when its name matches `assetPattern` (or it is the first
`.ipa`, without a pattern). An app without a file in `/releases/latest` is looked for in the newest 100 releases.

The settings give the source's own app its name, description and developer. The release JSON has no icon: without an
`iconUrl` setting, ingestion reads it from the newest app file ([ADR 0015](../adr/0015-icons-from-app-files.md)); the repository owner's picture is never used. A build is
never labelled with a developer unless the settings say so.

## GitLab releases (`GitLabReleasesAdapter`, `gitlab-releases/2`)

The input is the response of `GET https://gitlab.com/api/v4/projects/{id}/releases` (an array), or of
`/releases/{tag}` (one object). A self-hosted GitLab has the same address on its own host. Use the numeric project ID.
It shares its logic with the GitHub adapter (`ReleaseListAdapter`); only the field names differ.

| Upstream | Parsed |
|---|---|
| `upcoming_release: true` | skipped (counted in `drafts_skipped`) |
| `tag_name` | `VersionRaw` |
| `released_at`, else `created_at` | `ReleaseDate` |
| `description` | `Changelog` |
| every one of `assets.links` whose address (`url`, else `direct_asset_url`, else the link's `name`) ends in `.ipa` and is https, sorted by app as for GitHub | `DownloadUrl` |
| a Markdown link in `description` to an `.ipa` upload of the project itself (`/uploads/...`, or `/-/project/{id}/uploads/...` when the source address has the same project ID) | `DownloadUrl` |
| `_links.self` of the newest listed release | `RawJson` |

GitLab states no size, checksum or prerelease flag, so size and SHA-256 stay unknown and there is no `beta` variant. The
settings and the icon work as for GitHub releases.

## Telegram channels (`TelegramAdapter`, `telegram/1`)

A channel is not a document on the web. Its sync stores what it finds, and the fetch builds a JSON document of its own from
that ([ADR 0016](../adr/0016-telegram-channels.md)), which only this adapter reads and detection never matches. Files with
the same bundle ID and app name are one entry; version, build, minimum iOS and icon come from the file, the date and the
notes from the post. Settings: `modification`, `developer`, `category`.

### Source settings (`Sources.SettingsJson` → `AdapterContext`)

The adapter (`AdapterContext.FromSettings`) defines which settings exist. The admin API (`SourceSettingsKeys`, checked
by `SourceSettings.Check`) accepts exactly those settings, under their canonical names, and stores them in this form
and key order:

```json
{
  "bundleId": "com.example.app",
  "name": "Example App",
  "developer": "Example Developer",
  "subtitle": "A short line",
  "description": "Longer text.\nLine breaks are allowed.",
  "iconUrl": "https://example.com/icon.png",
  "category": "Utilities",
  "modification": "OpenSource",
  "includePrereleases": true,
  "assetPattern": "Example-*.ipa"
}
```

| Key | Admin API accepts | Adapter use |
|---|---|---|
| `bundleId` | a valid reverse-DNS bundle identifier | `BundleId`; required by GitHub and GitLab releases |
| `name` | text, at most 200 characters, no control characters | `Name`; falls back to the source's registered name |
| `developer` | text, at most 200 characters, no control characters | `Developer`; never guessed when unset |
| `subtitle` | text, at most 300 characters, no control characters | `Subtitle` |
| `description` | text; line breaks and tabs allowed, other control characters not | `Description` |
| `iconUrl` | an absolute https URL (stored canonicalized) | `IconUrl`; without it, GitHub and GitLab releases use the icon in the app file |
| `category` | an `AppCategory` name, any letter case (stored as the name) | `CategoryHint` |
| `modification` | a `ModificationType` name, any letter case (stored as the name) | `ModificationHint`; an explicit administrator statement, not an inference |
| `includePrereleases` | `true` or `false` | GitHub prereleases listed as the `beta` variant; default `true` |
| `assetPattern` | text, at most 200 characters, no control characters | the file to prefer when a release has several of the same app (`*` and `?` wildcards, case-insensitive) |

- **Admin API is strict:** every key is optional, but the object must be flat, at most 4096 UTF-8 bytes, use only the
  keys above with exactly that spelling, and give each the type shown (every value but `includePrereleases` is a
  non-empty string). Anything else is rejected with a message, so a mistake is seen when it is made. An empty string or
  `{}` clears the settings.
- **Adapter is lenient:** for settings stored another way (older rows, direct database edits), it also accepts the keys
  inside an `"adapter": { ... }` object, in any letter case, and the aliases `bundleIdentifier`/`bundleID`, `appName`,
  `developerName`, `iconURL` and `modificationType`. `includePrereleases` may also be `"true"`/`"false"` or `1`/`0`.
  Wrong types and invalid values (a bad bundle ID or URL, an unknown modification) read as unset, unknown keys are
  ignored, and malformed JSON is ignored. Longer text is cut to the adapter's limits (200 characters for name,
  developer, assetPattern; 300 for subtitle; 16,000 for description; 64 for category).
- **Required values:** a GitHub or GitLab releases source needs a bundle ID; the app name falls back to the source's registered
  name.

`IngestionService` reads the settings through the `ISourceSettingsReader` port, implemented in Infrastructure by
`SourceSettingsReader` (`SELECT SettingsJson FROM Sources WHERE Id = @id`) and registered by the host. Without settings,
a GitHub releases source is rejected with `unsupported_format` and the message "GitHub releases source needs a bundle
ID in its settings …". A settings change makes the next fetch re-parse an unchanged upstream document, because the
settings are part of the parse fingerprint.

## Research sources (consulted 2026-12-17)

The Status column says how each claim was checked.
- **Opened:** the page was fetched and read.
- **File inspected:** one real repository file was fetched to read its key names. Its contents were not copied into the fixtures.
- **Not verified:** nothing primary was found.

| Format | Source | Status | What it established |
|---|---|---|---|
| AltStore | https://faq.altstore.io/developers/make-a-source | Opened | Source keys `name`, `subtitle`, `description`, `iconURL`, `headerURL`, `website`, `tintColor`, `featuredApps`, `apps`, `news`. App keys `name`, `bundleIdentifier`, `marketplaceID`, `developerName`, `subtitle`, `localizedDescription`, `iconURL`, `tintColor`, `category`, `screenshots`, `versions`, `appPermissions`, `patreon`. Version keys `version`, `buildVersion`, `marketingVersion`, `date`, `localizedDescription`, `downloadURL`, `size`, `assetURLs`, `minOSVersion`, `maxOSVersion`. The page does **not** document the legacy flat app fields (`versionDate`, `versionDescription`, app-level `downloadURL`) or the root `identifier`/`sourceURL`. The adapter accepts those from the foundation code and from the ESign file below. |
| ESign | `apps_esign.json` in one public GitHub repository that lists IPAs for ESign | File inspected | Its keys are exactly the AltStore legacy flat set: `name`, `identifier`, `sourceURL`, and `apps[].name/bundleIdentifier/version/versionDate/size/downloadURL/developerName/localizedDescription/iconURL`. It has no `versions` array. |
| ESign | Web searches for an ESign repository schema, and for the keys `sourceicon`, `payURL`, `unlockURL`, `isLanZouCloud` and `lock` | Not verified | **Nothing found.** `down` and the per-app `versions` array come from the task brief. `lock`, `isLanZouCloud`, `versionType`, `sourceicon`, `payURL`, `unlockURL` and a textual `type` come from the author's recollection of ESign-style repositories, which no source confirmed. All of them are optional extras: no ESign document needs any of them to parse, and they only raise the ESign detection score. |
| Scarlet | `scarlet_repo.json` in one public GitHub "repo" project, and its README template | File inspected | `META.repoName` and `META.repoIcon`; top-level section arrays (for example `Tweaked`); item keys `name`, `version`, `icon`, `down`, `dev`, `category`, `description`, `bundleID`, `screenshots`, `contact{web,…}`, `appstore`, `enableBackup`. |
| Scarlet | A web-search summary of community templates | Not verified | The summary reported Scarlet-style items with a `versions` array (`version`, `date`, description, download link). No such file was inspected. `banner` comes from the task brief. Both are accepted but optional. |
| GitHub | https://docs.github.com/en/rest/releases/releases | Opened | Release fields `tag_name`, `draft`, `prerelease`, `created_at`, `published_at` (nullable), `body` (nullable), `html_url`, `assets[]`. Asset fields `name`, `state` (`uploaded` or `open`), `size`, `browser_download_url`, `content_type`, `digest` (nullable). List pagination: `per_page` defaults to 30, maximum 100. |
| GitHub | https://github.blog/changelog/2025-06-03-releases-now-expose-digests-for-release-assets/ (from a search summary) | Search summary only | Asset `digest` in the form `sha256:<hex>`. |

No schema documents are published by the ESign or Scarlet projects, as far as this research found. Recheck these
mappings against real repositories during source onboarding, and add a synthetic fixture for any new variant that
turns up.

## Known limitations

- **GitHub pagination:** only the first page of a GitHub releases listing is read, because the adapter parses the one document it is given. Register the source URL with `?per_page=100` to cover up to 100 releases. Following `Link` pagination would need multi-request fetching in ingestion.
- **ESign:** the ESign-specific keys are unverified (see above).
