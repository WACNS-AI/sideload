# iPhone handoff checklist

**Status: not yet run.** No item on this page has been carried out on a device. Every result cell says "Not yet run"
until someone runs the item on an iPhone and writes down what happened.

This is the manual check for the "Add to {Installer}" links and the feed URLs of the Sources discovery release
(`docs/design/sources-discovery.md`). The automated tests read each link's `href` in a desktop browser and compare
its format. They never tap a link, and nothing else has checked what an iPhone does with one. The "Expected" column
below is what the design intends. It is not a recorded result.

What this checklist does not cover: whether an app from a feed installs or runs. A feed that an installer accepts says
nothing about the apps it lists.

## Link formats to compare against

Long-press an Add button and copy its link to see what the page generated.

| Installer | Key | Add link as generated | Feed URL inside the link |
|---|---|---|---|
| AltStore | `altstore` | `altstore://source?url=` | percent-encoded |
| SideStore | `sidestore` | `sidestore://source?url=` | percent-encoded |
| LiveContainer | `livecontainer` | `livecontainer://source?url=` | percent-encoded |
| Feather | `feather` | `feather://source/` | raw https URL, not encoded |
| KSign | `ksign` | `ksign://source/` | raw https URL, not encoded |
| ESign | `esign` | none | copy the URL |
| Scarlet | `scarlet` | none | copy the URL |

Feed URLs on https://sideload.wacns.com:

| Feed | URL form |
|---|---|
| Full catalog (Install page) | the URL shown in the installer's section on `/install` |
| Builder without filters | `/custom/{installer}.json` |
| One source (source page) | `/custom/{installer}/limit=1000_sources={id}.json` |
| Builder with filters | `/custom/{installer}/{filters}.json`, for example `/custom/sidestore/categories=games_limit=1000_sources=12,15.json` (no `?` anywhere) |
| Older query form, still served | `/custom/{installer}.json?sources={id}` |

## Record for every run

Fill this in once per installer and device before starting. Leave nothing to memory.

| Field | Value |
|---|---|
| Installer and installed version | |
| How the installer was installed (for example the build or store it came from) | |
| iOS version | |
| Device model | |
| Date | |
| Tester | |
| Browser (Safari, or the app whose built-in browser was used) | |
| Sideload build (`commit` from https://sideload.wacns.com/status.json) | |

## Items for installers with an Add link (AltStore, SideStore, LiveContainer, Feather, KSign)

Run every item once per installer. In an item, {Installer} is the installer under test and `{key}` its key from the
table above.

### A. Tapping Add

| # | Step | Expected |
|---|---|---|
| A1 | Open `/install`. In the section `#install-{key}`, tap "Add to {Installer}". | The installer opens and offers to add a source. The URL it shows is the one in that section's field. After confirming, the source is listed in the installer. |
| A2 | Open a source page (`/source/{id}`) of a source with published apps. In "Add to your installer", choose {Installer} and tap "Add to {Installer}". | The installer opens and offers to add a source whose URL equals the field in the block: `/custom/{key}/limit=1000_sources={id}.json`. The added source lists apps from that source only. Write down the number of apps the installer shows and the number the page gave ("This feed contains N app entries."). |
| A3 | Open `/builder?installer={key}`, change nothing, tap the Add link. | The installer opens with `/custom/{key}.json`. |
| A4 | In the builder choose one category and two sources. Check that the URL field shows the path form with no `?`. Tap the Add link. | The installer opens with exactly the URL in the field. Nothing is cut off at `_`, `,` or `=`, and no `%` sequences are left in the URL the installer shows. |
| A5 | Open `/sources` after A1 to A4 (the installer is now remembered). On a row, tap "Add to {Installer}" (the row shows it for a source that has published apps and is not Offline; other rows show "Add feed"). Then tap "More" on the same row. | The first tap opens the installer with that source's feed URL. "More" opens the dialog with the installer select, the Add link, the URL field with Copy and the line "Nothing opened? Copy the URL and add it in {Installer}." |

### B. When nothing opens

If a tap on Add does not open the installer, do not just write "failed". Record all of this:

- the item number, the page address and the link's address (long-press the button, copy the link, paste it into the notes);
- what the browser did: nothing at all, a message (copy its exact words), a blank page, a prompt that was declined;
- whether the installer was installed, and whether it was already open in the background;
- whether a second tap behaves differently, and whether the same link works when pasted into Safari's address bar;
- whether the page showed its fallback line ("Nothing opened? Copy the URL and add it in {Installer}.") and the note
  that the handoff is untested;
- a screenshot.

Then carry on with section C for the same feed, so the copy path is tested for it.

| # | Step | Expected |
|---|---|---|
| B1 | Uninstall or use a phone without {Installer}, then tap "Add to {Installer}" on `/install`. | Not known. Record what Safari shows. The page keeps the URL field visible, so the URL can still be copied. |

### C. Copy and paste

| # | Step | Expected |
|---|---|---|
| C1 | On `/install`, a source page and the builder, tap "Copy" next to the feed URL. | A message "Copied to clipboard" appears. |
| C2 | In {Installer}, use its own "add source" (or "add repository") function and paste the URL. | The source is added with the pasted URL and lists the same apps as after A1 to A4. |
| C3 | If Copy reports "Copy failed. Select the text and copy it manually.", check the URL field. | The field has the focus and its text is selected, so the system "Copy" menu works. Record that the failure happened and in which browser. |
| C4 | Select the URL in the field by hand and copy it, without the Copy button. | The whole URL can be selected and copied. Nothing is truncated in the field. |

### D. Two source feeds stay separate (the identity question)

The site generates the path form because the server code says AltStore and SideStore identify a source by its URL
without the query string. That statement comes from code comments and has never been reproduced on a device. These
items are the reproduction. They matter most for AltStore and SideStore; run them for every installer anyway.

Scarlet is a special case. Its feed format has no `sourceURL` and no identifier, and every custom Scarlet feed carries
the same `META.repoName`, so nothing inside two Scarlet feeds tells them apart except their entries. For Scarlet the
outcome of D2 to D4 is not known in advance: record it, do not mark a difference from the "Expected" column as a fault
of the installer.

| # | Step | Expected |
|---|---|---|
| D1 | Pick two sources with different apps, ids `a` and `b`. Add `/custom/{key}/limit=1000_sources=a.json` (from the source page of `a`). | Source `a`'s feed is listed in the installer. |
| D2 | Add `/custom/{key}/limit=1000_sources=b.json` (from the source page of `b`). | A second, separate entry appears. Both stay listed, each with its own apps. |
| D3 | Refresh the sources in the installer, close and reopen the installer. | Both entries are still there and still differ. |
| D4 | Remove the feed of `a`. | The feed of `b` stays and still lists its apps. |
| D5 | Comparison with the older form. Remove both, then add `/custom/{key}.json?sources=a` and after it `/custom/{key}.json?sources=b` by pasting. | Not known. Record exactly what happens with the second one: added as a separate entry, replaces the first, refused as already added, or added but showing the first one's apps. Record which URL the installer displays for each (with or without the query string). |

### E. A feed with zero entries

| # | Step | Expected |
|---|---|---|
| E1 | In the builder choose filters that match nothing (the count line then begins "This feed is currently empty. Some installers reject an empty feed."). Tap Add, or copy and paste the URL. | Not known per installer. Record the installer's exact message. From reading the Feather and KSign source code, both fail to load a source whose `apps` array is empty (`docs/compatibility.md`, "Feather and KSign"); that reading has not been checked on a device. |
| E2 | Change the filters so the feed has entries again and refresh the feed in the installer, if E1 added it. | Record whether the installer picks up the entries or keeps the earlier error. |

### F. Safari and an in-app browser

| # | Step | Expected |
|---|---|---|
| F1 | Run A1 and A2 in Safari. | As in A1 and A2. |
| F2 | Open `/install` inside another app's built-in browser (follow a link to the site from a chat or social app; record which app and version). Tap "Add to {Installer}". | Not known. Some in-app browsers do not hand custom links to other apps. Record what happens, using the list in section B. |
| F3 | In the same in-app browser, tap "Copy" next to the feed URL, then paste in {Installer}. | The URL is copied, or the failure message appears and the field's text is selected (C3). |

## Items for ESign and Scarlet (no Add link)

| # | Step | Expected |
|---|---|---|
| X1 | Open `/install`. Look at `#install-esign` and `#install-scarlet`. | No "Add to" link. The URL field and "Copy" are there. |
| X2 | On a source page and in the builder, choose ESign, then Scarlet, in the installer select. | No Add link on either page. On the source page the block says "{Installer} has no add link. Copy the URL and add it in {Installer}." The URL field and "Copy" stay. |
| X3 | Copy the URL and add it inside the installer (items C1 to C4). | The feed is added and lists apps. |
| X4 | Add two source feeds by pasting (items D1 to D5). | ESign: both stay separate (the two documents differ in `sourceURL` and `identifier`). Scarlet: not known. A Scarlet feed has no `sourceURL` and no identifier and both feeds carry the same `META.repoName`, so only the pasted URL tells them apart. Record whether both stay listed and how the installer names each. For both installers, record what D5 does. |
| X5 | Add a feed with zero entries by pasting (items E1 and E2). | Not known. Record the installer's message. |
| X6 | Copy in an in-app browser (item F3). | As in F3. |

## Site behaviour on the iPhone (once per device and browser, any installer)

| # | Step | Expected |
|---|---|---|
| S1 | On `/sources` type a search, tap a status chip, choose a category and a sort. Tap "Load more" once and scroll down into the second page. Open a source. Swipe back from the left edge of the screen. | The Sources list shows the same search, chip, category and sort, the same number of loaded rows and the same scroll position. |
| S2 | Same start as S1, but return with the back link at the top of the source page instead of the swipe. | The filtered list, as in S1. |
| S3 | Same start as S1. On the source page tap Add, let the installer open, then switch back to the browser and swipe back. | As in S1. Record whether the page was reloaded. |
| S4 | In the builder make a selection, tap Add, let the installer open, then switch back to the browser. | The builder still shows the selection and the same URL. A reload of the page keeps them too. |
| S5 | After each Back swipe on `/sources`, swipe forward again. | The filter set that was left is applied again. |
| S6 | At each step, look for sideways scrolling of the page, and for a sticky bar covering the field or button in use. | None. |

## Result sheets

One table per installer. Replace "Not yet run" with "Pass", "Fail" or "Different" and a note; never delete a row. A row
that cannot be run (for example the installer is not available for that iOS version) gets "Not run" and the reason.

### AltStore

Installed version: ____ · iOS: ____ · Device: ____ · Date: ____ · Tester: ____

| Item | Result | Notes |
|---|---|---|
| A1 Add on `/install` | Not yet run | |
| A2 Add on a source page | Not yet run | |
| A3 Add in the builder, no filters | Not yet run | |
| A4 Add in the builder, path-form URL | Not yet run | |
| A5 Row Add and "More" on `/sources` | Not yet run | |
| B1 Installer not installed | Not yet run | |
| C1 Copy button | Not yet run | |
| C2 Paste in the installer | Not yet run | |
| C3 Copy failure selects the field | Not yet run | |
| C4 Manual selection | Not yet run | |
| D1 First source feed | Not yet run | |
| D2 Second source feed stays separate | Not yet run | |
| D3 Both survive a refresh and a restart | Not yet run | |
| D4 Removing one keeps the other | Not yet run | |
| D5 Two query-form feeds | Not yet run | |
| E1 Feed with zero entries | Not yet run | |
| E2 Feed with entries again | Not yet run | |
| F1 Safari | Not yet run | |
| F2 Add in an in-app browser | Not yet run | |
| F3 Copy in an in-app browser | Not yet run | |

### SideStore

Installed version: ____ · iOS: ____ · Device: ____ · Date: ____ · Tester: ____

| Item | Result | Notes |
|---|---|---|
| A1 Add on `/install` | Not yet run | |
| A2 Add on a source page | Not yet run | |
| A3 Add in the builder, no filters | Not yet run | |
| A4 Add in the builder, path-form URL | Not yet run | |
| A5 Row Add and "More" on `/sources` | Not yet run | |
| B1 Installer not installed | Not yet run | |
| C1 Copy button | Not yet run | |
| C2 Paste in the installer | Not yet run | |
| C3 Copy failure selects the field | Not yet run | |
| C4 Manual selection | Not yet run | |
| D1 First source feed | Not yet run | |
| D2 Second source feed stays separate | Not yet run | |
| D3 Both survive a refresh and a restart | Not yet run | |
| D4 Removing one keeps the other | Not yet run | |
| D5 Two query-form feeds | Not yet run | |
| E1 Feed with zero entries | Not yet run | |
| E2 Feed with entries again | Not yet run | |
| F1 Safari | Not yet run | |
| F2 Add in an in-app browser | Not yet run | |
| F3 Copy in an in-app browser | Not yet run | |

### LiveContainer

Installed version: ____ · iOS: ____ · Device: ____ · Date: ____ · Tester: ____

The link is `livecontainer://source?url=`. Read in the code (not on a device), LiveContainer 3.7.0, 3.8.0 and nightly
8db9124 accept the host `source` (singular) and ignore the plural `sources` of the 3.7.0 release notes; versions before
3.7.0 have no Sources tab (docs/compatibility.md, "Add links"). If A1 fails here, record the LiveContainer version and
build (standalone, or the build combined with SideStore) and what the app did with the link.

| Item | Result | Notes |
|---|---|---|
| A1 Add on `/install` | Not yet run | |
| A2 Add on a source page | Not yet run | |
| A3 Add in the builder, no filters | Not yet run | |
| A4 Add in the builder, path-form URL | Not yet run | |
| A5 Row Add and "More" on `/sources` | Not yet run | |
| B1 Installer not installed | Not yet run | |
| C1 Copy button | Not yet run | |
| C2 Paste in the installer | Not yet run | |
| C3 Copy failure selects the field | Not yet run | |
| C4 Manual selection | Not yet run | |
| D1 First source feed | Not yet run | |
| D2 Second source feed stays separate | Not yet run | |
| D3 Both survive a refresh and a restart | Not yet run | |
| D4 Removing one keeps the other | Not yet run | |
| D5 Two query-form feeds | Not yet run | |
| E1 Feed with zero entries | Not yet run | |
| E2 Feed with entries again | Not yet run | |
| F1 Safari | Not yet run | |
| F2 Add in an in-app browser | Not yet run | |
| F3 Copy in an in-app browser | Not yet run | |

### Feather

Installed version: ____ · iOS: ____ · Device: ____ · Date: ____ · Tester: ____

Also record for A2 and A4 whether Feather shows the whole URL after `feather://source/`, and for D5 whether it keeps
the query string.

| Item | Result | Notes |
|---|---|---|
| A1 Add on `/install` | Not yet run | |
| A2 Add on a source page | Not yet run | |
| A3 Add in the builder, no filters | Not yet run | |
| A4 Add in the builder, path-form URL | Not yet run | |
| A5 Row Add and "More" on `/sources` | Not yet run | |
| B1 Installer not installed | Not yet run | |
| C1 Copy button | Not yet run | |
| C2 Paste in the installer | Not yet run | |
| C3 Copy failure selects the field | Not yet run | |
| C4 Manual selection | Not yet run | |
| D1 First source feed | Not yet run | |
| D2 Second source feed stays separate | Not yet run | |
| D3 Both survive a refresh and a restart | Not yet run | |
| D4 Removing one keeps the other | Not yet run | |
| D5 Two query-form feeds | Not yet run | |
| E1 Feed with zero entries | Not yet run | |
| E2 Feed with entries again | Not yet run | |
| F1 Safari | Not yet run | |
| F2 Add in an in-app browser | Not yet run | |
| F3 Copy in an in-app browser | Not yet run | |

### KSign

Installed version: ____ · iOS: ____ · Device: ____ · Date: ____ · Tester: ____

Also record for A2 and A4 whether KSign shows the whole URL after `ksign://source/`, and for D5 whether it keeps the
query string.

| Item | Result | Notes |
|---|---|---|
| A1 Add on `/install` | Not yet run | |
| A2 Add on a source page | Not yet run | |
| A3 Add in the builder, no filters | Not yet run | |
| A4 Add in the builder, path-form URL | Not yet run | |
| A5 Row Add and "More" on `/sources` | Not yet run | |
| B1 Installer not installed | Not yet run | |
| C1 Copy button | Not yet run | |
| C2 Paste in the installer | Not yet run | |
| C3 Copy failure selects the field | Not yet run | |
| C4 Manual selection | Not yet run | |
| D1 First source feed | Not yet run | |
| D2 Second source feed stays separate | Not yet run | |
| D3 Both survive a refresh and a restart | Not yet run | |
| D4 Removing one keeps the other | Not yet run | |
| D5 Two query-form feeds | Not yet run | |
| E1 Feed with zero entries | Not yet run | |
| E2 Feed with entries again | Not yet run | |
| F1 Safari | Not yet run | |
| F2 Add in an in-app browser | Not yet run | |
| F3 Copy in an in-app browser | Not yet run | |

### ESign

Installed version: ____ · iOS: ____ · Device: ____ · Date: ____ · Tester: ____

| Item | Result | Notes |
|---|---|---|
| X1 No Add link on `/install` | Not yet run | |
| X2 No Add link on a source page (with the sentence) and in the builder | Not yet run | |
| X3 Copy and paste | Not yet run | |
| X4 Two source feeds stay separate | Not yet run | |
| X5 Feed with zero entries | Not yet run | |
| X6 Copy in an in-app browser | Not yet run | |

### Scarlet

Installed version: ____ · iOS: ____ · Device: ____ · Date: ____ · Tester: ____

| Item | Result | Notes |
|---|---|---|
| X1 No Add link on `/install` | Not yet run | |
| X2 No Add link on a source page (with the sentence) and in the builder | Not yet run | |
| X3 Copy and paste | Not yet run | |
| X4 Two source feeds: separate or not, and how each is named (outcome not known in advance) | Not yet run | |
| X5 Feed with zero entries | Not yet run | |
| X6 Copy in an in-app browser | Not yet run | |

### Site behaviour

iOS: ____ · Device: ____ · Browser: ____ · Date: ____ · Tester: ____

| Item | Result | Notes |
|---|---|---|
| S1 Swipe back to `/sources` restores filters, rows and scroll | Not yet run | |
| S2 Back link returns to the filtered list | Not yet run | |
| S3 Swipe back after opening the installer | Not yet run | |
| S4 Builder keeps its selection after the installer opened | Not yet run | |
| S5 Swipe forward re-applies the filters | Not yet run | |
| S6 No sideways scrolling, nothing covered by a sticky bar | Not yet run | |

## Recording the results in `docs/compatibility.md`

1. Keep the filled-in result sheets in this file (or in a dated copy next to it, such as
   `docs/testing/iphone-handoff-YYYY-MM-DD.md`) with the installer version, iOS version, device, date and tester.
2. In `docs/compatibility.md`, section "Add links (deep links)", change "Handoff tested on an iPhone" from "No" to the
   result for that installer only, with the installer version, the iOS version, the device and the date, for example
   "Yes: opens and adds the feed (SideStore x.y, iOS x.y, iPhone model, date)" or "Fails: nothing opens (…)". A row
   changes only after items A1 to A4 were run for that installer. One installer's result never fills another's row.
3. If the LiveContainer link fails, say so in that row and in the LiveContainer note under the table. Changing the
   generated link is a code change with its own test; the document only records what was seen.
4. Write the outcome of section D under "Custom repositories", "Why the path form": replace "not reproduced on a
   device" with what was observed for AltStore and SideStore (D2 and D5), and add what Feather and KSign did with the
   query string.
5. Write the outcome of section E next to the empty-feed sentence under "`X-Entries` header" and, for Feather and
   KSign, under "Feather and KSign".
6. Do not change the matrix column "Real-device import tested" on the strength of this checklist alone. That column is
   about importing a file, and it changes only when the installer version, the iOS version, the file and the date of
   an import are written down, as "Updating this document" in that file says. Adding the URL shown on `/install` (A1,
   or C2 with that URL) is such an import of a matrix file: when it was run and recorded, the matching matrix row may
   be updated with exactly what was imported. A `/custom/…` feed is not one of the matrix's files; what was seen with
   one goes under "Custom repositories".
7. Until an item has been run, its cell stays "Not yet run" here and "No" or "Not tested" there.
