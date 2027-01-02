# 2. Overview, Sources and Discovery queue

This section covers the three pages that decide **what Sideload reads** and **what it may publish**:

- **Overview**: the dashboard that opens after you sign in.
- **Sources**: every upstream repository Sideload reads, and its status, trust and rights.
- **Discovery queue**: new repositories found automatically or suggested by visitors, waiting for a decision.

Every label in quotes is the exact text on screen.

---

## 2.1 How a source decides what is published

Read this first. Every source has three separate values. Each one is shown as a coloured badge. The words carry the meaning; the colour only helps.

- **Status**: is Sideload reading this repository, and is it healthy?
- **Trust**: is this repository safe to list?
- **Rights**: are we allowed to list what it contains?

### The publication rule

A source's listings go into the published catalog only when **all** of these are true:

| Check | Must be |
|---|---|
| Status | Active, Degraded or Offline |
| Trust | Unreviewed, Publisher Verified or Community Reviewed. Quarantined or Blocked trust stops publication. |
| Rights | Permitted. Nothing else is ever published. |
| The listing itself | Eligible. Moderation on the Catalog page can exclude or take down single listings. See section 3. |
| Visibility | Listed. An **Unlisted** source must pass the same checks above but is never published on the public site; its apps go out only through its private feed address (2.3.9). |

Two extra limits apply:

- **Offline sources:** the last good data of an Offline source stays published for 30 days after its last successful fetch (or after it was added, if it never had one). After that its listings are left out until it recovers. This limit comes from the server configuration and is not on the Settings page.
- **Removed listings:** when a source stops listing an app, the app stays published for a grace period. This is the Settings item "Days a removed listing stays".

Sideload never assumes that a reachable repository may be republished. **Rights start as Unknown and only a person can set Permitted.**

Visibility does not loosen the rights rule. An Unlisted source's private feed exports only what the source would publish if it were Listed: if status, trust or rights stop publication, they also stop the private feed.

### When a change reaches the public site

Changes on these pages do not rewrite the public files directly. A change that can affect the catalog marks it as changed. The scheduler then queues a publication automatically, normally about a minute later. The Settings items "Quiet time before publishing" (default 60 seconds) and "Longest wait before publishing" (default 600 seconds) control the timing.

While a rollback pin holds the current publication (see section 4, Publications), source changes do not reach the public files until the pin is removed.

### Source statuses

| Status (badge) | Meaning | Fetched on schedule? | Can be published? | How a source gets here |
|---|---|---|---|---|
| Discovered | Recorded but not yet checked. | No | No | Sources you add or approve never start here. You cannot set it by hand. |
| Validating | Being checked. | Yes | No | Set by hand, or automatically. After a good fetch it moves to Pending Approval. After too many failures it goes to Offline. |
| Pending Approval | Waiting for a person to approve it. | **No** | No | Every source added with "Add source" starts here. |
| Active | Approved and healthy. | Yes | Yes, if trust and rights allow | Set by an administrator, by approving a candidate, or automatically after a good fetch. |
| Degraded | Approved; recent fetches failed. | Yes, with longer waits | Yes, if trust and rights allow | Automatic after "Degraded after failures" failed fetches in a row (Settings, default 2). Also set at once after a permanent failure such as 404, 410 or 451. |
| Offline | Approved; failing for a long time. | Yes, with longer waits | Yes, for 30 days after the last success | Automatic after "Offline after failures" failed fetches in a row (Settings, default 6). |
| Disabled | Switched off by an administrator. | No | No | Administrator only. |
| Quarantined | Held for review by an administrator. | No | No | Administrator only. |
| Retired | Permanently switched off. | No | No | Administrator only. |

- Disabled, Quarantined and Retired are **administrative** statuses. A fetch result never changes them, and neither does Pending Approval.
- Active, Degraded and Offline change by themselves with fetch results. One good fetch returns a Degraded or Offline source to Active.
- Sideload never retires a source by itself.

### Trust states

| Trust (badge) | Meaning | Effect |
|---|---|---|
| Unreviewed | Nobody has reviewed it yet. The default. | Publishable if the rights are Permitted. |
| Publisher Verified | The repository belongs to the app's own publisher. | Publishable. When several sources offer the same version, a Publisher Verified source's link is preferred after links known to work. Needed for the "verified" edition, together with verified provenance. |
| Community Reviewed | Reviewed and considered safe, but not the publisher's own. | Publishable. |
| Quarantined | Under suspicion. | **Not published**, whatever the rights. |
| Blocked | Must never be listed. | **Not published**, whatever the rights. |

Trust also affects redirect handling. If a Publisher Verified or Community Reviewed source moves to another host with a permanent redirect, the new address is remembered as an alias of the source. For other sources, only redirects on the same host are remembered.

The **Quarantined trust** state and the **Quarantined status** are two separate things. Either one stops publication. Clearing one does not clear the other.

### Rights states

| Rights (badge) | Meaning | Effect |
|---|---|---|
| Unknown | Nobody has stated the rights. The default for every new source. | Not published. Listings are still read and kept waiting. |
| Permitted | You have evidence that listing is allowed. | Published if status and trust allow. |
| Restricted | Listing is not allowed, or only under conditions we do not meet. | Not published. |
| Revoked | Permission existed and was withdrawn. | Not published. |

What happens to listings when rights change:

- **To Permitted:** listings already read from the source that were waiting for review become eligible at once, and the catalog is marked changed. Listings excluded or taken down by moderation stay that way.
- **Away from Permitted:** the catalog is marked changed and the source's listings leave the public files at the next publication.

---

## 2.2 Overview

**Where:** "Overview" in the left menu. This is the admin home page.

**What it is for:** a quick health check of the server, the job queue and the review queues. The page changes nothing.

**Who can see it:** Owner, Operator, Moderator and Auditor. An API key with any `admin.*` scope can read the same data.

The text under the title says: "Live measurements from this server. A dash means the value was not measured."

### What "—" means

A dash (—) means **there is no value**, not zero. A screen reader announces it as "Not measured". It appears when:

- the server cannot measure that value on this machine (CPU, memory or disk), or
- the value does not exist right now. "Publication age" shows a dash when there is no current publication. "Oldest due job" shows a dash when **nothing is overdue**, which is good news.

The count tiles ("Queue depth", "Dead jobs", "Sources", "Candidates pending", "Open reports", "Open incidents") always show a number.

### Controls

| Control | What it does |
|---|---|
| "Reload" | Measures again and redraws every tile and the table. Read only. |

### Tiles

A tile with a red alert style needs attention.

| Tile | What it shows | Link | Notes |
|---|---|---|---|
| "CPU" | CPU use in percent, with a bar from 0 to 100. | none | Measured for the whole machine, so other programs on the same machine count too. A dash where the server cannot read CPU figures. |
| "Memory used" | Memory in use, with a bar and "of X limit" below. | none | The container's own figures when the server can read them, without the file cache that the system frees when needed; otherwise the Sideload process's figures. A dash when it cannot be measured. |
| "Disk free" | Free space, with a bar of used space and "of X total" below. | none | Only the disk that holds Sideload's stored files, not the database or backup disks. |
| "Publication age" | Time since the current publication finished, with "since the current publication" below. Shows "No current publication" when there is none. | "Publications" | A large age alone does not mean a fault. Sideload publishes only after something changes, and not at all while a rollback pin is held. |
| "Queue depth" | Number of jobs in the Pending state, with "jobs due now" below. | "Jobs" (opens Jobs filtered to Pending) | **The label is misleading.** The count includes every pending job, including jobs scheduled for later, such as each source's next poll. A large number is normal. |
| "Oldest due job" | How long the oldest overdue job has waited ("queue lag"). | none | Only jobs that are due count. A dash means nothing is waiting. A value that keeps growing means the workers are not keeping up. |
| "Dead jobs" | Jobs that used up all their attempts. Red when above 0. | "Review dead jobs" (opens Jobs filtered to Dead) | See section 4. |
| "Sources" | Total number of sources in every status. | "Sources" | Includes Pending Approval, Disabled and Retired sources, not only published ones. |
| "Candidates pending" | Discovery candidates still waiting: Discovered, Validating and Pending Review together. Red when above 0. | "Discovery queue" | The Discovery queue opens filtered to **Pending Review** only. Candidates that are still being checked are counted here but not shown there until you choose "Any state". |
| "Open reports" | Visitor reports in the Open state. Red when above 0. | "Reports" | See section 3. |
| "Open incidents" | Incidents that are not resolved. Red when above 0. | "Incidents" | See section 4. |

### "Sources by status" table

| Column | Meaning |
|---|---|
| "Status" | A status badge. Only statuses that have at least one source are listed. |
| "Sources" | How many sources have that status. |
| "Show" | Opens the Sources page filtered to that status. |

With no sources at all, the table reads "No sources yet."

---

## 2.3 Sources

**Where:** "Sources" in the left menu.

**What it is for:** the list of every repository Sideload reads. Here you add repositories, approve them, set their trust and rights, change how often they are read, read their fetch history, and switch them on or off.

The text under the title says: "Every repository Sideload reads. Listed sources are published when they are approved with rights Permitted. Unlisted sources are held to the same rule, are never shown publicly, and export only through their private feed address."

### Who can do what

| Action | Owner | Operator | Moderator | Auditor | API key scope |
|---|---|---|---|---|---|
| View the list, the source panel and the fetch history | yes | yes | yes | yes | any `admin.*` scope |
| "Add source", edit, "Refresh now", bulk actions | yes | yes | no | no | `admin.operate` only |
| "Accept the smaller document…" (a suspicious shrink, see 2.3.8) | yes | no | no | no | none: no API key can do it |
| Generate or rotate a private feed address (2.3.9) | yes | no | no | no | none: no API key can do it |
| Revoke a private feed address (2.3.9) | yes | yes | no | no | `admin.operate` only |

Moderators and Auditors see the same page without the "Add source" button, the selection checkboxes, the bulk bar, the "Edit source" form and the "Refresh now" button. Operators do not see "Accept the smaller document…". Even if a button is shown, the server checks the role again.

An API key needs the `admin.operate` scope for source changes. The `admin.publish` scope does **not** allow them: scopes never include one another.

### Reasons and the audit log

Every change on this page asks for a **"Reason"** of 3 to 1000 characters. The reason and the values before and after the change are written to the audit log (section 6). The audit entries are:

| Action | Audit action | Audit target |
|---|---|---|
| Add a source | `source.create` | the new source |
| Save an edit | `source.update` | the source |
| Refresh now | `source.refresh` | the source |
| Bulk action | `source.bulk.enable`, `.disable`, `.quarantine`, `.retire`, `.refresh`, `.set-rights`, `.set-trust` or `.set-visibility` | target ID `bulk`, with the list of affected source IDs. The three set actions also write one `source.update` entry per changed source, with the same reason. |
| Bulk update by filter (API only, `POST /api/v1/admin/sources/bulk-update`) | `source.bulk-update` | target ID `bulk`, with the filter, the new values and the counts. Each changed source also gets its own `source.update` entry. |
| Accept the smaller document | `source.accept_shrink` | the source |
| Generate a private feed address | `source.feed_token.create` | the source |
| Rotate a private feed address | `source.feed_token.rotate` | the source |
| Revoke a private feed address | `source.feed_token.revoke` | the source |

The `source.create` and `source.update` entries also record the source's visibility and, if it has one, the first 12 characters of its feed token (for example `ihf_1a2b3c4d`). The three feed address entries record only that prefix and the creation time. No audit entry contains the full token or a feed address.

Filtering the audit log by one source's ID does **not** find bulk changes, because their target ID is `bulk`. Filter by the action instead.

### 2.3.1 Page buttons and filters

| Control | What it does | Notes |
|---|---|---|
| "Add source" | Opens the "Add a source" dialog (2.3.4). Owner and Operator only. | |
| "Reload" | Reloads the current page of the list. Read only. | |
| "Search" (placeholder "Name or URL") | Finds sources whose name or URL contains the text. Upper and lower case do not matter. At most 200 characters. | Typing alone does not search. Press Enter or "Apply". The full stored URL is searched, so a match can come from a hidden part of the address. |
| "Status" | Shows only one status ("Any status" shows all). Reloads at once. | |
| "Trust" | Shows only one trust state ("Any trust" shows all). Reloads at once. | |
| "Rights" | Shows only one rights state ("Any rights" shows all). Reloads at once. | |
| "Visibility" | Shows only Listed or only Unlisted sources ("All" shows both). Reloads at once. | Cleared by "Clear" like the other filters. |
| "Apply" | Runs the search with the current filters and goes back to page 1. | |
| "Clear" | Empties the search, sets every filter to "Any" and reloads. | Filters that came from the address (for example from the Overview "Show" links) stay in the browser address bar. Reloading the browser page brings them back. |

Changing any filter, or pressing "Apply" or "Clear", also clears your bulk selection.

The list shows 50 sources per page, newest first. Use "Previous" and "Next" below the table to move between pages.

### 2.3.2 The sources table

| Column | Meaning |
|---|---|
| "Select" (checkbox) | Owner and Operator only. Selects the source for a bulk action. The checkbox in the header selects or clears every source **on this page**. |
| "Source" | The source name, followed by its URL. Click the name to open the source panel (2.3.5). URLs are shown as text, never as links. Anything after a "?" is hidden because it can contain a signed key. An Unlisted source has the badge "Unlisted" after its name (hover text "Never shown publicly"); a source without it is Listed. The source panel shows the same in its "Visibility" row. |
| "Status" | Status badge (see 2.1). |
| "Trust" | Trust badge. |
| "Rights" | Rights badge. |
| "Format" | The repository format: AltStore, ESign, Scarlet, GitHubReleases, GitLabReleases, Telegram, or Unknown before the first successful read. |
| "Entries" | Number of apps found by the last read that was applied. |
| "Score" | The quality score, 0 to 100. A dash means "No score yet" (2.3.5). |
| "Last success" | When the source was last read successfully. A dash means never. |
| "Failures" | Failed reads in a row. Goes back to 0 after a success. |

When nothing matches, the page shows "No sources match these filters."

### 2.3.3 Bulk actions

Owner and Operator only. The bulk bar sits above the table.

| Control | What it does |
|---|---|
| "N selected" | How many sources are selected. **The selection survives "Previous" and "Next"**, so the count can include sources on other pages that you cannot see. |
| Bulk action list | "Enable", "Disable", "Quarantine", "Retire", "Refresh now", "Set rights", "Set trust" or "Set visibility". |
| "Preview and apply…" | Opens the bulk dialog. Disabled while nothing is selected. |
| "Clear selection" | Clears the selection on every page. |

At most 500 sources can be changed in one bulk action. To change every source that matches a filter, use the API: `POST /api/v1/admin/sources/bulk-update` ([API docs](https://sideload.wacns.com/api-docs#bulk-update)).

**The bulk dialog works in two steps:**

1. The dialog's title names the action and the number selected, for example "Disable: 4 selected sources". It explains the effect. For "Set rights", "Set trust" and "Set visibility", choose the new value first; "Set rights" also has a "Rights evidence" box, required when the value is Permitted. Enter a "Reason" and press **"Preview"**. Nothing changes yet.
2. The dialog then shows "X of N selected sources will change." The button changes to the action and count, for example "Disable 3 sources". Press it to apply. If nothing would change, the dialog says "Nothing would change, so there is nothing to apply." and the button stays disabled.

If you edit the reason, the value or the evidence after the preview, the dialog goes back to "Preview". The preview and the change are two separate checks. If a source changes in between, the number actually changed can differ from the preview. The final message says how many changed.

**What each action does**

| Action | Applies to | Change | Side effects | Undo |
|---|---|---|---|---|
| "Enable" | Selected sources not already Active, except Retired ones | Status becomes **Active** | The source is read at once. The catalog is marked changed if this makes the source publishable. | Bulk "Disable", or edit the status. The old status (for example Pending Approval or Quarantined) is in the audit entry. |
| "Disable" | Sources not already Disabled. **Retired sources are included and become Disabled.** | Status becomes **Disabled** | Reading stops. Listings leave the public files at the next publication. | Bulk "Enable". |
| "Quarantine" (shown in red) | Sources not already Quarantined | Status becomes **Quarantined** | Reading stops. Listings leave at the next publication. | Bulk "Enable", or set the old status in the edit form. |
| "Retire" (shown in red) | Sources not already Retired | Status becomes **Retired** | Reading stops. Listings leave at the next publication. | Possible, in two steps: edit the status to Pending Approval or Disabled, then to Active. Bulk "Enable" skips Retired sources. |
| "Refresh now" | Sources that are read on a schedule (Active, Degraded, Offline, Validating) | none | A read job is queued for each one, ahead of scheduled reads. | Nothing to undo. |
| "Set rights" | Sources whose rights differ from the chosen value, plus, when you give evidence, sources whose evidence differs | Rights become the chosen value. Evidence, if given, replaces each source's evidence; left empty, each source keeps its own. **Evidence is required for Permitted.** | Exactly what editing each source would do: granting Permitted publishes its already-seen listings if every other rule allows it; any other value takes its listings off at the next publication. | Bulk "Set rights" again. Each source's old rights and evidence are in its `source.update` audit entry. |
| "Set trust" | Sources whose trust differs from the chosen value | Trust becomes the chosen value | As editing each source: Quarantined and Blocked stop publication of its listings. | Bulk "Set trust" again. |
| "Set visibility" | Sources whose visibility differs from the chosen value | Visibility becomes Listed or Unlisted | As editing each source: Unlisted leaves the public site at once (a publication is queued); Listed revokes the private feed address and its apps appear publicly after the next successful fetch. | Bulk "Set visibility" again. A revoked private feed address cannot come back: an owner creates a new one. |

Pitfalls:

- **"Enable" also approves.** It makes Pending Approval sources Active, lifts a Quarantined status, and turns Degraded or Offline sources back to Active. It does not change trust or rights. A source with Rights Unknown, or with Quarantined or Blocked trust, is read but still not published.
- "Disable" is not shown in red but it removes listings from the public files, just like "Quarantine" and "Retire".
- "Set rights", "Set trust" and "Set visibility" change each source in its own step, as the edit form would. If one source cannot be changed (for example it was deleted meanwhile), the others still change and the final message says how many could not.
- The dialog's text for "Retire" says sources "stop polling permanently". In fact a Retired source can be brought back as described above.
- An audit entry is written even when 0 sources changed.

### 2.3.4 Add a source

Owner and Operator only. Press **"Add source"**. The dialog "Add a source" says that the new source enters review as Pending Approval and is not published until its rights are Permitted and it is approved.

| Field | Required | What it does |
|---|---|---|
| "Repository URL" | yes | The address of the repository file. Must start with `https://` and must not contain a user name or password. If the URL, or an address the source is known to redirect to, is already registered, you get the error "This URL is already registered as source N." |
| "Source name (optional)" | no | Display name, at most 200 characters. When empty, the host name of the URL is used until the first read, which replaces it with the name the source gives itself. A name you enter stays the same after reads. |
| "Format (optional)" | no | "Detect automatically" (the default) or one of Unknown, AltStore, ESign, Scarlet, GitHubReleases, GitLabReleases, Telegram. A `t.me` address is always a Telegram channel ([section 4](04-operations.md#telegram)). "Detect automatically" and "Unknown" both mean the format is detected at the first successful read. **Choose GitHubReleases for a GitHub releases list**; only then do the adapter settings appear. |
| "Visibility" | no (Listed is preselected) | "Listed: shown on the public site and feeds when its rights allow it" (the default) or "Unlisted: never shown publicly; exported only through its private feed address". Choose Unlisted for a source that must never appear on the public site and is given out only through its private feed address (2.3.9). |
| Adapter settings | only for GitHubReleases and GitLabReleases | Shown only when the format is one of these two. See the table below. |
| "Reason" | yes | Written to the audit log. |

Press **"Add source"** to create it. Sideload then:

- creates the source with Status **Pending Approval**, Trust **Unreviewed** and Rights **Unknown**,
- writes the audit entry `source.create`,
- opens the new source's panel so you can approve it.

It does **not** read the repository yet and publishes nothing. A Pending Approval source is never read, so its format, entries and score stay empty, and "Refresh now" fails, until you set it to Active.

There is no "Approve" button for sources added here. To approve one, follow "Approve a source you added" under Common tasks (2.5).

#### Adapter settings for GitHub and GitLab releases

A GitHub or GitLab releases list (the API address that ends in `/releases`) contains no app name, bundle ID or description. You provide them here. Each release with an `.ipa` file becomes one version.

| Field | Meaning |
|---|---|
| "Bundle ID (required for GitHub and GitLab releases)" | The app's bundle identifier, for example `com.example.app`. **Without it every read of the source fails.** |
| "App name (required for GitHub and GitLab releases)" | The app's name. At most 200 characters. |
| "Developer (optional)" | Only if the publisher states it. Help text: "Only if the publisher says so; a build is never labelled with a guessed developer." |
| "Subtitle (optional)" | One line under the app name, at most 300 characters. |
| "Description (optional)" | Several lines are allowed. |
| "Icon URL (optional)" | Must start with `https://`. |
| "Category (optional)" | "Not set", Unknown, Games, Apps, Emulators, Utilities or Developer Tools. |
| "Modification (optional)" | "Not set", Unknown, Original, Open Source or Modified: an explicit statement about the builds this source publishes. |
| "Prereleases (optional)" | "Default (listed as a beta variant)", "Listed as a beta variant" or "Not listed". Controls whether GitHub prereleases appear, as a separate beta variant. |
| "Asset name pattern (optional)" | The file to prefer when a release has several of the same app, for example `Example-*.ipa`. `*` matches any text and `?` matches one character. At most 200 characters. |

All settings together must fit in 4096 bytes. A long description is the usual reason for hitting this limit.

Only the first page of a GitHub releases list is read. By default GitHub returns 30 releases. To cover up to 100, add `?per_page=100` to the URL. GitLab returns 20 by default and accepts the same parameter.

### 2.3.5 The source panel

Click a source's name to open its panel on the right. Everyone who can see the page can open it.

#### Details

| Field | Meaning |
|---|---|
| "ID" | The source's number, used in audit entries and in messages. |
| "URL" | The repository address. Anything after "?" is hidden. |
| "Status", "Trust", "Rights" | Badges, see 2.1. |
| "Rights evidence" | Where permission to list the source comes from. A dash when empty. |
| "Format" | The format used to read the source. |
| "Activity tier" | How active the source has been, which sets how often it is read. See the tier table below. |
| "Poll override" | "None (adaptive polling)" or "N minutes". See 2.3.6. |
| "Next run" | When the next scheduled read is due. |
| "Last fetch" | The last read attempt, successful or not. |
| "Last success" | The last successful read. |
| "Last changed" | The last time the repository's content actually changed. |
| "Consecutive failures" | Failed reads in a row. |
| "Entries" | Apps found by the last applied read. |
| "Quality score" | A 0 to 100 score, recalculated every hour from the last 7 days: how often reads succeed, how fresh the data is, how often content is rejected, how many checked download links work, and how complete the app details are. A dash ("No score yet") when there are too few reads to score. |
| "Added" | When the source was created. |
| "Adapter settings" | The stored adapter settings, one line per setting. A dash when there are none. |

**Activity tiers** come from how many content changes were seen in the last 7 days.

| Tier | Changes in the last 7 days | Normal wait between reads |
|---|---|---|
| Extremely Active | 100 or more | 5 minutes |
| Highly Active | 40 or more | 10 minutes |
| Active | 14 or more | 15 minutes |
| Normal | 4 or more | 30 minutes |
| Low | 1 or more | 1 hour |
| Inactive | none, or no change for over 30 days | 6 hours |
| Dormant | no change for over 90 days | 24 hours |

After a failed read, the wait grows step by step up to 24 hours. Some failures are treated as permanent: 401, 403, 404, 410 and 451 answers, a blocked address or an invalid URL. After one of those the source waits about 24 hours and an Active source becomes Degraded at once. The fetch history notes "Permanent failure: not retried for about 24 h; review the source URL."

#### "Refresh now"

Owner and Operator only. Opens the dialog "Refresh <name>" with a "Reason" field and a "Queue refresh" button. It queues a read of this source ahead of the scheduled reads and writes the audit entry `source.refresh`. The message "Refresh queued for …" confirms it.

- It works only for sources that are read on a schedule: Active, Degraded, Offline and Validating. For any other status the server refuses with "only approved, polled sources can be refreshed", although the button is still shown.
- Pressing it again while a read of the same source is already waiting does not queue a second one. The confirmation message still appears.
- Use it after you change the format or adapter settings. Those changes are used only at the next read.

#### Fetch history

The newest 100 read attempts, newest first. "No fetches recorded yet." means the source has never been read.

| Column | Meaning |
|---|---|
| "Started" | When the read began. |
| "Result" | Changed: new content was applied. Unchanged: the same content as last time. Not Modified: the server said nothing changed. Transient Failure: a temporary error, retried later. Permanent Failure: see above. Rejected: the content was received but not applied. |
| "HTTP" | The HTTP status code, if one was received. |
| "Duration" | How long the read took, in milliseconds. |
| "Size" | Bytes downloaded. |
| "Entries" | Apps in the applied content. On a `suspicious_shrink` row: apps in the rejected content (rows recorded before this was added show none). |
| "Error" | A short error code. Three codes matter for this page: `suspicious_shrink` (2.3.8), `shrink_accepted` (a shrink was applied) and `duplicate_content` (the read succeeded, but another source, named in the message, serves the same document; you can retire one of them). |
| "Content hash" | The first 12 characters of the SHA-256 hash of the content received; hover to see all 64. Empty when no content was received. Two rows with the same hash received exactly the same content. |

Only the error code is shown here. The full error message is stored but not shown on any admin page. The content hash is shown only to signed-in admins: the public source health page and API do not include it.

### 2.3.6 "Edit source" form

The form is inside the source panel, for Owner and Operator only. Change only what you need, give a reason and press **"Save changes"**.

| Field | What it changes | Notes |
|---|---|---|
| "Name" | The display name, at most 200 characters. | An empty field is ignored, so a name cannot be removed. |
| "Status" | The source's status. | See the status rules below. |
| "Trust" | The trust state. | Quarantined or Blocked stops publication. |
| "Rights" | The rights state. | Only Permitted publishes. |
| "Visibility" | Listed or Unlisted. | Sent only when you change it. When you pick the other value, the line under the field says what the change does (the same text as the confirmation, below). See "Changing the visibility" below and 2.3.9. |
| "Rights evidence" | Free text, at most 2000 characters: a link, a licence, a message. | Help text: "Required in practice for Permitted." Neither the page nor the server enforces it, but always fill it in when you set Permitted. Emptying the field removes the evidence. |
| "Format" | The format used to read the source. | Used from the next read. Changing it to GitHubReleases or GitLabReleases shows the adapter settings. |
| "Adapter settings" (box) | The same fields as in 2.3.4. | Shown when the format is GitHubReleases or GitLabReleases, or the source already has settings. Help text: "Leave a field empty to unset it." The settings are checked only when they or the format change, so a source with incomplete settings can still be renamed or disabled. If they are wrong, the cursor goes to "Bundle ID" whichever field is wrong; read the error message. |
| "Poll interval override (minutes)" | A minimum wait between scheduled reads, 5 to 1440 minutes. | **It can only slow reading down, never speed it up.** The wait is the tier's normal wait or the override, whichever is longer. Leaving the field empty keeps the current override. The new value applies from the next scheduled read; "Next run" is not recalculated. |
| "Remove the override and use adaptive polling" (checkbox) | Removes the override. | Ticking it disables the minutes field. |
| "Reason" | Audit reason, at least 3 characters. | |

If nothing changed, the form says "Nothing has changed." and sends nothing.

**Status rules**

- **Discovered** cannot be chosen; the server refuses it.
- A **Retired** source can only move to Disabled or Pending Approval. To bring it back, save Pending Approval or Disabled first, then Active.
- Setting **Active** from any other status schedules a read at once. This is how you approve a source.
- **Validating**, **Degraded** and **Offline** can be set by hand, but the next read result replaces them.

**Confirmation for risky changes.** The page asks you to confirm before it saves when you set:

- the status to Disabled, Quarantined or Retired,
- the rights to Restricted or Revoked, or
- the trust to Quarantined or Blocked.

The dialog "Confirm changes to <name>" lists the changes and explains that listings stop being published at the next publication unless the source is Active, Degraded or Offline, not quarantined or blocked, and Permitted. For a source that is Unlisted after the save, which publishes nothing, it says instead: "Its private feed address answers 404 from the next request until the source is Active, Degraded or Offline, not quarantined or blocked, and its rights are Permitted again." Everyone the address was given to loses access at once, not at the next publication. Press "Save changes" in the dialog to go ahead. Some changes also unpublish but are **not** confirmed: rights from Permitted to Unknown, and the status to Pending Approval or Validating. Check before you save.

**What a save does**

- It writes all changes and the audit entry `source.update` (with the values before and after) in one step.
- The catalog is marked changed when the source becomes publishable or stops being publishable, when trust changes to Quarantined or Blocked, or when rights change at all. A publication follows automatically (2.1).
- When rights change to Permitted, listings already read from the source that were waiting for review become eligible at once.
- When rights move away from Permitted, those listings stay marked eligible but are left out because the source no longer passes the publication rule. Setting Permitted again brings them back.
- A format or settings change does not queue a read. The next read processes the repository again with the new settings. Press "Refresh now" to see the result sooner.

**Changing the visibility.** When an edit changes the visibility, the confirmation says what happens:

- To Unlisted: "Leaves the public site and feeds now; public files follow at the next publication, which is queued."
- To Listed: "Revokes the private feed address. Its apps appear publicly after the next successful fetch."

What the save then does is described in 2.3.9, "What a visibility change does".

**Undo:** save the old values again. The audit log shows what they were. A visibility change is undone the same way, but going back to Listed revokes the private feed address, and going back to Unlisted does not restore the old address: generate a new one.

### 2.3.7 Status, trust or rights: which to change

| You want to… | Change |
|---|---|
| Stop reading a source for a while | Status → Disabled |
| Hide a source while you investigate it | Trust → Quarantined, or Status → Quarantined |
| Make sure a source is never listed | Trust → Blocked |
| Keep reading but stop publishing because permission is unclear | Rights → Unknown or Restricted |
| Record that permission was withdrawn | Rights → Revoked |
| Stop a dead repository for good | Status → Retired |
| Keep a source off the public site but give its apps to chosen people | Visibility → Unlisted, then generate a private feed address (2.3.9) |

### 2.3.8 Suspicious shrink

Sometimes a repository suddenly lists far fewer apps, for example because the upstream file was cut short. Sideload protects the catalog from this:

- If a read finds fewer apps than the Settings item **"Suspicious shrink threshold"** allows (default 0.2, so fewer than 20 % of the previous count), the new content is **not applied**. The last good data stays published.
- This applies only to sources that had at least 20 apps.
- The fetch history shows Result **Rejected** with the error `suspicious_shrink`. This does not count as a failure: it does not make the source Degraded or Offline.

The shrink is accepted, and the smaller content applied, in one of two ways:

1. **Automatically**, when exactly the same shrunken content has been read several times in a row. The Settings items "Auto-accept a shrink after (fetches)" (default 3) and "Auto-accept a shrink after (hours)" (default 24) control this. With the defaults, the drop is applied after three identical reads spread over at least 24 hours. Setting the number of fetches to 0 turns automatic acceptance off.
2. **By an Owner**, with the button **"Accept the smaller document…"** in the source panel. The button is shown only to Owners, and only while the **newest** row of the fetch history is Rejected with `suspicious_shrink` (it offers the content of that row). It stays after you accept until the queued read is recorded, and it comes back if a later read is rejected again; it is gone once the newest read is anything else. The dialog shows what you would accept: when it was read, the number of apps in that content and the number stored now, its size and its full 64-character content hash. Enter a reason and press **"Accept this document"**. The audit entry `source.accept_shrink` is written and the panel reloads.
   - For a source that is read on a schedule (Active, Degraded, Offline, Validating) a read is queued at once; the message says "A fetch of … is queued". For any other status the message says the content is applied at the source's next read.
   - The acceptance is for that exact content only (the content hash). The read that applies it records `shrink_accepted` in the fetch history. Apps missing from the accepted content are marked absent: they stay published for the Settings item "Days a removed listing stays" (default 7 days) and then leave the catalog and the public files.
   - Only an Owner's signed-in session can do this. No API key can. The same action is available to scripts as `POST /api/v1/admin/sources/{id}/accept-shrink` with `{ "contentHash": "…", "reason": "…" }`.

An acceptance applies only to the document with that exact hash. If the upstream changes again, the new content is checked again.

### 2.3.9 Unlisted sources and private feed addresses

Design: `docs/design/unlisted-sources.md` in the repository.

#### What Unlisted means

An **Unlisted** source is read, reviewed, approved and moderated exactly like any other source. The difference is that it never appears on the public site: not in the public API, search, counts, the Sources directory, the published repository files, `/sources.json`, the `/custom` feeds, the builder or `/g/`. Its apps can be added to an installer only through a **private feed address** that you give to people yourself:

```
https://<site>/private/<token>/<installer>.json
```

- The token is `ihf_` followed by 64 characters (0 to 9 and a to f). Each Unlisted source has at most one token, and therefore one address per installer.
- **The address is the secret.** Anyone who has it can use it and pass it on. There is no user account behind it.
- The rights rule is unchanged. The address answers 404 (the same "Not found" as for a wrong token) until the source is **approved** (Active, Degraded or Offline), not quarantined or blocked, with Rights **Permitted**. Moderation (exclude, take down) applies to its listings as to any other.
- An approved source with nothing to export yet (first read pending, Offline for more than 30 days, everything taken down) answers with an empty feed. Feather and KSign refuse a feed with no apps ("This source does not contain any apps").
- Every change (a new or revoked token, a visibility or rights change, a takedown, a new read of the source) affects the address from the next request. Nothing is cached on the server.
- Listed is the default for every new source, for every approved candidate and for sources discovered automatically.

#### Setting it

- **When adding a source:** choose Unlisted in the Visibility field of "Add a source" (2.3.4).
- **When approving a candidate:** choose Unlisted in the Visibility field of the Approve dialog (2.4). The new source is never public, not even for a moment.
- **On an existing source:** change Visibility in "Edit source" (2.3.6).

The list shows the badge "Unlisted" after the name of an Unlisted source (2.3.2), and the "Visibility" filter (2.3.1) shows only Listed or only Unlisted sources.

A private feed address is never accepted as the URL of a source, of this site or of any other (the test is the token's shape, `ihf_` followed by hex characters, so another host name or a short link that carries it is refused too): "Add a source" answers "The URL is a private feed address; it cannot be a source.", the public submission form refuses it, discovery skips such a link, and approving a candidate stored with one is refused with the same message.

#### The private feed panel

The source panel of an Unlisted source has a section "Private feed". It is not shown for a Listed source.

- **State line.** "No private feed address yet." or "Address created <time> (token <prefix>…). It cannot be shown again." The prefix is the first 12 characters of the token, for example `ihf_1a2b3c4d`, enough to tell which token is active.
- When the source does not pass the rights rule, the panel adds: "The address answers 404 until the source is Active, Degraded or Offline, not quarantined or blocked, and its rights are Permitted. Not met now: …", followed by what fails, for example "trust Quarantined" or "status Disabled, rights Unknown"
- **"Generate address…"** (no token yet) and **"Rotate address…"** (a token exists): Owner only. Each opens a dialog with a reason and a confirm button ("Create address" or "Rotate address"). Rotate warns: "The current address stops working at once for everyone who has it."
- **"Revoke address…"**: Owner and Operator, shown only when a token exists. Asks for a reason and confirms with "Revoke address": "The address stops working at once." The source keeps its listings, and an Owner can generate a new address later.

After Generate or Rotate, the panel shows the addresses **once**, under "Copy these addresses now. They are shown only once.":

| Installer | What the row offers |
|---|---|
| AltStore, SideStore, LiveContainer | The address in a read-only field with a "Copy" button, and an "Add to <installer>" link (`altstore://source?url=`, `sidestore://source?url=`, `livecontainer://source?url=` followed by the percent-encoded address) |
| Feather, KSign | The address with a "Copy" button, and an "Add to <installer>" link (`feather://source/`, `ksign://source/` followed by the address as it is) when the address starts with `https://`. Feather and KSign ignore an `http://` address in a link, so a site configured with an http address (a test setup) gets no link for them; copy the address instead |
| ESign, Scarlet | The address with a "Copy" button only. These installers get no add link: the person pastes the address in the installer |

Copy what you need before you leave. Pressing "Done", closing the panel, opening another source, reloading the list, reloading the page or leaving it (also when the browser keeps it for its Back button) removes the block.

Closing the dialog ("Cancel", the close button or Escape) after pressing "Create address" or "Rotate address" does not stop the request: the server still creates or rotates the address, and a rotated address stops working. When the answer arrives and the panel of that source is still open, the addresses are shown there as usual. When the panel was closed, or another source opened, before the answer arrived, the addresses are not shown: a warning says "The private feed address of <name> was created (or rotated) after its panel closed, so it cannot be shown.", and only a new rotation gives an address you can copy. **The token cannot be shown again**, not to you and not to any other administrator: the server keeps only a one-way hash of it. If it is lost, rotate.

Whether the installers accept a private address, and whether the add links open them, has not been tested on an iPhone (`docs/compatibility.md`, "Private feeds").

#### Handing an address out

What the installers do with an address comes from reading their source code, not from tests on a device (`docs/compatibility.md`, "Private feeds"). Plan for the following:

- **One token per source.** Everyone you give the source to gets the same token. You cannot withdraw access from one person: **rotating is the only control**, and it stops the address for everyone; then send the new address to the people who should keep access.
- **The address is not hidden on the device.** Feather and KSign show it under the source's name and have one-tap "Copy" and "Export" (all source addresses at once); LiveContainer shows it, selectable, in its Add Source sheet. Anyone you give it to can pass it on in seconds.
- **The address is stored on the device** for as long as the source stays added, in plain text in the installer's own data, which device backups probably include. AltStore's code hands the address to its third-party analytics service (TelemetryDeck) when an app from the source is installed, updated or refreshed, and SideStore writes an add link it receives to its own log file. Treat a handed-out address as known to more than the person you sent it to.
- **An add link adds the source at once.** LiveContainer, Feather and KSign add it without asking; AltStore and SideStore open a preview first. Never hand out the `https://altstore.io/source/...` web form of an address: it sends the token to AltStore's web server.
- **What a device already loaded stays there.** Rotating or revoking stops further reads at once, but AltStore keeps the app list it last read after the address starts answering 404 (SideStore probably does the same), and LiveContainer keeps the last file on disk and reads it again at each launch. Download links point to the upstream, so an app someone already saw stays downloadable from there.
- **After a rotation each person removes the old entry.** AltStore, SideStore and LiveContainer treat the new address as a new source and keep the old one, failing. Feather and KSign refuse the new address with "Repository already added." until the old entry is deleted, because the repository identifier does not change with the token.
- Send each person the address (or add link) for **their** installer, through a private channel.
- The feed is named after the source and carries its own repository identifier (one per installer, without the token), so installers that tell repositories apart by identifier keep it separate from Sideload's public repository.

#### If an address leaks

Rotate it at once (Owner): the old address answers 404 from the next request. Then send the new address to the people who should keep access, and tell them to delete the old entry first. Revoke instead if nobody should have access for now. Rotating does not take back an app list a device already read. See also `docs/runbooks.md`, "A private feed address leaked".

#### What a visibility change does

**Listed → Unlisted**, saved in one step:

- the source is hidden from the public API at once, together with the apps only it lists;
- a publication is queued at once (as for a takedown), so the public repository files, `/sources.json` and `/custom` drop it at that publication; the previous generation under `/g/` is refused, and a rollback to a generation that contains the source is refused, as for a rights revocation;
- a read of the source is queued (for a source that is read on a schedule), and that read re-applies the repository even if it has not changed, so the private feed gets the source's own names, descriptions and dates;
- display fields the source had supplied for an app that another source also lists are dropped, and its tags leave the public tag lists.

What stays public: an app name, developer or category the source had supplied as the display provider, and version dates, minimum OS and changelogs it had filled in, until a listed source's next read replaces them. Copies of public files that others already downloaded, and browser and Cloudflare caches (a few minutes), are outside Sideload's control.

**Unlisted → Listed**, saved in one step:

- the private feed address is revoked at once (the audit entry `source.update` records `tokenRevoked: true` in its "after" view);
- the source's listings return to waiting for review, and a read of the source is queued;
- **its apps appear publicly only after that read has been applied**, with one exception below. If the source cannot be read, its listings stay unpublished until it can.
- Setting rights to Permitted, in the same or a later save, does not publish a listing whose app, variant or version so far only Unlisted sources have seen. A later save that sets Permitted does publish, before that read, the source's listings of apps, variants and versions that a Listed source already lists.
- Nothing about the unlisted period becomes public. The time each version and download link was first seen becomes the time of the change; the link check times are cleared, so the links are checked again; the source's fetch history from before the change is **deleted** (it is gone from the panel's "Fetch history" too) and its quality score starts again from nothing. The public source answers give the time of the change as the source's creation time and show no last change, last success or last fetch from before it until a read after the change sets them. The admin pages keep the real creation time.
- **Changed back to Unlisted before that read:** when its rights are Permitted, the listings that were waiting for the read are back in the private feed at once. Listings you excluded or took down stay so, and with other rights they keep waiting.

#### What the admin pages show

An application that only Unlisted sources list appears on the Catalog page (section 3) under its **bundle ID** as its name, with no developer, icon or description. The name the source states is used only in its private feed. Once a Listed source lists the same app, the Listed source's details are used.

---

## 2.4 Discovery queue

**Where:** "Discovery queue" in the left menu.

**What it is for:** reviewing repositories that Sideload found or that visitors suggested, and deciding whether to add them as sources.

The text under the title says: "Candidate sources found by discovery or submitted by visitors. Nothing is fetched or published until a candidate is approved with an explicit rights decision. Approving also chooses whether the source is Listed (shown publicly) or Unlisted (never shown publicly; exported only through its private feed address)."

**Who can do what:**

| Action | Owner | Operator | Moderator | Auditor | API key scope |
|---|---|---|---|---|---|
| View candidates | yes | yes | yes | yes | any `admin.*` scope |
| "Approve…", "Reject…" | yes | yes | no | no | `admin.operate` |

### Where candidates come from

- **Discovery:** active sources are re-read regularly for links to other repositories. The Settings items "Discovery interval (hours)" and "New candidates per run" control this. Each new link becomes a candidate. "Discovered from" shows which source linked to it.
- **Visitor submissions:** the source submission form on the public site. "Submitted by" shows `public`.

Each new candidate is then **validated**: Sideload downloads it safely, detects the format and counts the apps.

- A candidate whose host is in the Settings item **"Auto-approved hosts"** (Discovery group) is added as a source automatically after a good validation. It becomes Active, with Rights **Unknown** and Trust Unreviewed, so it is read but **nothing is published** until a person sets Rights to Permitted on the Sources page.
- All other good candidates wait for a person, in the state Pending Review.

### Candidate states

| State (badge) | Meaning | Can be approved or rejected? |
|---|---|---|
| Discovered | Recorded and waiting for validation, or waiting to retry after a temporary error. | yes |
| Validating | Being checked right now. | yes |
| Pending Review | Validated; waiting for your decision. | yes |
| Approved | A source was created, by a person or automatically for an auto-approved host. | no |
| Rejected | Rejected by a person, or automatically: unreachable after the number of tries in "Validation attempts" (Settings), unreadable, or without any valid app. | no |
| Duplicate | The URL, another form of the same GitHub address, or identical content is already a source. | no |

The same URL is never queued twice. If a rejected URL is found or submitted again, the existing candidate only gets a newer "Last seen" date. It does not reopen.

### Filters and buttons

| Control | What it does |
|---|---|
| "State" | Shows one state. **Default: Pending Review.** "Any state" shows everything. Reloads at once. |
| "Apply" | Reloads the list. |
| "Clear" | Goes back to **Pending Review**, not to "Any state". |
| "Reload" | Reloads the current page. |

50 candidates per page, newest first, with "Previous" and "Next". When the list is empty it reads "No candidates in this state."

### Candidate card

Each candidate is a card. Its title is the detected name, or the URL when no name was detected. A state badge sits next to the title.

| Field | Meaning |
|---|---|
| "Candidate" | The candidate's number, for example #12. |
| "URL" | The candidate's address. Anything after "?" is hidden. |
| "Detected format" | The format found by validation. |
| "Detected entries" | Number of apps found by validation. |
| "Discovered from" | The address of the source that linked to it, if any. |
| "Submitted by" | `public` for a visitor submission. A dash otherwise. |
| "First seen", "Last seen" | When the URL was first and last found or submitted. |
| "Review note" | The reason given when it was approved or rejected, or a note from automatic approval. |
| "Evidence" | What validation found (see below). |

**Evidence** is a short summary written by Sideload, never a copy of the upstream content. It can contain:

- `checkedAt`: when it was checked
- `reason`: the result, one of
  - `valid`: good, waiting for review
  - `already_a_source`: duplicate address
  - `identical_content`: another address of a document that a source already serves
  - `unreachable`: could not be downloaded
  - `unparseable`: not a format Sideload reads
  - `no_valid_entries`: no usable apps
  - `auto_approved_host`: added automatically
  - `retry_pending`: waiting to try again
- `httpStatus`, `bytes`, `contentHash`
- `format`, `adapterVersion`, `schemaVersion`
- `entries`, `versions`, `issues`, `issueCodes`, `linkedSources`
- `errorCode`, `attempts`
- `sourceId`, for a duplicate

Before validation, a visitor submission's evidence reads "Public submission; submitter confirmed listing rights." followed by the visitor's note and contact, if given. Validation replaces this text with the summary above.

- That tick box is the visitor's claim, not evidence. Check the rights yourself before you set Permitted.
- The contact may be personal data, and every admin role can see it, Auditors included. Treat it accordingly.

### "Approve…"

Shown only to Owner and Operator, and only on candidates in the Discovered, Validating or Pending Review state. Opens the dialog "Approve candidate #N".

| Field | Required | What it does |
|---|---|---|
| "Source name (optional)" | no | Prefilled with the detected name. At most 200 characters. When empty, the detected name is used, otherwise the host name. |
| "Rights" | **yes, no default** | "Permitted: listings may be published", "Unknown: add the source but keep its listings unpublished", "Restricted: add the source, do not publish" or "Revoked: add the source, do not publish". |
| "Rights evidence (optional)" | yes for Permitted | Where permission comes from: a link to the publisher's statement, a licence, a message. At most 2000 characters. The dialog requires it when Rights is Permitted. |
| "Trust (optional)" | no | "Leave unreviewed" (the default), Publisher Verified or Community Reviewed. Quarantined and Blocked are not offered: the help text says "To keep a candidate out, reject it instead." The server also refuses them with "A quarantined or blocked source cannot be approved; reject the candidate instead." |
| "Visibility" | no (Listed is preselected) | Listed (the default) or Unlisted, with the same option texts as in "Add a source" (2.3.4). An Unlisted source is created hidden from the public site and is never public; see 2.3.9. |
| "Reason" | yes | Saved as the candidate's "Review note" and in the audit log. |

Pressing **"Approve"** does all of this in one step:

- It creates a source with Status **Active** (not Pending Approval) and the rights and trust you chose. The format is the detected format, or Unknown.
- It marks the candidate **Approved**.
- It queues the first read of the new source ahead of scheduled reads.
- It writes the audit entry `candidate.approve`.

The message "Approved. Source "…" was created with rights …" confirms it.

The listings appear publicly only after that first read, only if the rights are Permitted, and only at the next publication.

If the URL is already a source, or a known address of one, the server refuses with "This URL is already registered as source N."

Pitfalls:

- You cannot give adapter settings here. For a GitHub or GitLab releases list, open the new source on the Sources page, set Format to GitHubReleases or GitLabReleases, fill in the bundle ID and app name, and press "Refresh now".
- Approving a candidate that is still Discovered or Validating skips the validation result. The format may be Unknown and no name may be detected.
- **Undo:** approval cannot be reversed on this page. To undo it, disable, quarantine or retire the new source on the Sources page, or set its rights to something other than Permitted.

### "Reject…"

Shown only to Owner and Operator, on the same candidates as "Approve…". The dialog "Reject candidate #N" says "The candidate is marked Rejected and no source is created." Enter a "Reason" and press **"Reject"**.

This sets the state to Rejected, saves the reason as the "Review note" and writes the audit entry `candidate.reject`. If the candidate was being validated at that moment, your decision wins.

**Undo:** a rejected candidate cannot be reopened or approved, and finding or submitting the same URL again does not reopen it. If you change your mind, add the URL with "Add source" on the Sources page.

---

## 2.5 Common tasks

### Add a repository from the researched list

`docs/candidate-sources.md` in the repository is a researched list of official publisher repositories. Each entry has its URL, suggested trust, licence and evidence. Nothing on it is added automatically. Re-check the evidence before you approve; ownership, licences and addresses change.

1. Open **Sources** and press **"Add source"**.
2. Paste the URL into "Repository URL". Leave "Format (optional)" on "Detect automatically", unless it is a GitHub or GitLab releases list.
3. Enter a "Reason", for example "Adding from candidate-sources.md #2", and press **"Add source"**.
4. The source panel opens. Continue with the next task.

### Approve a source you added

1. Open the source's panel by clicking its name.
2. In "Edit source":
   - set "Status" to **Active**,
   - set "Trust" to the suggested trust (Publisher Verified or Community Reviewed),
   - set "Rights" to **Permitted**,
   - paste the evidence (licence, publisher statement, link) into "Rights evidence".
3. Enter a "Reason" and press **"Save changes"**.
4. The source is read within a minute or so. Close and reopen the panel; "Fetch history" shows the result, and "Format" and "Entries" fill in.
5. The listings are published at the next publication, usually within 1 to 10 minutes.

### Add a GitHub releases source

1. In **"Add source"**, enter the releases address, ending in `/releases`. Add `?per_page=100` to cover up to 100 releases.
2. Set "Format (optional)" to **GitHubReleases**.
3. Fill in "Bundle ID (required for GitHub and GitLab releases)" and "App name (required for GitHub and GitLab releases)". Fill in the other settings only where the publisher states them.
4. Give a reason, press **"Add source"**, then approve it as above.

### Add a GitLab releases source

Follow the steps for GitHub releases with two differences: the address is
`https://gitlab.com/api/v4/projects/<project ID>/releases` (the project ID is on the project's page, under the three-dot
menu), and the format is **GitLabReleases**. A self-hosted GitLab works the same way on its own host.

### Review quarantined app files

Sideload opens the app files of every GitHub and GitLab source and recognises an app by the ID inside the file, so a renamed
file needs no change. A new app in a project is added by itself. One that looks modified, or like someone else's app, waits.

1. Open **App files** and set "State" to **Quarantined**. "State" also says why each file is held.
2. Press "Approve" to list the app, or "Reject" to keep it out. Give a reason. The decision also covers later files of that app
   in the same source, which is read again at once.

To check apps that are already listed, set "Signs of a copy" to **Only with signs** and "State" to **Listed**. The main app of a
source stays listed even when its file shows a sign, because you approved the source; change the source if the app should go.
These checks do not find spyware that is built into an app.

The page keeps a record of every file found: also unreadable ones, other builds of an app that is already listed, and files the
project no longer offers. A rejected app that was listed leaves the site with the next publication.

### Review the discovery queue

1. Open **Discovery queue**. It shows Pending Review candidates. Choose "Any state" in "State" to see candidates still being checked.
2. For each card, check the URL, "Detected format", "Detected entries" and "Evidence".
3. Find out who runs the repository and whether listing its apps is allowed.
4. If it is acceptable, press **"Approve…"**. Choose the rights explicitly; choose "Permitted" only with evidence and fill in "Rights evidence". Then press **"Approve"**.
5. If not, press **"Reject…"** with a reason.

### Take a source off the public site quickly

1. Open the source's panel.
2. Set "Trust" to **Quarantined**, or "Status" to **Disabled**.
3. Give a reason, press **"Save changes"**, and confirm.
4. Its listings leave the public files at the next publication. For an urgent takedown of particular apps, use the Catalog page (section 3).

### Give someone a source without publishing it

1. Add the source (or approve the candidate) with Visibility **Unlisted**, or change an existing source to Unlisted in "Edit source".
2. Approve it as usual: Status Active, Rights **Permitted** with evidence. The private address answers 404 until then.
3. An Owner presses **"Generate address…"** in the "Private feed" section of the source panel, gives a reason and confirms.
4. Copy the address for the person's installer, or its add link, and send it privately. It is shown only once. Tell the person that the address is the key: anyone they show it to can use it (2.3.9, "Handing an address out").

### A private feed address leaked

1. Open the source's panel. An Owner presses **"Rotate address…"**, gives a reason and confirms. The old address stops working at once.
2. Copy the new addresses and send them to the people who should keep access. They delete the old entry in their installer, then add the new address (Feather and KSign refuse it while the old entry exists).
3. To stop all access instead, press **"Revoke address…"**.
4. A device that already read the feed can keep its app list (2.3.9, "What a device already loaded stays there"); the download links in it are the upstream ones.

### Disable or retire many sources at once

1. On **Sources**, filter the list, for example "Status" Offline.
2. Tick the sources, or use the header checkbox for the whole page.
3. Choose the action in the bulk list and press **"Preview and apply…"**.
4. Enter a reason, press **"Preview"**, check the count, then press the action button.

### A source stopped updating and shows `suspicious_shrink`

1. Check the upstream repository. Did it really remove most of its apps?
2. If it did, wait. With the default settings the drop is applied after three identical reads over at least 24 hours.
3. If it must be applied sooner, an Owner opens the source panel and presses **"Accept the smaller document…"** (2.3.8).
4. If the upstream file is broken, do nothing. The last good data stays published.

### Bring back a retired source

1. Open its panel and set "Status" to **Pending Approval** (or Disabled). Save with a reason.
2. Set "Status" to **Active** and save again. A read is scheduled at once.
