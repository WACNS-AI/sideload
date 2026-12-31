# ADR 0017: App files are recognised by their content

- Status: accepted
- Date: 2026-12-31
- Builds on: [ADR 0015](0015-icons-from-app-files.md)

## Context

A GitHub or GitLab releases source listed one app and picked its file by name (`assetPattern`). A developer who renamed the
file stopped the app's updates until someone corrected the pattern, and a file of another app in the same project was ignored
without a trace. On 2026-12-31 nearly all of 17,324 such sources depended on a name; 6 of 9 open incidents were renames.

## Decision

- Ingestion opens the app files (`IAppFileReader`) with the range requests of ADR 0015 and reads the bundle ID, the name and
  the icon. The bundle ID decides which app a file is. `assetPattern` only chooses between several files of the same app.
- A file with another bundle ID becomes an app of its own, named by the file.
- Another source of the same project that lists an app keeps it, so sources never list each other's apps.
- An app other than the source's own is held (`Quarantined`) when its file is an App Store copy, contains a tweak or a
  library known from modified apps, was repacked (Cyan, ESign) or holds the data of a console, GameMaker or Ren'Py game, when
  the file is made for another device (Apple TV, Apple Watch, Vision Pro), when
  its name is that of a well-known or modified app, when another owner's project already lists its bundle ID, or when the App Store
  has an app with that bundle ID. The last two are not asked when the bundle ID has the prefix of the source's own app. Until
  the App Store has answered, the app is not listed. An administrator approves or rejects it; the decision always wins.
- The source's own app is never held for such a sign, because an administrator approved the source. The sign is recorded and shown
  on the page "App files".
- Of several builds of one app in a release, one that runs on an iPhone or iPad comes before one for another device, whatever
  `assetPattern` says.
- A listed file that is held or rejected later is withdrawn at once, without the days a removed listing stays.
- Editions with the same bundle ID and different names in one release are apart, also for a decision.
- Every file found has a row in `SourceAppFiles` with its state and the reason, listed or not, also after the project
  removes it.
- When an app the source lists has no file in `/releases/latest`, or in the first page of `/releases`, the newest 100
  releases are read. If they cannot be read the fetch fails, so nothing is taken for removed.
- A file is opened once, 12 at most per fetch; the rest follow at the next fetches. Older files with the expected name are
  not opened, unless an opened one turned out to be another app. A file that cannot be opened counts by its name, as before.

## Consequences

- The first fetch after the release opens the newest files of every such source again, spread over their normal schedule. Files
  come from GitHub's file servers and do not count against its API limit. One more API request is made per change of a project
  that does not have all its apps in the newest release.
- An app whose developer changed its bundle ID appears under the new one, as on an iPhone, and the old one stays at its last
  version while the newest 100 releases still have it; after that it is removed like any app a source drops.
- The bundle IDs of new apps with another prefix are sent to the App Store's public lookup.
- The checks hold back what looks suspicious. They do not prove that an app is clean: they read
  the names of the parts in a file, not its code, so spyware built into an app under a plain name is not found.
