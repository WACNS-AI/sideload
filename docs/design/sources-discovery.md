# Sources discovery, installer selection and builder hand-off

Status: design for one release. All five priorities ship together; nothing is rolled out in steps.
Scope: iOS IPA source feeds only. Sideload lists metadata and upstream links; it hosts no IPA files.

## 1. What was inspected

Pages `sources`, `source`, `builder`, `install`, `app` (HTML, `js/pages/*.js`, `js/ui.js`, `css/site.css`), the
public API (`PublicApiEndpoints.cs`, `SourceQueries.cs`, `CatalogQueries.cs`, `PublishedFilter.cs`), the filtered
exports (`CustomRepoEndpoints.Impl.cs`, `CustomRepoQuery.cs`, `CustomExportService.cs`, `Exporting.cs`, the
exporters), the unit, integration and end-to-end tests, and pull requests #1 to #3. Two reference sites were read for
their workflows only. None of their content, source lists or wording is reused.

## 2. Gaps against the brief

| # | Priority | Gap today |
|---|---|---|
| G1 | 1 Scan | A source card is about 280 px tall at 320-390 px and the filter panel about 275 px, so a phone shows one card. Trust, health and count sit below the URL and description. |
| G2 | 1 Scan | "Never fetched successfully" is shown as "Unknown". The last attempt time and the failure streak are not in the list response. Exact times exist only as hover titles. |
| G3 | 1 Scan | "Entries" is the upstream feed's entry count. No number says how many apps Sideload publishes from a source, and nothing says how many entries an installer feed holds. |
| G4 | 1 Scan | Nothing shows that a card is a link. Badges are dead zones. The detail page's back link drops the filters. |
| G5 | 1, constraint | "Active" reads as approval and "Trust" as a safety rating. Publication rights are never shown. The only explanation is a tooltip. |
| G6 | 2 Filters | No category filter, no total, no counts, no Clear, no mobile collapse. URL values with different case are ignored but stay in the address bar. A typed search creates no history entry. Loaded pages and scroll are lost on return. |
| G7 | 3 Add a feed | From a card: open the page, scroll, expand a disclosure, pick one of five equal buttons. No Copy URL for the source's Sideload feed, nothing for ESign and Scarlet, no remembered installer, no fallback text when a deep link opens nothing. |
| G8 | 3, constraint | Generated filtered links use the query form (`/custom/x.json?sources=12`). The server's own documentation says AltStore and SideStore identify a source by its URL without the query string, so two such feeds share one identity there. |
| G9 | 3 Copy | `ui.copy` does not handle a rejected clipboard write: no message, no fallback. |
| G10 | 4 Builder | The builder reads only `?installer=`. No page links into it with a source. Its state is not in the URL. It shows no summary, no feed count and no in-page preview. On a phone the result sits below two screens of options. |
| G11 | 5 Overlap | On the app page one badge carries three meanings (app, variant, source). Provenance is last on the page and per app, not per variant. Links from several sources look interchangeable; hashes are never compared. Channel (beta) is only text inside a label. Variant choice is not in the URL. |
| G12 | Mobile | Long unbroken names overflow titles on the source card, source header and app header. The 50-bar health strip clips its newest bars below 375 px. No test checks horizontal overflow at phone widths. |

## 3. Decisions

### 3.1 Three numbers, three labels

| Number | Field | Meaning | Label |
|---|---|---|---|
| Upstream entries | `entryCount` | Entries parsed from the publisher's feed at the last applied fetch | "N entries in the publisher's feed" |
| Published apps | `publishedAppCount` (new) | Distinct apps Sideload lists from this source under the public listing rule (`PublishedFilter`). Equals the "Apps from this source" list | "N apps" |
| Feed entries | `X-Entries` header (new) | App entries written to one installer feed of the current publication, after that format's own rules (for example one entry per bundle ID) | "This feed contains N app entries" |

They can differ. The feed applies export rules the list does not: one preferred link per version, no listings from a
source that has been Offline longer than the freshness window, and each format's own rules. The feed count therefore
always comes from the feed itself, on demand, never from the other two numbers.

### 3.2 Three label families, never merged

| Family | Values | Wording |
|---|---|---|
| Fetch status | Active, Degraded, Offline | "Fetch OK", "Fetch degraded", "Fetch offline", plus "Fetched 2 hours ago" or "No successful fetch yet" |
| Publisher review | PublisherVerified, CommunityReviewed, Unreviewed | "Publisher verified" (provenance only), "Community reviewed", "Unreviewed" |
| Listing rights | Permitted (every public source) | "Listing permitted", linking to Transparency |

A visible legend ("What do these labels mean?") explains each family in text on Sources, source detail and the
builder. No label or sentence makes a safety claim about an app or a source.

### 3.3 Feed URL form (deliberate change of generated links)

Filtered feed links are generated in the canonical path form the server already serves and names as canonical (in
the `Link: rel="canonical"` header for every format, and in `sourceURL` for every format except Scarlet, which has no
such field): `/custom/{installer}/limit=1000_sources=12.json`. The unfiltered link stays `/custom/{installer}.json`.
Every existing route, including the query form shipped in pull requests #1 and #2, keeps answering. The reason is the
identity collision described in G8. That collision is taken from the server's code comments; it has not been
reproduced on a device.

### 3.4 Installer selection

One shared "Add to installer" block is used everywhere: installer select, Add link, feed URL with Copy, feed count,
fallback help, JSON link, builder link. It remembers the installer the user last chose in `localStorage`
(`ih-installer`) and offers it first. ESign and Scarlet have no add link and are offered as copy-only with a sentence
saying so. Nothing detects whether an installer is installed.

### 3.5 Variants

A variant shows its build type (`Original`, `Open source`, `Modified`, or "Build type not stated") and a channel chip
only when an upstream source stated one. Today the only stated channel is beta. No source states "nightly" or
"stable", so neither is shown, and an unlabelled variant is never called stable.

### 3.6 Not in this release

- A stored channel column and nightly/stable evidence from ingestion.
- A public "similar name" hint. Name similarity stays a review signal for administrators; bundle IDs and variant
  metadata are shown so overlaps can be investigated.
- Observed (downloaded) hashes. No job computes them, so "identical file confirmed" cannot appear yet.
- Aligning the public listing rule with the exports' Offline freshness rule.
- Adding Install to the mobile bottom navigation.
- The installer name and the feed count in the builder's sticky bar (section 7). The bar ships with its three buttons
  only. The shared script now sizes the room for the bar from its real height, so a one-line status is possible; it
  was not added in this release.

## 4. Prioritized changes

| Rank | Change | Priority |
|---|---|---|
| 1 | Compact source rows: name, fetch status, publisher review, published app count, fetched and changed times | 1 |
| 2 | Shared "Add to installer" block with remembered installer, Copy URL, feed count and fallback text | 3 |
| 3 | Path-form feed URLs from one helper; copy fallback fixed | 3 |
| 4 | Filters: status chips with counts, publisher review, category, sort, Clear, mobile collapse, URL state, restore on return | 2 |
| 5 | Source detail: status block, feed block at the top, publisher's feed separated, category filter for its apps | 1, 3 |
| 6 | Builder: deep links from Sources and source detail, URL state, selection summary, feed count, in-page preview, sticky action bar on phones | 4 |
| 7 | App page: sources per variant, provenance moved up, preferred link marked, hash agreement, build type and channel chips, `?variant=` | 5 |
| 8 | Install page: remembered installer first, steps that match the Add button | 3 |
| 9 | Overflow fixes and phone-width tests | constraint |

## 5. Sources directory (`/sources`)

### What changes

- Each source is a compact row. Line 1: icon, name (links to the detail page, whole row tappable, chevron at the end).
  Line 2: fetch status badge and publisher review badge. Line 3: "37 apps · Fetched 2 hours ago · Changed 3 days ago".
  Line 4: actions.
- The description (one line) and host name appear from 576 px. The full URL, quality and upstream entry count move to
  the detail page.
- One note under the summary: "“Add to …” buttons open your installer with a feed. This has not been tested on an
  iPhone. If nothing opens, use More or Add feed to copy the feed URL." (Reworded at integration: the note is static,
  so it has to hold with and without a remembered installer, and it carries the statement that the hand-off is
  untested, which section 10 asks for next to the Add buttons.)
- Row actions sit above the row link: "Add to {installer}" (direct deep link, when an installer is remembered, it has
  an add link, the source has published apps and is not Offline) with "More", otherwise "Add feed". Both open the
  shared block in a dialog. A checkbox "Select" adds the source to a builder selection.
- A selection bar appears when one or more sources are selected: "3 sources selected", "Build repository" (opens
  `/builder?sources=…`), "Clear". The selection survives filter changes and "Load more" within the tab. From 992 px
  the bar keeps its place after the list and sticks to the bottom edge of the window while that place is further
  down, so it is in view from the moment a source is selected (changed at integration: the shared contract below
  says "static from 992 px", which left the bar off screen under 30 to 200 rows). The announcement of the first
  selection says that the link follows the list.
- Filters: search (always visible), status chips with counts ("All 70", "OK 61", "Degraded 6", "Offline 3"),
  sort (always visible: Name A-Z, Most apps, Fewest apps, Recently changed), and a collapsible panel below 992 px with
  Publisher review, Category (with source counts) and "Clear filters". The toggle shows the number of active filters.
- Summary: "Showing 30 of 70 sources."
- Legend: "What do these labels mean?" under the filters.

### Interaction

- Every control applies at once. Search applies 400 ms after typing stops.
- URL parameters: `q`, `status`, `trust`, `category`, `sort`. A pasted URL reproduces controls and results. Values are
  matched without regard to case; unknown or over-long values are dropped and the address bar is rewritten. The old
  values `sort=EntriesDesc|EntriesAsc` map to Most apps and Fewest apps.
- History: a chip, a select, Clear and the first keystroke of a search each add one history entry; further typing
  replaces it. Back therefore returns to the previous filter set in one step.
- Returning from a source restores filters, the number of loaded rows (one request, up to 200) and the scroll position.
  The detail page's back link returns to the filtered list.

### Mobile layout (320-390 px)

- One column, 8 px between rows. Row height at 390 px with a name of up to 30 characters: at most 172 px, so four rows
  (712 px with gaps) fit in the 720 px between the sticky header and the bottom navigation at 390 x 844.
- Above the list: page title with one sentence, search, one line with "Filters" and Sort, status chips (wrapping, never
  a hidden scroller), summary. With filters collapsed the first row is visible without scrolling at 390 x 844.
- Names wrap anywhere and clamp at two lines. Facts wrap; nothing is truncated with an ellipsis except the optional
  description.
- Row action buttons are at least 40 px high and 8 px apart, also where they wrap to two lines (320 px with a long
  installer name); the checkbox has a 44 px hit area. Status and review badges are part of the row link.
- The selection bar is fixed above the bottom navigation and the page gets matching bottom padding while it shows. A
  box that is ticked where the bar appears is scrolled clear of it.

### Data

`GET /api/v1/sources` with new `category` filter, new sorts `AppsDesc`, `AppsAsc`, `ChangedDesc`, and new fields
`lastFetchAt`, `consecutiveFailures`, `rights`, `publishedAppCount`, `categories`. `GET /api/v1/sources/summary` gives
the matching total and counts by status, review and category for the current filters.

### States

| State | Shown |
|---|---|
| Loading | Skeleton rows of the final row height; summary "Loading sources…" |
| Empty, no filters | "No sources found" with a link to Submit; summary "No sources found." |
| Empty, filters set | "No sources match these filters" with "Clear filters"; summary "No sources match these filters." |
| First page fails | Error box with "Try again" for retryable errors; summary "Sources could not be loaded." |
| Later page fails | Loaded rows stay; toast; "Load more" enabled again |
| Summary request fails | Chips without counts; summary "Showing 30 sources. More available." No total is guessed |
| `publishedAppCount` missing | The apps fact is omitted, never shown as 0 |
| Never fetched | "No successful fetch yet" |

## 6. Source detail (`/source/{id}`)

### What changes

1. Back link returns to the filtered list.
2. Header: icon and name (wraps anywhere). Description clamped to three lines with "Show more".
3. Status block with three labelled rows: Fetch status (badge, "Fetched …" with the exact date in text, failure streak
   when above zero), Publisher review (badge and one sentence), Listing rights. Then "37 apps published on Sideload ·
   120 entries in the publisher's feed".
4. "Add to your installer": the shared block, open by default, for the feed of this source's published apps. One line
   states that it adds a feed and that app cards below open Sideload pages.
5. "Publisher's original feed": the upstream URL with Copy, "Open feed", Website, and a sentence that this file is the
   publisher's own and is not filtered by Sideload.
6. Freshness, Quality and Fetch health as today, with exact times visible, the newest fetches always visible in the
   strip, and the fetch log as stacked rows below 576 px.
7. "Apps from this source": category and build-type filters kept in the URL (`category`, `modification`). Cards do not
   show the app-wide verified badge here and say "Also in N other sources" when the app is shared.
8. "Report this source" moves to the end of the page.

### Mobile layout

Everything below the header is full width. Primary button 44 px high and full width below 576 px. The feed URL sits in
a read-only field that scrolls inside itself. No element is wider than the viewport with a 60-character unbroken name,
a 4000-character description and a 300-character URL.

### Data

`GET /sources/{id}` (with the new summary fields), `/sources/{id}/health`, `/sources/{id}/apps?category=&modification=`,
and one `HEAD` of the feed URL for the selected installer. The three requests for detail, health and apps start
together.

### States

| State | Shown |
|---|---|
| Loading | Skeletons per block |
| Not found | "Source not found" with "All sources" |
| Feed count loading | "Checking this feed…" |
| Feed has entries | "This feed contains N app entries." |
| Feed empty | "This feed is currently empty. Some installers reject an empty feed." A feed limited to chosen sources adds "A feed carries one link per version, so a version that another source also lists can appear under that source instead. A source that has been offline for a long time is left out of feeds." (not when the caller knows the source lists no apps: `emptyNote: false`) Add becomes a secondary button; Copy stays |
| Feed check fails or is rate-limited | "Could not check this feed right now." Add and Copy stay usable |
| No publication yet (503) | "No catalog has been published yet." |
| Health fails | Error with retry in the health panel only; the status block still shows what the detail response gave |
| No published apps | "No published apps" in the list; the feed block still shows the measured feed count |

## 7. Repository Builder (`/builder`) and Install (`/install`)

### What changes in the builder

- Deep links: `/builder?sources=12,15&categories=games&installer=sidestore` preselects everything. Sources and source
  detail link to it. Ids that are no longer listed are removed and a note says how many.
- The whole form is mirrored into the page URL (`installer`, `categories`, `sources`, `limit`, `updatedWithin`,
  `minScore`, `verified`, `sort`) with `replaceState`, so a selection can be shared and survives a reload or a return from an
  installer. Back leaves the builder in one step.
- The remembered installer is preselected when the URL names none.
- Source rows show fetch status, publisher review and published app count. Selected rows are listed first and the text
  filter never hides a selected row.
- Categories: with sources selected, each category says in how many of the selected sources it has published apps;
  categories with none are marked "none in selection". Counts across sources are not added up.
- Output panel: a sentence describing the selection with removable chips, the URL with Copy, the feed count, the Add
  link, "Preview" (in-page: entry count, size, first app names, a truncated JSON excerpt) and "Open full JSON".
- "Reset all".
- No filters: a note points to the complete ready-made repository for the chosen installer and no feed request is made.
  When the feed count equals the limit: "Showing the N most recently updated; narrow the filters to see everything."
- Ready-made repositories are grouped (by installer, other editions, data files) in collapsed groups on phones.

### Mobile layout

Below 992 px a sticky action bar above the bottom navigation shows the installer, the feed count and the buttons Add,
Copy and Preview, so the result is reachable while options change. Source rows wrap to two lines; the option box is
taller on phones.

As built, the bar is one row with the three buttons only. The Add button names the installer where the installer has
an add link; the feed count and the texts for an empty or invalid feed stay in the output panel, whose status region
announces them. A text row above the buttons made the bar 96 to 112 px high, more than the room the shared bar kept
free, so it was taken out while the page was built (`BuilderPage_bar_is_one_row_of_three_actions`). This is a
deviation from the paragraph above that was kept at integration; see section 3.6.

The legend "What do these labels mean?" sits under the source list, for the badges on its rows.

### Data

`/categories`, `/sources` (fields `status`, `trust`, `publishedAppCount`, `categories`), `/repositories`, and the feed
itself: `HEAD` for the count 600 ms after the last change, `GET` for the preview on request. Both count against the
`custom-repo` limit (30 a minute), so neither runs on every keystroke.

### States

Loading skeletons per list. Invalid limit or more than 50 sources: field error, empty URL, Add, Copy and Preview
disabled (as today). Preview: loading, empty feed warning, 400 with the server's per-parameter messages, 429 with the
wait time, 503 "No catalog has been published yet", network error with Retry. A failed preview or count never
disables Copy or Add.

### Install page

The remembered installer's section comes first and is marked "Your installer" with "Change". Steps start with the Add
button where one exists and offer copying as the alternative. Each section says it adds Sideload's full catalog feed.
Anchors and sections are unchanged.

## 8. App page: overlap and variants (`/app/{id}`)

- Header: "Listed by 3 sources · 1 publisher-verified source", linking to the sources section. The bare verified badge
  is replaced by "N of M variants from a publisher-verified source".
- Variants: build type chip, channel chip when stated, the number of sources, and the bundle ID when it differs from
  the app's. Two variants with the same label get the build type appended, and the stated channel when there is one
  ("Name (Original)" and "Name (Original, Beta)"; added at integration, when a beta listed next to the regular build
  of the same type got the same name). The chosen variant is in the URL (`?variant=`); links from Home and Updates
  carry it. The default is deterministic: publisher verified first, then
  not modified and no channel, then most sources, then newest.
- "Sources listing this app" moves above the versions. Each row: source name ("Source page"), fetch status, publisher
  review ("Publisher-verified source"), which variants it lists, first and last seen, and "Add feed" for that source.
- Versions: downloads are ordered by the rule the feeds use. The first is marked "Preferred by Sideload's feeds"; the
  rest are under "N other sources list this version". The explainer says the published feed can lag behind this page
  until the next publication. The button reads "Download from {host}".
- Hash agreement per version: "Sources state the same SHA-256 (not checked by Sideload)", or a warning "Sources state
  different hashes. These may be different files." "Identical file confirmed" is reserved for equal observed hashes.
- A merged app's old address leads to the app it was merged into.
- States: if the sources request fails, variants still render without source counts and the header summary is omitted.

## 9. Acceptance criteria

### Shared filters
1. `q`, `status`, `trust`, `category`, `sort` are in the URL; a pasted URL reproduces controls and results.
2. Values match without regard to case; unknown or over-long values are dropped and the URL rewritten; the page never
   sends a request the API answers with 400.
3. One tap clears all filters, from the panel and from the empty state.
4. Back returns to the previous filter set in one step per explicit action, including a search. Forward re-applies it.
5. Returning from a source restores filters, loaded rows and scroll position, with and without the back-forward cache.
6. `category` lists only sources with at least one published app in that category; an unknown slug gets 400 from the API.
7. Builder state round-trips through its URL; unknown ids are dropped with a visible note.

### Pagination
8. No duplicates or omissions across pages for every sort, including ties and null keys; a cursor from another sort
   gets 400.
9. Changing a filter discards the cursor and aborts the request in flight.
10. After "Load more", focus stays on the button or moves to the first new row; a failed later page keeps loaded rows.
11. The summary gives loaded and matching counts from the API and is updated for loading, empty and error states.

### Installer selection
12. The remembered installer is offered first on Sources, source detail, builder, install and app pages. A URL
    `?installer=` wins without overwriting the stored choice.
13. All seven installers are selectable in the shared block. ESign and Scarlet show no add link and say why.
14. Add links keep the existing schemes. Filtered feeds use the path form; unfiltered links are unchanged.
15. The shared block and its dialog state what the feed contains, that it adds a feed, and show the fallback line next
    to the Add link. A row-level Add link has the dialog one tap away ("More") and the page carries one fallback note.
16. The feed count comes from the feed's `X-Entries`, which equals the entries in the file. An empty feed is said to
    be empty.
17. Storage failure behaves as "no installer remembered" without errors.

### Copy fallback
18. Copy succeeds through the Clipboard API or the legacy path and confirms it visibly and to screen readers.
19. When both fail, a visible error appears, the URL field is focused with its text selected, and nothing is thrown.
20. Every feed URL is shown in a field, so manual copying always works.

### Mobile layout
21. No horizontal page scroll at 320, 360, 375 and 390 px on Sources, source detail, builder, install and app pages
    with long names, unbroken tokens, long descriptions and long URLs, in both themes.
22. At 390 x 844 four source rows with ordinary names are fully visible when the first row sits just under the header
    (row at most 172 px, 8 px gaps).
23. Every tap target is at least 24 x 24 px; Add, Copy and other action buttons are at least 40 px high.
24. Sticky bars sit above the bottom navigation and never cover a focused control.
25. Nothing needs a tooltip to be understood.

### Honesty
26. A null `lastSuccessAt` reads "No successful fetch yet". Missing counts are omitted, not zero.
27. No text makes a safety claim. "Publisher verified" is described as provenance only.

## 10. How this is verified, and what is not

- Unit tests: shared JavaScript under Node with the existing harness (feed URL parity with the server parser, filter
  normalization, remembered installer, copy fallback); static checks per page.
- Integration tests on MySQL: new source fields, category filter, sorts, summary counts, `X-Entries`, variant and
  download fields.
- End-to-end tests in Chromium: filters and history, pagination, the installer block, copy fallback, and no horizontal
  overflow at phone widths with long strings supplied through stubbed API answers.

Not verified:

- **Installer handoff on an iPhone is not tested.** The tests check only that each Add link has the documented URL
  format in a browser. Whether AltStore, SideStore, LiveContainer, Feather or KSign opens and adds the feed has not
  been confirmed on a device. The pages say so next to the Add buttons. `docs/testing/iphone-handoff-checklist.md`
  lists the manual checks.
- The AltStore and SideStore identity collision of query-form URLs, and whether Feather and KSign keep a query string,
  are taken from code comments and are untested on a device.
- The LiveContainer scheme (`livecontainer://source?url=`) is kept as shipped. Another site uses a different path;
  which one a current LiveContainer accepts was unconfirmed when this was written. The unlisted-sources release has
  since read LiveContainer's code: the singular form shipped here is the one it accepts (`docs/compatibility.md`,
  "Add links"). Still not tried on a device.
- Swipe-back restoration and tap comfort on a real iPhone. Browser emulation covers layout and URL behaviour only.
- No import of any export on a real device (unchanged from `docs/compatibility.md`).
- The mismatch between the public listing rule and the exports' Offline freshness rule was found by reading SQL, not
  by a test; the pages avoid depending on it by reading the feed count from the feed.
- Caches across the deployment. Every page script of this release calls functions the previous `/js/ui.js` does not
  have, and the site's scripts and stylesheets used to be cached for an hour under addresses without a version. The
  pages now name them with one release token (`/js/ui.js?v=…`, a new cache key in browsers and at the edge) and the
  server has them revalidated on every load from now on. Both are covered by tests; the behaviour of a real browser
  or of Cloudflare holding copies from before the deployment was not reproduced. If the zone's cache level ignores
  query strings, `/js/*` and `/css/*` have to be purged when this release is deployed.

## 11. Delivery

One release. Nine pieces are built at the same time on disjoint files (API and read models; shared UI library and
styles; Sources page; source detail page; builder page; install page; app page; documentation; end-to-end tests) and
merged into one branch. Page pieces cannot run before the merge, so the merged branch must pass the full unit and
integration suites and the end-to-end suite against a local instance before it ships.

# Shared contract (every piece follows this exactly)

The contract every piece of this release was built against, reproduced as written. Its section 8 (acceptance criteria)
is left out here: the same 27 criteria are section 9 of the design above.

## 0. Working rules for parallel pieces

- Each piece is built alone in its own worktree. The other pieces' changes are NOT there. Code against this contract.
- Touch only the files your piece owns. Never edit, stub or copy another piece's file (in particular `js/ui.js`,
  `css/site.css`, `PublicContracts.cs`, the existing `StaticSiteTests*.cs`, `SiteScriptBehaviourTests.cs`,
  `site-harness.js`). Never commit `tests/IPAHub.IntegrationTests/Web/MobileAuditSeedTemp.cs` (untracked scratch file).
- `dotnet build IPAHub.slnx` and `dotnet test IPAHub.slnx` must pass in your worktree alone, existing tests included.
  Page pieces cannot run their pages before the merge (the new `ui.*` functions do not exist yet); they verify with
  static tests and `node --check`. Behaviour across pieces is verified after the merge by the end-to-end piece.
- No new shared script file: `Page_scripts_exist_and_load_in_dependency_order` allows the six shared scripts plus one
  page script. All shared JavaScript goes into `js/ui.js`.
- A page piece may add ONE stylesheet `css/pages/<page>.css`, linked in its own HTML after `/css/site.css`
  (`<link rel="stylesheet" href="/css/pages/<page>.css">`). It uses only `var(--ih-*)` tokens, classes with the page's
  prefix (below), no `outline: none`, no `@import`, no `1400px`. Shared components are styled in `site.css` only.
- CSP: no inline script, style or handler; API data only through `textContent`/`setAttribute`; `href`/`src` only
  http(s) through `ui.el`/`ui.safeUrl`, except installer deep links, which only `ui.feeds.addLink` may create.
- Every `.js` file starts with a `/* … */` comment and contains `'use strict';`. Forbidden strings (static test):
  `.html(`, `innerHTML`, `outerHTML`, `insertAdjacentHTML`, `document.write`, `eval(`, `new Function(`, `.append('<`.
- Copy rules: no safety claims (a static test rejects phrases such as "is safe" and "safe to install" in every HTML
  and JS file); "Publisher verified" is provenance only; no invented numbers; unknown is shown as unknown or omitted,
  never as 0. User-visible text says "Sideload", never "IPAHub".

## 1. API (owner: piece `api`)

All additions are optional trailing record properties or new routes. Existing fields, routes and parameters are
unchanged. JSON is camelCase.

### 1.1 `GET /api/v1/sources`

New query parameters:
- `category=<slug>`: only sources with at least one published app in that category (`games`, `apps`, `emulators`,
  `utilities`, `developer-tools`, `unknown`). Unknown slug: 400, parameter `category`.
- `sort` gains `AppsDesc`, `AppsAsc` (by `publishedAppCount`, then id) and `ChangedDesc` (by `lastChangedAt`, newest
  first, nulls last, then id). `Name`, `EntriesDesc`, `EntriesAsc` are unchanged. Each sort has its own cursor namespace.

`SourceSummary` gains, in this order after `QualitySamples`:

```csharp
DateTimeOffset? LastFetchAt = null,          // last fetch attempt, success or failure; null = never attempted
int? ConsecutiveFailures = null,
string? Rights = null,                        // RightsState name; "Permitted" for every public source
int? PublishedAppCount = null,                // distinct published apps (merge-resolved) listed by this source under
                                              // PublishedFilter; equals the item count of /sources/{id}/apps
IReadOnlyList<SourceCategoryCount>? Categories = null   // only categories with AppCount > 0, in Categories.SortOrder
```

```csharp
public sealed record SourceCategoryCount(string Slug, string Name, int AppCount);
```

JSON: `lastFetchAt`, `consecutiveFailures`, `rights`, `publishedAppCount`,
`categories: [{ "slug": "games", "name": "Games", "appCount": 12 }]`. The API always fills them; clients treat a
missing or null value as unknown. `SourceDetail.source` carries the same fields.

### 1.2 `GET /api/v1/sources/summary?q=&status=&trust=&category=` (new)

Same validation as `/sources`. Returns:

```csharp
public sealed record FacetCount(string Key, int Count);
public sealed record SourcesSummaryDto(int Total, int Matching, IReadOnlyList<FacetCount> ByStatus,
    IReadOnlyList<FacetCount> ByTrust, IReadOnlyList<FacetCount> ByCategory, long CatalogRevision);
```

- `total`: all public sources. `matching`: sources matching all four filters (the total of the `/sources` list).
- `byStatus`: keys `Active`, `Degraded`, `Offline` (always all three), counted with `q`, `trust`, `category` applied.
- `byTrust`: keys `PublisherVerified`, `CommunityReviewed`, `Unreviewed`, counted with `q`, `status`, `category`.
- `byCategory`: every category slug in display order (zero counts included), counted with `q`, `status`, `trust`.

### 1.3 `/custom/{installer}.json` and `/custom/{installer}/{filters}.json`

GET and HEAD answers 200 and 304 gain `X-Entries: <int>` and `Access-Control-Expose-Headers: X-Entries, X-Generation`.
`X-Entries` is the number of app entries actually written to this output, after the exporter's own rules (AltStore
and SideStore keep one entry per bundle ID; formats that need dates drop undated listings): it equals the length of
the entry array(s) in the body. Nothing else changes.

### 1.4 App endpoints

```csharp
// VariantDto, after VersionCount:
string? BundleId = null,                      // bundle id of the application that owns the variant
string? Channel = null,                       // null = not stated; "Beta" today. Clients show only Beta, Nightly, Stable
IReadOnlyList<long>? SourceIds = null,        // public sources with a published listing of this variant, ascending
IReadOnlyList<long>? VerifiedSourceIds = null // subset for which PublicationPolicy.IsVerified holds

// DownloadDto, after LastCheckedAt:
string? SourceTrust = null,                   // TrustState name of the link's source
bool? Preferred = null                        // true for the one link per version the export rule chooses under the
                                              // current catalog (a published feed can lag until the next publication)

// AppSourceDto, after Absent:
string? Status = null,                        // SourceStatus name
IReadOnlyList<long>? VariantIds = null        // variants of this app the source lists, ascending
```

`VersionDto.downloads` order: the preferred link first, then available links, publisher-verified sources, source id, id.
`GET /api/v1/apps/{id}` for an application merged into a published one answers 307 to `/api/v1/apps/{targetId}`
(fetch follows it; the body's `id` is the target's). Otherwise 404 as today. Sub-resources (`/versions`, `/sources`,
`/variants`) do not redirect: clients call them with the `id` of the detail body.

## 2. Page URL parameters (page state)

| Page | Parameters | History |
|---|---|---|
| `/sources` | `q` (≤100 chars), `status` (`Active`, `Degraded`, `Offline`), `trust` (`PublisherVerified`, `CommunityReviewed`, `Unreviewed`), `category` (slug), `sort` (absent = name, `AppsDesc`, `AppsAsc`, `ChangedDesc`; legacy `EntriesDesc`→`AppsDesc`, `EntriesAsc`→`AppsAsc`) | push per explicit action and on the first keystroke of a search; replace while typing |
| `/source/{id}` | `category` (slug), `modification` (`Original`, `OpenSource`, `Modified`, `Unknown`) | push |
| `/builder` | `installer`, `categories` (comma slugs), `sources` (comma ids, ≤50), `limit` (1-1000), `updatedWithin` (1-365), `minScore` (0-100), `verified` (`true`), `sort` (absent = most recently updated, `name`, `score`) | replace only |
| `/install` | `installer` (optional: that section first) | none |
| `/app/{id}` | `variant` (variant id) | push |

Builder deep link from any page: `ui.feeds.builderHref(filters, installer)`, e.g.
`/builder?sources=12,15&categories=games&installer=sidestore`. `/builder` and `/builder?installer=x` keep working.

## 3. Browser storage

| Store | Key | Value | Writer | Reader |
|---|---|---|---|---|
| localStorage | `ih-installer` | bare installer key, e.g. `sidestore` (one of the seven keys; anything else is ignored and removed) | `ui.installers.remember` only | `ui.installers.preferred` |
| sessionStorage | `ih-sources-return` | `/sources` or `/sources?…` (must match `^/sources(\?[^#]*)?$`) | `ui.sourcesState.remember` | `ui.sourcesState.returnHref` |
| sessionStorage | `ih-sources-view` | JSON `{"search":"?…","count":60,"y":1234}` | `sources.js` | `sources.js` |
| sessionStorage | `ih-source-selection` | comma ids, e.g. `12,15` (≤50) | `sources.js` | `sources.js` |

`ih-theme` is unchanged. All storage access is inside try/catch; failure means "nothing stored".

## 4. Shared JavaScript in `js/ui.js` (owner: piece `shared-ui`)

Everything below hangs off `window.IPAHub.ui` (`ui`). Nothing may touch `localStorage`, `sessionStorage`,
`navigator.clipboard`, `fetch` or `bootstrap` at load time (the Node harness has none of them); use them lazily inside
functions, guarded. Existing exports keep their signatures and behaviour unless stated.

### 4.1 Installers

```js
ui.installers.all        // array in InstallerKeys.All order of { key, label, scheme, pathBased, handoff }
//  altstore      'AltStore'       'altstore://source?url='        false
//  sidestore     'SideStore'      'sidestore://source?url='       false
//  livecontainer 'LiveContainer'  'livecontainer://source?url='   false
//  feather       'Feather'        'feather://source/'             true
//  esign         'ESign'          null                            false
//  ksign         'KSign'          'ksign://source/'               true
//  scarlet       'Scarlet'        null                            false
//  handoff is 'untested' for all seven
ui.installers.get(key)        // entry or null
ui.installers.label(key)      // 'SideStore', or '' when unknown
ui.installers.preferred()     // stored key or null; never throws
ui.installers.remember(key)   // stores it; returns false for an unknown key or failed storage;
                              // dispatches CustomEvent 'ih:installer' on document with detail { key }
ui.installers.forget()        // removes it; dispatches 'ih:installer' with detail { key: null }
ui.installers.ordered()       // all entries, the preferred one first
```

### 4.2 Feeds

`filters` is `{ categories?: string[], sources?: (number|string)[], limit?: number|null, updatedWithin?: number|null,
minScore?: number|null, verified?: boolean, sort?: string|null }`.

```js
ui.feeds.MAX_LIMIT = 1000; ui.feeds.MAX_SOURCES = 50; ui.feeds.MAX_UPDATED_WITHIN = 365;
ui.feeds.normalize(filters)   // { categories: sorted unique valid slugs, sources: ascending unique positive integers,
                              //   limit: integer 1-999 or null (null also for 1000), updatedWithin: integer or null,
                              //   minScore: number or null, verified: boolean,
                              //   sort: 'name', 'score' or null (null also for 'updated'), valid: boolean }
                              // valid is false for more than 50 sources or any out-of-range value
ui.feeds.isFiltered(filters)  // true when normalize() leaves anything set
ui.feeds.canonical(filters)   // 'categories=apps,games_limit=1000_minScore=60_sort=name_sources=3,12_updatedWithin=30_verified=true'
                              // exactly CustomRepoQuery.CanonicalPath: names in that order, limit always written
                              // (1000 by default), verified only when true, sort only when not the default,
                              // minScore with at most 3 decimals
ui.feeds.url(installer, filters)
                              // absolute URL on window.location.origin, or '' for an unknown installer or invalid filters
                              // not filtered:  {origin}/custom/{installer}.json
                              // filtered:      {origin}/custom/{installer}/{canonical}.json   (never a query string)
ui.feeds.fromParams(searchParams)
                              // { installer: key|null, filters: normalized, dropped: string[] } from the builder's
                              // URL parameters; invalid values are dropped and their parameter names listed
ui.feeds.toParams(installer, filters)
                              // plain object for ui.setParams: installer, categories, sources, limit, updatedWithin,
                              // minScore, verified ('true'), sort; empty values omitted
ui.feeds.builderHref(filters, installer)   // '/builder' + query from toParams
ui.feeds.addLink(installer, url, opts)
                              // <a> 'Add to {Label}' with the deep-link href, or null (no scheme, not http(s),
                              // credentials in the URL, or not https for feather/ksign). opts: { cls, scope }.
                              // Default class 'btn btn-primary btn-sm'. scope is appended as visually hidden
                              // ' ({scope})'. A click calls ui.installers.remember(installer).
ui.repositoryAddLink(installer, value)     // unchanged: same as ui.feeds.addLink(installer, value)
ui.feeds.info(url, signal)    // HEAD. Promise<{ entries: number|null, generation: string|null,
                              //   lastModified: Date|null, bytes: number|null }>; rejects with an IH.api.ApiError
ui.feeds.emptyNote(filters)   // '' or the sentence added to the "empty" line of a feed limited to chosen sources
ui.feeds.preview(url, signal) // GET. Promise<{ entries: number|null, bytes: number, names: string[] (first 20 app
                              //   names, [] when the format has no apps array), excerpt: string (pretty-printed,
                              //   at most 4000 characters), truncated: boolean }>; rejects with an ApiError
ui.feeds.panel(opts)          // HTMLElement: the "Add to installer" block
ui.feeds.dialog(opts)         // { show() }: the same block in a Bootstrap modal; focus returns to the opener
ui.feeds.quick(opts)          // HTMLElement: compact actions for a row
```

`panel`/`dialog` opts: `{ filters, scope, idPrefix, installer?, builderLink? (default true), count? (default true), emptyNote? (default true) }`.
`scope` is plain text completing "Adds a feed with …", e.g. `'published apps from Example Repo'`. `idPrefix` must be
unique on the page. The block (class `feed-panel`) contains, with these hooks:

| Hook | Element |
|---|---|
| `.feed-scope` | "Adds a feed with {scope} to your installer. It does not install an app." |
| `select[data-feed-installer]` | all seven installers, the remembered (or `opts.installer`) one selected; changing it calls `remember` and updates the rest |
| `a[data-feed-add]` | `ui.feeds.addLink(...)`, 44 px high; absent for ESign and Scarlet, where `.feed-no-link` says "{Installer} has no add link. Copy the URL and add it in {Installer}." |
| `input[data-feed-url]` + `button[data-feed-copy]` | read-only feed URL and Copy (`ui.copy` with the input as fallback) |
| `[data-feed-count]` | "Checking this feed…", then "This feed contains N app entries." / "This feed is currently empty. Some installers reject an empty feed." (plus the source-limited note, see the states table) / "Could not check this feed right now." / "No catalog has been published yet." One `ui.feeds.info` call when shown and after each installer change |
| `.feed-help` | "Nothing opened? Copy the URL and add it in {Installer}." with a link to `/install#install-{key}` |
| `.feed-untested` | "Link formats were checked in a browser. Opening the installer from this button has not been tested on an iPhone." |
| `a[data-feed-json]` | "Open feed JSON" (new tab, `rel="noopener noreferrer nofollow"`) |
| `a[data-feed-builder]` | "Customize in builder" → `ui.feeds.builderHref(filters, installer)`; omitted when `builderLink` is false |

`quick` opts: `{ filters, scope, name, idPrefix, direct }`. Returns `div.feed-quick`. When `direct` is true and the
remembered installer has a scheme: `a[data-feed-add]` "Add to {Label}" plus `button[data-feed-more]` "More" (hidden
text " ways to add {name}"). Otherwise one `button[data-feed-more]` "Add feed" (hidden text ": {name}"). The button
opens `ui.feeds.dialog`. The direct link gets no fallback line of its own (the page shows one note). The element
re-renders itself on `ih:installer`. It has `position: relative; z-index: 2`, so it works inside a card with a
stretched link.

### 4.3 Copy

```js
ui.copy(text, opts)           // Promise<boolean>, never rejects. true: toast 'Copied to clipboard'.
                              // false: toast and announcement 'Copy failed. Select the text and copy it manually.';
                              // when opts.input is an element it is focused and its text selected.
                              // Clipboard API first; on rejection or absence the execCommand path; then failure.
ui.copyField(id, label, value)   // unchanged DOM (div.input-group > input#id[readonly] + button). The button reads
                                 // 'Copied' for 2 seconds after success; on failure the input is selected.
```

### 4.4 Labels

```js
ui.statusBadge(status)        // 'Fetch OK' | 'Fetch degraded' | 'Fetch offline' (same colours and icons as today)
ui.trustBadge(trust)          // unchanged texts: 'Publisher verified' | 'Community reviewed' | 'Unreviewed'
ui.verifiedBadge(kind)        // no argument: 'Publisher verified'; 'source': 'Publisher-verified source';
                              // 'build': 'Publisher-verified build'
ui.rightsBadge(rights)        // 'Permitted' → badge 'Listing permitted'; anything else → null
ui.labelLegend(id)            // <details class="label-legend" id="{id}"> 'What do these labels mean?' with visible
                              // text for Fetch status, Publisher review and Listing rights, link to /transparency#rights
ui.modificationLabel(value)   // 'Original' | 'Open source' | 'Modified' | 'Build type not stated'
ui.channelLabel(value)        // 'Beta' | 'Nightly' | 'Stable'; null for null or any other value
ui.time(value, prefix, none)  // third argument (new): the text for a null value, e.g. 'No successful fetch yet'
ui.exactTime(value)           // full local date and time as text, '' for null
ui.appCard(app, opts)         // opts (new, optional): { verified: false } omits the verified badge;
                              // { note: 'Also in 2 other sources' } adds one more meta item
```

### 4.5 Pure helpers

```js
ui.sourcesState.read(searchParams)   // { q, status, trust, category, sort } with canonical spelling or '':
                                     // case-insensitive match, q trimmed and cut to 100 characters, legacy sorts
                                     // mapped, 'Name' → ''
ui.sourcesState.remember()           // on /sources: stores pathname + search in ih-sources-return
ui.sourcesState.returnHref()         // the stored value when valid, else '/sources'
ui.pickVariant(variants, wantedId)   // the variant with wantedId when present; else publisher verified first, then
                                     // modification not 'Modified' and channel null, then most sourceIds, then
                                     // newest latestReleaseDate, then lowest id; null for an empty list
ui.hashAgreement(downloads)          // 'unknown' (fewer than two links, or any without sha256) | 'claimed-same' |
                                     // 'claimed-differ' | 'observed-same' | 'observed-differ' (observed only when
                                     // every link has sha256Observed); comparison ignores case
```

## 5. Shared CSS classes in `css/site.css` (owner: piece `shared-ui`)

`feed-panel`, `feed-scope`, `feed-no-link`, `feed-help`, `feed-untested`, `feed-quick`, `label-legend`,
`chip` (button or link pill, min-height 36 px; `chip[aria-pressed="true"]` is the selected state), `chip-count`,
`chip-row` (wrapping flex row, gap 8 px), `fact-line` (wrapping inline list of facts separated by "·",
`font-variant-numeric: tabular-nums`), `clamp-2`, `clamp-3` (line clamps), `break-anywhere` (`overflow-wrap: anywhere`),
`sticky-actions` (fixed bar above the bottom navigation below 992 px:
`bottom: calc(var(--ih-bottom-nav-h) + env(safe-area-inset-bottom))`; static from 992 px), `has-sticky-actions` (class
a page puts on `<body>` while its bar shows: adds bottom padding and lifts `.toast-region` above the bar).
`shared-ui` also adds `overflow-wrap: anywhere` to `.app-title`, `.source-card-title`, `.variant-label`,
`.version-title`. Existing classes keep their meaning.

Page prefixes for `css/pages/<page>.css`: `src-` (sources.css), `sd-` (source.css), `bld-` (builder.css),
`ins-` (install.css), `appx-` (app.css).

## 6. Stable hooks (end-to-end tests are written against these)

`/sources`: `form#source-filters`; `input#s-q[name=q][maxlength=100]`; `#status-chips button.chip[data-status]`
(`""`, `Active`, `Degraded`, `Offline`; `aria-pressed`; count in `.chip-count`); `select#s-sort[name=sort]`;
`button.filter-toggle[aria-controls=filters-panel]` with `#filter-count`; `#filters-panel` holding
`select#s-trust[name=trust]`, `select#s-category[name=category]`, `button#clear-filters`; `#label-legend`;
`#result-summary`; `p#add-note`; `#source-list`; rows `article.source-card[data-source-id]` with
`.source-card-title a` (`/source/{id}`), `[data-fact=apps]`, `[data-fact=fetched]`, `[data-fact=changed]`,
`.feed-quick`, `input.src-select[type=checkbox]`; `button#load-more`; `#selection-bar` with `#selection-count`,
`a#selection-build`, `button#selection-clear`.

`#result-summary` texts: "Loading sources…"; "Showing {loaded} of {matching} sources." ("source" when matching is 1);
without a total "Showing {loaded} sources." plus " More available." when more exist; "No sources found.";
"No sources match these filters."; "Sources could not be loaded." Empty-state titles: "No sources found",
"No sources match these filters".

`/source/{id}`: `a#source-back`; `#source-header`; `#source-status` with rows `[data-label=fetch]`,
`[data-label=review]`, `[data-label=rights]`; `#source-counts`; `#source-feed` (contains `.feed-panel`);
`#source-upstream` with `input#source-url`; `#freshness`; `#quality`; `#health`; `select#sa-category[name=category]`;
`select#sa-modification[name=modification]`; `#source-apps`; `button#apps-more`.

`/builder` (existing ids kept): `#builder-form`, `#b-installer`, `#category-options input[name=categories]`,
`#source-options input[name=sources]`, `#source-filter`, `#clear-sources`, `#source-count`, `#b-limit`, `#b-updated`,
`#b-score`, `#b-sort`, `#b-verified`, `#custom-url-slot`, `input#custom-url`, `#custom-url-error`, `#custom-add` (exactly one `a`
when the URL is valid and the installer has a scheme, none otherwise), `a#custom-open` (href = the URL),
`#repositories .repo-card` (one per `/repositories` item). New: `#builder-note`, `#selection-summary`,
`#custom-count`, `button#custom-preview-btn`, `#custom-preview` with `pre#custom-preview-json`, `button#reset-builder`,
`#builder-bar` with `#bar-add`, `button#bar-copy`, `button#bar-preview`.

`/install` (kept): `section.installer-card#install-{key}[data-installer]`, `.repo-url-slot` (exactly one `input` per
section), link "Add to {Label}", no `a` inside `#install-esign .repo-url-slot` or `#install-scarlet .repo-url-slot`.
New: class `is-preferred` on the remembered section (first in DOM order), `.ins-yours` marker,
`#your-installer-note`, `button#forget-installer`.

`/app/{id}` (kept): `#app-header`, `#variants button.variant-option[data-variant][aria-pressed]`, `ul#versions`,
`#versions-more`, `#provenance`. New: `a#app-sources-summary`; `#provenance li[data-source-id]` with `.feed-quick`;
`li.download[data-source-id]`; `.dl-preferred` ("Preferred by Sideload's feeds"); `[data-agreement]` (value from
`ui.hashAgreement`).

## 7. Tests: ownership and naming

- Existing `tests/IPAHub.UnitTests/Web/*` files belong to `shared-ui`. Page pieces add one new partial file each,
  `StaticSiteTests.<Piece>.cs` (`public sealed partial class StaticSiteTests`), using the existing helpers `Page(name)`,
  `Script(relative)` and `Asset(relative)`; every new member name starts with the piece prefix (`SourcesPage_`,
  `SourcePage_`, `BuilderPage_`, `InstallPage_`, `AppPage_`; `shared-ui` uses `SharedUi_`).
- Pinned literals in existing tests must stay verbatim in the files that hold them (listed in each task).
- API integration test classes of this release contain `Discovery` in their name (filter `Discovery`).
- End-to-end tests never click a deep link; they read `href`. Test names that check deep links end in
  `_browser_check_only`.
