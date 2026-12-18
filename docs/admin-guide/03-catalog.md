# 3. Catalog, Reports and Download health

This section covers three admin pages:

| Page | Sidebar label | What it is for |
|---|---|---|
| Catalog | **Catalog** | Find any application, fix its metadata, merge, unmerge or split it, edit its variants, and moderate it (exclude, include, take down, restore). |
| Reports | **Reports** | Read and close the reports visitors send (abuse, corrections, takedown requests, broken links). |
| Download health | **Download health** | See whether the upstream download links still work. |

## 3.0 Words used on these pages

| Word | Meaning |
|---|---|
| Application | One app in the catalog, identified by its bundle ID. Each has a number, shown as `#123`. |
| Variant | One flavour of an application, for example the original build or a modified build. An application has one or more variants. |
| Version | One release of a variant (for example `2.4.1`). |
| Observation (listing) | One version as one source offers it. If two sources list the same version, that is two observations. Moderation works on observations. When you moderate a single observation by ID, you use the **download link ID** shown on the Download health page. |
| Eligibility | The moderation state of one observation. See the table below. |
| Publication | The set of static files (the repository JSON files) that installers read. Sideload rebuilds it after the catalog changes. See section 4 (Publications). |

Eligibility states (shown as badges):

| Badge | Meaning | Published? |
|---|---|---|
| **Eligible** | Allowed. | Yes, if the source is publishable and the link is usable. |
| **Pending Review** | The source's rights are not yet **Permitted**, so the listing waits. | No |
| **Absent** | The source stopped listing this version, and the grace period has passed. It comes back by itself if the source lists it again. | No |
| **Excluded** | An administrator excluded it. | No |
| **Taken Down** | An administrator took it down. | No |

Every change on these pages asks for a **Reason** (3 to 1000 characters). The reason is stored in the audit log (see section 6, Audit log) with who did it and when.

---

## 3.1 Catalog page

### Who can use it

| Role | Access |
|---|---|
| Owner, Operator, Moderator | Full use of the page. |
| Auditor | The page is hidden from the sidebar. Opening it directly shows "You do not have access to this page". |

API keys: every change on this page needs a key with the `admin.moderate` scope. Reading an application needs any admin scope.

### Page layout

The page has three parts:

1. **Find an application** (left): search and open by ID.
2. **Application** (right): the details of the opened application, with all its actions.
3. **Moderate by ID** (right, below): moderate something you cannot open from the application view.

### 3.1.1 Find an application

| Control | What it does |
|---|---|
| **Name or bundle ID** field and **Search** button | Searches the **published** catalog only, the same search the public site uses. Shows up to 25 results. If there are more, the list says "(first page; refine the search to narrow it)". |
| Search result | Each result shows the name, bundle ID, `#ID`, category, latest version and number of variants. Click a result to open it in the Application panel. |
| **Application ID** field and **Open** button | Opens any application by its number, **published or not**. Use this for excluded, taken-down, merged or never-published applications, which search cannot find. The ID must be a positive whole number. |

Pitfall: an application you just excluded or took down disappears from search. Keep its ID, or find it in the audit log, so you can open it again with **Open**.

Tip: you can link straight to an application with `/admin/catalog.html?app=123`.

### 3.1.2 Application panel

When an application is open, the panel shows:

**Title and status line**

| Item | Meaning |
|---|---|
| Name (`#ID`) | The application's name and number. |
| **Publishable** / **Not Publishable** badge | Publishable means: the application is not merged into another one, and at least one of its observations is **Eligible** from a publishable source. This is a quick guide only. It does not look at link state or at how long a listing has been absent, so the published files can still differ slightly. |
| **Merged** badge, "into application #N" | This application is merged into another one. Click the link to open the target. A merged application is not listed on its own until it is unmerged. |

**Action buttons**

| Button | When it is available | Section |
|---|---|---|
| **Correct metadata…** | Always | 3.1.3 |
| **Merge into…** | Not when this application is merged, and not when other applications are merged into it. | 3.1.4 |
| **Unmerge…** | Only when this application is merged. | 3.1.5 |
| **Split variants…** | Only when the application is not merged and has at least two variants. | 3.1.6 |
| **Moderate…** | Always. Moderates the whole application. | 3.1.8 |

**Applications merged into this one**: shown only on a merge target. It lists each merged application as a link, with its own **Unmerge…** button.

**Details**

| Field | Meaning |
|---|---|
| **Bundle ID** | The canonical bundle ID. It cannot be edited. |
| **Developer** | From the sources. |
| **Subtitle** | From the sources. |
| **Category** | The category. "(locked)" means sources cannot change it (see 3.1.3). |
| **Icon URL** | Shown as text, never as a clickable link. Query strings are hidden. |
| **Created**, **Updated** | When the record was created and last changed. |
| **Description** | Click to expand. |

**Variants table**

| Column | Meaning |
|---|---|
| **Variant** | The label, then the internal variant key and `#ID`. |
| **Modification** | **Unknown**, **Original**, **Open Source** or **Modified**. |
| **Provenance** | **Unverified**, **Publisher Claimed**, **Verified** or **Conflicting**. |
| **Latest** | The newest version and its release date. |
| **Versions** | How many versions the variant has. |
| **Observations** | Count of observations in each eligibility state (only non-zero states are shown). |
| **Publishable** | How many observations are Eligible and come from a publishable source. |
| **Actions** | **Edit** (3.1.7) and **Moderate** (moderates this one variant, 3.1.8). |

**Sources (provenance) table**: every source that lists this application.

| Column | Meaning |
|---|---|
| **Source** | Source name, `#ID` and its URL (as text, query hidden). |
| **Status** | Three badges: the source's status, trust state and rights state. |
| **Source publishable** | **Yes** when the status, trust and rights all allow publishing. |
| **Versions** | How many of this application's versions this source lists. |
| **Observations** | Eligibility counts for this source's listings of this application. |
| **Seen** | First seen, "to" last seen. |
| **Listed now** | **Yes**, or an **Absent** badge when the source no longer lists any version of this application. |
| **Actions** | **Moderate source**. |

Pitfall: **Moderate source** acts on **every listing that source provides, in every application**, not just this one. The page says so above the table.

### 3.1.3 Correct metadata

Button: **Correct metadata…**. Dialog title: "Correct metadata of *name*".

Only the fields you change are sent. If you change nothing and press **Save corrections**, the dialog says "Nothing has changed." and stays open.

| Field | What it does |
|---|---|
| **Name** | Required, at most 200 characters. |
| **Description (optional)** | At most 20,000 characters. Leave it empty to clear the description. |
| **Icon URL (optional)** | Must be an `https://` URL. Leave it empty to clear the icon. |
| **Category (optional)** | **Unknown**, **Games**, **Apps**, **Emulators**, **Utilities** or **Developer Tools**. Choosing a different category **locks** it, so sources cannot change it later. If the stored category is one the page does not know, a warning is shown and the list starts at "Keep the stored category". |
| **Unlock the category so upstream sources can set it again** (checkbox) | Removes the lock. The category itself is kept. While ticked, the category list is disabled: you cannot change and unlock in the same save. |
| **Reason** | Required. |

What happens when you save:

- The application record is changed at once.
- The catalog is marked as changed. The next scheduled publication includes it (see 3.4).
- Audit entry `catalog.app.correct`, with the values before and after.

Undo: open the dialog again and set the old values. The audit entry shows what they were.

Pitfalls:

- **Only the category can be locked.** The name, description and icon can be replaced again when a source that supplies this application's display information is fetched later. If a correction keeps being overwritten, fix it at the source, or exclude that source's listings.
- Choosing a category always locks it, even if you choose **Unknown**.

### 3.1.4 Merge

Use merge when two application records are really the same app (for example, two bundle IDs for one app).

Button: **Merge into…** on the application that should disappear. Dialog title: "Merge *name* into another application".

| Field | What it does |
|---|---|
| **Target application ID** | The application to merge into. It must be a different application. |
| **Reason** | Required. |

Button: **Merge**.

What happens:

- This application is recorded as merged into the target. **Nothing is moved or deleted.**
- From then on its variants are listed **under the target**, in the public API and in the next publication. It is not listed on its own.
- Any standing **exclusion or takedown of the target application** now also covers the merged application's listings. A merge never lifts anything.
- New data from sources keeps following the merge: the merged application is never created again as a separate app.
- The catalog is marked as changed. Audit entry `catalog.merge`.

The server refuses a merge when:

| Message (shortened) | What to do |
|---|---|
| "...is already merged into..." | Unmerge it first, or merge its target instead. |
| "...is itself merged into N; merge into that one instead." | Use the final target's ID. |
| "N application(s) are merged into X; unmerge them first..." | Unmerge those first. Merges are kept one level deep so each can be undone. |

Undo: **Unmerge…** (3.1.5). It reverses the merge fully.

### 3.1.5 Unmerge

Buttons: **Unmerge…** on a merged application, or **Unmerge…** next to an entry in "Applications merged into this one".

Dialog: "Unmerge *name*". It says the application "is no longer merged into" the target, and that "It is listed on its own again at the next publication, if its listings are eligible." Enter a **Reason** and press **Unmerge**.

What happens:

- The merge link is removed.
- Moderation that applied only because of the target (for example, a takedown of the target application) **no longer applies** to this application's listings. Its own exclusions and takedowns, and those of its sources, variants and versions, still apply.
- The catalog is marked as changed. Audit entry `catalog.unmerge`.
- The page then opens the unmerged application.

Undo: merge it again.

### 3.1.6 Split variants

Use split when one application record holds variants that are really different apps (for example, an unrelated mod that uses the same bundle ID).

Button: **Split variants…**. Dialog: "Split *name*".

| Field | What it does |
|---|---|
| **Variants to move** | Tick the variants that move out. Each shows its label, `#ID` and number of versions, with its modification and key below. You must leave **at least one** variant behind. At most 500 per split. |
| **Name of the new application** | Required, at most 200 characters. Starts with the current name. |
| **Reason** | Required. |

Button: **Split**.

What happens:

- A new application is created with the **same bundle ID**. It gets a copy of the description, icon, subtitle, developer, category (and its lock), tags and screenshots.
- The ticked variants move to it, with their versions and download links.
- Later fetches keep sending those variants to the new application.
- Release dates are recalculated for both applications.
- The catalog is marked as changed. Audit entry `catalog.split`, which records the new application's ID.
- A message shows the new application's name and number. The page stays on the original application.

Undo: there is **no unsplit**. To list the moved variants under the original again, open the new application and **Merge into…** the original. The variants then stay in the new record but are listed under the original.

Pitfall: a split is refused on a merged application. Unmerge it first.

### 3.1.7 Edit a variant

Button: **Edit** in a variant row. Dialog: "Edit variant *label*". The dialog reminds you: "Set provenance to Verified only with publisher evidence; it is not a safety claim."

Only the fields you change are sent. If nothing changed, the dialog says "Nothing has changed."

| Field | What it does |
|---|---|
| **Label** | Required, at most 200 characters. The name shown for this variant. |
| **Modification (optional)** | **Unknown**, **Original**, **Open Source** or **Modified**. |
| **Provenance (optional)** | **Unverified**, **Publisher Claimed**, **Verified** or **Conflicting**. |
| **Reason** | Required. |

Button: **Save variant**.

What happens:

- The variant is changed at once. The catalog is marked as changed.
- Audit entry `catalog.variant.update`, with label, modification and provenance before and after.
- Provenance matters for the **verified** edition (`repo.verified.json`) and the `verified` filter of custom repositories: a listing is in it only when its source's trust is **Publisher Verified** and the variant's provenance is **Verified**.

Undo: edit again and set the old values (see the audit entry).

Pitfalls:

- Sources never change the label or provenance you set.
- If you set **Modification** to **Unknown**, a source can fill it in again at the next fetch. Sources only fill a modification that is Unknown.

### 3.1.8 Moderation: exclude, include, take down, restore

Moderation decides whether listings are published. It never deletes anything.

**Where to start it**

| Button | Scope (what it covers) |
|---|---|
| **Moderate…** (application actions) | The whole application: all its variants, versions and observations. If other applications are merged into it, their listings are covered too. |
| **Moderate** (variant row) | One variant and all its versions. |
| **Moderate source** (sources table) | **Every** listing from that source, in all applications. |
| **Moderate by ID** form | Any of the five target types, by ID (see 3.1.9). |

**The Moderate dialog**

Title: "Moderate *type* #*ID*". It shows the target and, in bold, what the chosen action will do.

| Field | What it does |
|---|---|
| **Action** | **Exclude**, **Include**, **Take down** or **Restore**. The bold text and the submit button change to match the action. |
| **Related report ID (optional)** | Links this action to a report. The report must exist. This **does not close the report**: close it on the Reports page. |
| **Reason** | Required. Stored with the moderation record and in the audit log. |

After you apply it, a message says how many observations changed, and "A publication was queued." for a takedown. The application view reloads.

**What each action does**

| Action | Observations it changes | Publication | Audit entry | Undo with |
|---|---|---|---|---|
| **Exclude** | Eligible, Pending Review and Absent become **Excluded**. Taken-down ones stay Taken Down. | Leaves the published files at the next scheduled publication. | `catalog.exclude` | **Include** |
| **Include** | Excluded and Pending Review become **Eligible**. It does **not** lift a takedown. | Returns at the next scheduled publication, if the source and link allow it. | `catalog.include` | **Exclude** |
| **Take down** | Everything except already taken-down becomes **Taken Down**, including Excluded ones. | A publication is **queued at once**. See "How a takedown reaches the published files" below. | `catalog.takedown` | **Restore** |
| **Restore** | Lifts the takedowns recorded **on this same target** only. Each observation goes back to what other standing actions still require: Taken Down if another takedown covers it, Excluded if an exclusion covers it, otherwise Eligible (or Pending Review if the source's rights are not Permitted). | Returns at the next scheduled publication. | `catalog.restore` | **Take down** |

Rules to remember:

- **Decisions stick.** New versions that arrive later from a source, application, variant or version that is excluded or taken down get the same state. You do not need to repeat the action after each fetch.
- **A takedown beats an exclusion.** Include never lifts a takedown. Only Restore does.
- **Restore is exact.** Restoring a source does not bring back an application that is taken down on its own, and does not undo an exclusion.
- **Include is broad.** Include makes every Excluded **and Pending Review** observation in its scope Eligible, including ones excluded through a wider target (for example, a whole source). Including an application whose source has rights that are not Permitted still does not publish it: the source must be publishable too.
- Nothing is deleted. You can always reverse an action.

### Takedown or exclude: which to use

| | Exclude | Take down |
|---|---|---|
| Use it for | Everyday cleanup: wrong, duplicate, low-quality or unwanted listings. | Emergencies: legal requests, malware, harmful content. Anything that must go now. |
| Speed | Next scheduled publication (with default settings, about a minute after the first change). | A publication is queued immediately. |
| Undone by | Include | Restore only (Include cannot lift it) |
| Overrides the other | No | Yes |
| Blocks rolling back to older publications | Yes | Yes |

### How a takedown reaches the published files

You do not need to do anything else after a takedown. In the same step as the takedown:

1. The observations are marked Taken Down. The public API and site read the database, so they stop showing them straight away (public API answers may be cached for up to 60 seconds).
2. A publication job is queued to run now. If a publication is already running, the catalog stays marked as changed and another publication follows it.
3. Older copies of the files stop being served: the versioned URL of the previous publication is refused once a takedown or exclusion is recorded after it was built.
4. If publishing was paused by a rollback (Publications page), the pause is released automatically within about 30 seconds and a new publication is built.
5. A rollback to any publication built before the takedown is refused while the takedown stands.
6. Custom repositories are built from the current publication, so they follow it.

Exclusions have the same effect on points 3, 4 and 5. The difference is point 2: an exclusion waits for the next scheduled publication.

Check the result on the Publications page (a new publication should become Current) and on the Jobs page (a Publish job).

### 3.1.9 Moderate by ID

Use this for targets you cannot reach from the application view, such as one single version, one observation, or an application you only know by ID.

| Field | What it does |
|---|---|
| **Target type** | **Observation (download link ID)**, **Version**, **Variant**, **Application** or **Source (every listing it provides)**. |
| **Target ID** | The ID of that target. Required. For **Observation**, use the **link #** shown on the Download health page. |
| **Action** | The action to preselect in the dialog. |
| **Report ID (optional)** | A related report. |

Button: **Review…**. It opens the same Moderate dialog (3.1.8). Nothing changes until you press the action button there.

The Reports page fills this form for you: clicking a report's **Target** opens the Catalog page with the target type, target ID and report ID already filled in.

If the ID does not exist, the dialog shows "No *type* with id *N*."

---

## 3.2 Reports page

Visitors send reports from the public site. This page lists them and lets you close them.

### Who can use it

| Role | Access |
|---|---|
| Owner, Operator, Moderator | See reports and resolve them. The **Target** is a link to the moderation form. |
| Auditor | See reports only. No **Resolve…** button, and the target is plain text. |

API keys: listing needs any admin scope; resolving needs `admin.moderate`.

### Controls

| Control | What it does |
|---|---|
| **Reload** (top right) | Reloads the current page of results. |
| **State** filter | **Any state**, **Open**, **Resolved**, **Dismissed** or **Duplicate**. The page opens on **Open**. Changing it reloads the list. |
| **Kind** filter | **Any kind**, **abuse**, **correction**, **takedown**, **broken link** or **other**. Changing it reloads the list. |
| **Clear** | Sets both filters to Any (so closed reports are shown too) and reloads. |
| **Previous** / **Next** | Move between pages of 50 reports, newest first. |

### Columns

| Column | Meaning |
|---|---|
| **Received** | When the report arrived. |
| **Kind** | abuse, correction, takedown, broken link or other, as chosen by the visitor. |
| **Target** | What the report is about: application, variant, version, source or download, with its ID. For moderators, a link to **Moderate by ID** on the Catalog page. A **download** target opens as an **Observation** (the download link ID). |
| **Message** | The visitor's text. |
| **Contact** | Contact details the visitor chose to give, if any. Treat it as personal data. |
| **State** | **Open**, **Resolved**, **Dismissed** or **Duplicate**. |
| **Resolution** | Your closing note, and "Closed *date*". |
| **Actions** | **Resolve…**, only on Open reports and only for moderators. |

### Resolve or dismiss a report

Button: **Resolve…**. Dialog: "Resolve report #*N*". It shows the visitor's message and says: "Moderating the target is a separate action."

| Field | What it does |
|---|---|
| **Outcome** | **Resolved (action taken or correction made)**, **Dismissed (no action needed)** or **Duplicate (already reported)**. |
| **Resolution** | Required, 3 to 2000 characters. "What was done. Kept with the report." |
| **Reason** | Required. Goes to the audit log. |

Button: **Resolve**.

What happens:

- The report gets the chosen state, your resolution text and the closing time.
- Audit entry `report.resolve`.
- Nothing else changes. Resolving does **not** moderate anything, and nothing is sent to the visitor.

Undo: none. A closed report cannot be reopened, and resolving it again is refused ("...is already *state*").

Pitfalls:

- Do the moderation **first**, then resolve. Resolving alone leaves the listing published.
- Entering the report ID in the Moderate dialog links the action to the report but leaves the report Open.

---

## 3.3 Download health page

Sideload does not host app files. It checks that the download links from sources still answer. This page shows the result for each link.

### Who can use it

All roles (Owner, Operator, Moderator, Auditor) can read it. There are no actions on this page. API keys need any admin scope.

### Controls

| Control | What it does |
|---|---|
| **Reload** | Reloads the current page. |
| **State** filter | **Any state**, **Unknown**, **Available**, **Unavailable**, **Expired** or **Blocked**. Changing it reloads the list. You can also link to a state with `?state=Expired`. |
| **Apply** | Reloads with the chosen filter. |
| **Clear** | Resets the filter to Any state and reloads. |
| **Previous** / **Next** | Pages of 50 links, newest link first. |

### Columns

| Column | Meaning |
|---|---|
| **Application** | Application name, then "Version *x* · link #*ID*". The link ID is the ID to use for **Observation** in Moderate by ID. |
| **Source** | The source that offers the link. Click to open the Sources page filtered by that name. |
| **URL** | The link as text. The query string is replaced by `?…`, so signed tokens are never shown. |
| **State** | See below. |
| **Last checked** | When it was last checked. A dash means never. |
| **Failures** | Failed checks in a row. Resets to 0 when the link works again. |

### Link states

| State | How it is reached | In published files? |
|---|---|---|
| **Unknown** | New links start here. A check that cannot tell (time-out, HTTP 429, server error 5xx) keeps the link's previous state, so a link stays Unknown until a check gives a clear answer. | Yes |
| **Available** | The server answered with success (2xx). | Yes. When a version has several links, an Available one is preferred. |
| **Unavailable** | The file is gone (HTTP 404 or 410), the host name does not exist, or the URL is not valid. | Yes. It is not removed, but an Available link of the same version is preferred. |
| **Expired** | Access was refused (HTTP 401 or 403). Usually an expired signed URL. | **No** |
| **Blocked** | The link's host has no public address (for example it points to a private or local network), so Sideload will not contact it. | **No** |

### What a check does

- It sends a `HEAD` request, or a one-byte ranged `GET` when the server refuses `HEAD`. It **never downloads the file**.
- Healthy links are checked about once a day.
- After a failure (Unavailable, Expired, Blocked) the next check is after about 6 hours, then 12, 24, 48 hours and so on, up to 7 days.
- After an unclear result (Unknown) it tries again after about 1 hour, doubling up to a day. An unclear result does not count as a failure.
- Links are only checked while their source is Active, Degraded or Offline, not quarantined or blocked, and at least one listing of that version from that source is Eligible or Pending Review. Links of excluded, taken-down or absent listings, and links a source no longer lists, are not checked. They are looked at again about once a day.
- When a link moves in or out of the published set (for example to Expired), the catalog is marked as changed and the next scheduled publication picks it up. No admin action is needed.
- Checks run in the background as **DownloadCheck** jobs (Jobs page). They pause when the disk is nearly full.
- Settings, **Download checks** group: **Download checks on**, **Checks per hour** (default 600), **Links per batch** (default 200), **Time limit per link** (default 20 seconds), **Links checked at once** (default 4). See section 5.

You cannot start a check for one link from this page.

---

## 3.4 When catalog changes are published

Every change on the Catalog page marks the catalog as changed. The scheduler then queues a publication by itself:

- With the default settings, about a minute after the first change (Settings, **Publication** group: **Quiet time before publishing**, default 60 seconds; **Longest wait before publishing**, default 600 seconds).
- A takedown queues one immediately.
- You can also publish at once with **Generate now** on the Publications page.

Pitfall: while publishing is paused after a rollback, corrections, merges, unmerges, splits, includes and restores are **not** published until someone presses **Resume automatic publishing…** on the Publications page. Exclusions and takedowns release the pause by themselves.

---

## 3.5 Common tasks

**Handle a takedown request (legal, malware)**

1. Open **Reports**, find the report, and note its number.
2. Click its **Target**. The Catalog page opens with **Moderate by ID** filled in.
3. Check the **Target type**. To remove the whole app, choose **Application** and its ID.
4. Choose **Action: Take down**, press **Review…**, enter a reason, press **Take down**.
5. Check that the message says "A publication was queued."
6. On **Publications**, wait for a new publication to become Current.
7. Back on **Reports**, press **Resolve…**, choose **Resolved**, describe what you did, and press **Resolve**.

**Hide a bad listing without urgency**

1. Open the application on **Catalog**.
2. Use **Moderate** on the variant row (one variant) or **Moderate…** (whole app).
3. Choose **Exclude**, enter a reason, apply.
4. It leaves the published files at the next scheduled publication.

**Bring back something you excluded or took down**

1. Open the application with **Application ID** and **Open** (search will not find it).
2. Use **Moderate** on the **same target** you used before (check the audit log if unsure).
3. Choose **Include** for an exclusion, **Restore** for a takedown.

**Fix a wrong category for good**

1. Open the application, press **Correct metadata…**.
2. Choose the right **Category**, enter a reason, press **Save corrections**.
3. The category is now "(locked)". Sources cannot change it until you tick **Unlock the category...**.

**Join two records of the same app**

1. Note the ID of the record that should stay (the target).
2. Open the other record, press **Merge into…**, enter the target ID and a reason, press **Merge**.
3. To undo, open the merged record and press **Unmerge…**.

**Separate an unrelated mod that shares a bundle ID**

1. Open the application, press **Split variants…**.
2. Tick the mod's variants, give the new application a clear name, enter a reason, press **Split**.
3. Use **Edit** on the moved variants if the **Modification** is wrong.

**Find dead download links**

1. Open **Download health**, set **State** to **Expired** (not published) or **Unavailable**.
2. Click the **Source** to see whether the whole source has a problem.
3. To hide one link's listing, copy its **link #**, then on **Catalog** use **Moderate by ID** with **Observation (download link ID)**.
