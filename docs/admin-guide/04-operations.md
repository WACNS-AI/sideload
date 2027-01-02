# 4. Operations: Publications, Jobs, Incidents, Backups, Proxies and tokens

This section covers the five pages that show how Sideload runs day to day:

| Page | Sidebar label | What it is for |
|---|---|---|
| Publications | **Publications** | The repository files that installers download: their history, files and hashes, building a new set, rolling back, and the rollback pin. |
| Jobs | **Jobs** | The background work queue: fetches, discovery, publication, link checks and more. Retry or cancel a job. |
| Incidents | **Incidents** | Problems found by the health checks. They open and close by themselves; you can also close one by hand. |
| Backups | **Backups** | Read-only history of database backups and restore tests. Restoring is done on the server, not here. |
| Proxies and tokens | **Proxies and tokens** | GitHub tokens, and outbound proxies that source fetches of chosen hosts take turns with. |
| Telegram | **Telegram** | The Telegram account, where files are kept, and the channels that are read as sources. |

## Who can see and use these pages

All six pages are visible to every admin role. The buttons that change something are shown only to roles that may use them. The server checks the same rules again, so a hidden button cannot be bypassed.

| Action | Owner | Operator | Moderator | Auditor | API key scope needed |
|---|---|---|---|---|---|
| Open the five pages, read every table, open **Files**, **Show error**, **Show evidence** | Yes | Yes | Yes | Yes | any admin scope (`admin.read`, `admin.operate`, `admin.moderate` or `admin.publish`) |
| **Generate now**, **Roll back…**, **Resume automatic publishing…** | Yes | Yes | No | No | `admin.publish` |
| **Retry…** and **Cancel…** a job | Yes | Yes | No | No | `admin.operate` |
| **Resolve…** an incident | Yes | Yes | No | No | `admin.operate` |
| **Add token**, **Check…**, **Add proxies**, **Check all**, **Remove not working**, **Stop**, **Remove all**, **Remove…** on **Proxies and tokens** | Yes | No | No | No | none |
| Anything on **Backups** | There are no actions on this page for any role. | | | | |

An API key's scope grants exactly one capability. A key with only `admin.publish` can generate and roll back publications, but it cannot retry jobs or resolve incidents; a key with only `admin.operate` cannot generate or roll back. Tick each scope the key needs.

## How the action dialogs work

Every action on these pages opens a dialog before anything happens.

- The dialog says what will happen. Dangerous actions (**Roll back**, **Cancel job**) have a red confirm button.
- Every dialog has a required **Reason** field. Help text: "Recorded in the audit log. At least 3 characters." The limit is 1000 characters.
- **Cancel** or the close button (X) closes the dialog and changes nothing.
- If the server refuses, the dialog stays open and shows the error in a red box (for example "Conflict" with the server's explanation). Nothing was changed.
- On success the dialog closes, a short message appears at the top of the page, and the table reloads.
- Every successful action writes one entry to the **Audit log** with your name, the reason, and the state before and after. The audit action names are listed with each action below.

None of these pages refresh by themselves. Press **Reload** to see new data.

---

## Publications

### What it is for

A *publication* is one complete set of repository files (for example `repo.json`, `repo.full.json`, `repo.sidestore.json`, `repo.esign.json`, `sources.json`) built from one *catalog revision*. Each set lives in its own folder on the server, called a *generation*. Exactly one generation is live at a time; installers get its files. A publication never changes after it is built.

The page lead says: "Each publication is an immutable set of repository files built from one catalog revision."

### How automatic publishing works

You do not need to press anything for normal publishing.

1. Any change to the catalog (a fetch that found new versions, a moderation action, a source status change) marks the catalog as *changed* and raises the catalog revision.
2. The scheduler looks every 30 seconds. Once the catalog has stayed unchanged for the **Quiet time before publishing** (default 60 seconds), or has waited the **Longest wait before publishing** (default 600 seconds) while changes keep coming, it queues a Publish job. Both settings are in **Settings**, group **Publication** (see `05-settings.md`).
3. A worker builds every file from one consistent snapshot of the catalog, checks each file, and only then switches the live pointer to the new generation. If anything fails before the switch, the previous generation stays live and the new publication is recorded as **Failed**.
4. After a successful switch, old generations beyond **Generations kept for rollback** (default 10) are deleted from disk. Their rows stay in the history table.

Publishing is held (nothing new goes live) while a rollback *pin* is set; see "The rollback pin" below. If the storage disk is 95 % full or more, scheduled publications wait; publications that an admin asked for (**Generate now**, **Resume automatic publishing…**, a takedown) still run.

### Page layout

From top to bottom:

1. Header buttons: **Generate now** (Owner and Operator only) and **Reload**.
2. The pin banner (only while a rollback pin is set).
3. The publication history table (the newest 50 publications, newest first, no paging).
4. The **Files** section (hidden until you press **Files** on a row).

If there are no publications the table area shows "No publications yet."

### Publication states

| State badge | Meaning |
|---|---|
| **Building** | The files are being written now. |
| **Validated** | All files were built and checked, and the switch is about to happen. Normally you see this only for a moment. |
| **Current** | This generation is live. Installers get these files. |
| **Superseded** | Was live earlier and was replaced by a newer publication or by a rollback. |
| **Failed** | Building or checking failed. Nothing changed for installers; the previous generation stayed live. |
| **Rolled Back** | Defined in the system, but the current version does not set it. A generation you roll back *from* becomes **Superseded**, so use the **Audit log** (action `publication.rollback`) to see which rows were involved in a rollback. |

The pinned publication also shows a yellow **Pinned** badge next to its state.

### History table columns

| Column | What it shows |
|---|---|
| **Publication** | `#` and the publication number; under it, the generation name (the folder name, built from the time and the catalog revision, for example `20261218T033000-r1234-…`). |
| **State** | The state badge (table above), plus **Pinned** on the pinned row. |
| **Catalog revision** | The catalog revision the files were built from. Higher means newer catalog content. |
| **Entries** | Number of app listings in the catalog snapshot. A single file can hold fewer (see Files). Failed publications show 0. |
| **Total size** | Combined size of all files in the publication. |
| **Created** | When building started (your local time; hover to see UTC). |
| **Completed** | When building finished, or failed. |
| **Manifest SHA-256** | A fingerprint of the whole set: a hash over every file path and file hash. Two publications with the same value have byte-identical files. Failed publications have none (shown as a dash). |
| **Actions** | **Files** on every row; **Roll back…** on some rows (see below). |

There is no compare view. To compare two publications, open **Files** for each and compare the **SHA-256** of the same path: equal hashes mean the file did not change.

### Files

Press **Files** on a row. The section "Files of publication #N (generation)" opens under the table and receives focus. Pressing **Files** on another row replaces it. There is no close button; **Reload** does not refresh it.

| Column | What it shows |
|---|---|
| **Path** | The file name as served on the public site, for example `repo.json` or `sources.json`. |
| **Format** | Which writer produced the file, for example `altstore`, `altstore-full`, `sidestore`, `esign`, or `sources` for `sources.json`. |
| **Filter** | Which edition filter was applied: `all`, or `lite` / `mini` for the smaller editions. |
| **Entries** | Listings written into this file. It can be lower than the publication's **Entries**, because a writer may leave out listings it cannot represent (for example duplicate bundle IDs). |
| **Size** | Human-readable size, with the exact byte count under it. |
| **SHA-256** | Hash of the file exactly as it was published. |

The list comes from the database. For a generation that was already deleted from disk (older than **Generations kept for rollback**), the files are still listed but no longer exist. A failed publication shows "This publication has no files." The `manifest.json` file that each generation also contains is not listed.

### Generate now

Shown to Owner and Operator only.

**Dialog:** title **Generate a publication**. Text: "A publication job is queued. It builds every repository file from the current catalog revision, validates them, and switches over only if all of them pass." Field: **Reason**. Button: **Queue publication**.

**What it changes:**

- If a rollback pin is set, it is **removed first**. The dialog does not mention this. Generate now is the runbook's "fix forward, then generate" step.
- The catalog is marked as changed and its revision goes up by one, so a new generation is built even if nothing changed since the last one.
- One Publish job is queued to run at once, with the highest priority. If a Publish job is already waiting, it is moved forward. If one is running right now, no second job is added; the catalog stays marked as changed, so the scheduler publishes again after the running one finishes. A Publish job that was **Cancelled** or **Dead** is brought back.
- Audit entry: `publication.generate` (target type Publication; it records whether a pin was removed).

Message: "Publication queued. Reload in a moment to see it." The new row appears only once a worker starts the job; press **Reload**.

**Undo:** there is no direct undo. If the new generation is bad, roll back to the previous one (this pins it).

### Roll back…

Shown to Owner and Operator only, on rows whose state is **Superseded**, **Validated** or **Rolled Back**. It is never shown on the **Current**, **Building** or **Failed** rows.

**Dialog:** title **Roll back to publication #N**.
- "Publication #N (generation G, catalog revision R) becomes the current publication and is pinned."
- "Every repository file switches to that generation. While it is pinned, automatic publishing is paused: listings added or changed since then stay out of the exports until someone resumes automatic publishing on this page. Emergency takedowns still apply: the server re-checks the rollback against them."
- Field: **Reason**. Button: **Roll back** (red).

**What it changes:**

- The live pointer switches to that generation at once. Installers get the old files on their next request.
- That row becomes **Current**; the publication that was current becomes **Superseded**.
- A rollback pin is set on it, recording when and by whom. Automatic publishing is held (see "The rollback pin").
- The catalog is not changed. Listings added or changed since that generation was built are simply not published while the pin holds.
- Audit entry: `publication.rollback` (records which publication was current before and after).

Message: "Rolled back to publication #N. It is pinned until automatic publishing is resumed." (yellow).

**The server refuses the rollback (error in the dialog, nothing changes) when:**

| Situation | What you see |
|---|---|
| The row is **Validated**. The button is shown, but only a generation that was live before can be restored. | "Publication N is Validated; only a previously current generation can be restored." |
| The generation was deleted from disk (older than **Generations kept for rollback**). | "Generation G has been pruned." |
| A takedown or exclusion was recorded after that generation was built (and not reversed), or a source in that generation is now disabled, retired, quarantined, blocked, deleted, or no longer has Permitted rights. An emergency takedown always wins over a rollback. | "Publication N cannot be restored: … An emergency takedown overrides rollback eligibility; restore a newer generation or fix forward." |
| A publication is being built right now (the server waits up to 15 seconds). | "A publication is being generated; retry the rollback when it has finished." |

**Undo:** roll back again to the generation that was current before (it is now **Superseded**; this pins that one instead), or resume automatic publishing, which publishes the current catalog.

### The rollback pin and Resume automatic publishing…

While a pin is set, a yellow banner appears above the table:

- "Publication #N (generation G) is pinned by a rollback."
- "Pinned <date> by <user>."
- "Automatic publishing is paused, so catalog changes made since then are not published. A takedown, exclusion or source revocation recorded later releases the pin by itself. Resume automatic publishing once the problem that made you roll back is fixed."
- For Owner and Operator: the button **Resume automatic publishing…**. Other roles see "An owner or operator can resume automatic publishing."

When no pin is set, there is no banner and no resume button.

**While the pin holds:**

- The scheduler does not queue publications for catalog changes. A Publish job that runs anyway (for example after a **Retry…** on the Jobs page) finds the pin and publishes nothing.
- If catalog changes wait for longer than **Publication overdue after (hours)** (default 2 hours), a `publication_stale` incident (Major) opens. This is expected during a long pin; it closes by itself after publishing resumes.

**The pin ends in one of these ways:**

| How | Audited? | Publishes the current catalog? |
|---|---|---|
| **Resume automatic publishing…** on this page | Yes, `publication.unpin` | Yes, a publication is queued at once. |
| **Generate now** | Yes, `publication.generate` | Yes, a publication is queued at once. |
| Automatically, within about 30 seconds, when a takedown or exclusion is recorded after the pinned generation was built, or a source in it stops being publishable | No (server log only) | Yes, at once, so the taken-down entry leaves the exports. |
| Automatically, when the pinned generation is missing on disk | No (server log only) | Yes, at once. |
| Automatically, when the pinned publication is no longer the current one | No (server log only) | No, publishing simply returns to normal. |

**Resume automatic publishing… dialog:** title **Resume automatic publishing**. "Publication #N is no longer pinned." and "The scheduler publishes the current catalog again as usual; the next publication replaces generation G with the catalog as it is now. Fix whatever made you roll back first." Field: **Reason**. Button: **Resume publishing**.

**What it changes:** the pin is removed, the catalog is marked as changed, and a Publish job is queued to run at once (same queueing rules as Generate now). Audit entry: `publication.unpin` (records who pinned it and when). Message: "Automatic publishing resumed." After the reload, a blue note says once: "Automatic publishing was resumed. Publication #N stays current until the next scheduled publication replaces it." In fact the replacing publication was already queued and usually goes live within a minute or two.

If someone else ended the pin first, the dialog shows "Publication is not pinned." and nothing changes.

**Undo:** roll back again, if the generation still exists and nothing was taken down since.

The pin is stored as the system setting `Publication:PinnedGeneration`. Do not edit or delete it by hand. Use the buttons on this page, so the change is audited and the catalog is republished correctly.

### Reload

Loads the history and the pin state again. It does not refresh an open **Files** section.

### Pitfalls

- **Generate now ends a rollback pin.** If you rolled back on purpose, do not press it until the cause is fixed.
- **Roll back… on a Validated row always fails.** Choose a **Superseded** row.
- **Old rows can still show Roll back….** Only the newest **Generations kept for rollback** generations (default 10) still exist on disk. Older ones fail with "has been pruned".
- **A rollback cannot bring back taken-down content.** Takedowns, exclusions and source revocations recorded after a generation was built make it ineligible. They also end an existing pin.
- **A pin holds back all good changes too.** New apps, new versions and corrections are not published until the pin ends.

### Common tasks

**Publish now instead of waiting**
1. Open **Publications**.
2. Press **Generate now**, enter a reason, press **Queue publication**.
3. Wait a minute, press **Reload**. The new row should reach **Current**. If it shows **Failed**, check the Publish job on **Jobs** (filter Type: Publish) and its **Last error**.

**A published file is wrong or broken (bad export)**
1. Open **Publications** and find the last good **Superseded** row (use **Files** and the hashes, and the **Created** time).
2. Press **Roll back…** on it, enter a reason, press **Roll back**. Installers get the old files at once, and publishing is paused.
3. Find and fix the cause (a bad source, a moderation mistake).
4. Press **Resume automatic publishing…** (or **Generate now**) with a reason. A new publication of the fixed catalog is queued.
5. Press **Reload** until the new row is **Current**.
The full procedure is in `../runbooks.md`, section "Bad export (wrong or broken repository file)".

**Check whether a file changed between two publications**
1. Press **Files** on the older row and note the **SHA-256** of the path you care about.
2. Press **Files** on the newer row and compare. Same hash means the file is identical.

---

## Jobs

### What it is for

All background work runs as *jobs* in one queue stored in the database. Workers inside the app pick up due jobs, run them, and record the result. The page lead says: "Background work: fetches, discovery, publication, link checks and more."

Use this page to see whether work is flowing, to read why a job failed, and to retry or cancel a job.

### Job types

The **Type** filter shows these labels:

| Type | What it does | Entity shown |
|---|---|---|
| **Fetch Source** | Downloads one source's feed and updates the catalog. A fetch that fails is recorded on the source (with its own backoff); the job itself still succeeds. | the source ID |
| **Discovery** | Reads links to other sources from a source's last download, or checks one discovery candidate. Skipped while the disk is 85 % full or more. | a source or candidate ID |
| **Publish** | Builds a publication (see Publications). | none |
| **Mirror Publish** | Listed in the filter, but no worker in this version runs this type. | |
| **Download Check** | Checks a batch of download links. | |
| **Retention** | Daily clean-up of old data. One new row each day (UTC). | |
| **Notification Delivery** | Sends queued Telegram and Discord messages. | |
| **Quality Score** | Recomputes source quality scores. One new row each hour (UTC). | |

**One row is not one run.** Most recurring work reuses its row. There is one Publish row for all publications and one Fetch Source row per source; after each success the same row is queued again, and the **Attempts** count starts again at 0. Retention and Quality Score are the exception: they get a new row each day or hour.

### Job states

| State badge | Meaning | Who sets it |
|---|---|---|
| **Pending** | Waiting for its **Due** time, or due and waiting for a free worker. A Pending job with a **Last error** is waiting to try again after a failed attempt. | the scheduler, an admin action, a failed attempt with attempts left, an expired lease |
| **Leased** | A worker is running it now. The **Lease** column shows which worker and until when. | a worker |
| **Succeeded** | Finished without error. | a worker |
| **Failed** | Defined in the system and offered in the filter, but the current version does not put jobs in this state. A failed attempt goes back to **Pending** or to **Dead**. | nothing |
| **Cancelled** | Stopped by an admin. It does not run again until someone retries it (see "What the scheduler does with cancelled and dead jobs"). | an admin |
| **Dead** | Out of attempts, or failed in a way that cannot be retried. It does not run again until someone retries it. | a worker or the scheduler |

**Attempts and retries:**

- An attempt is counted when a worker picks the job up.
- Most jobs get 5 attempts; Publish jobs get 3.
- After an unexpected error the job waits 2, 4, 8, … minutes (at most 60) before the next attempt. A failed Publish waits 2 minutes × the attempt number (at most 30).
- When the last attempt fails, the job becomes **Dead**.

**Leases:** a running job holds a lease for **Job lease** seconds (default 300, **Settings**, group **Worker**), and the worker renews it while the job runs. If a worker stops without finishing (for example a crash), the scheduler finds the expired lease within about 30 seconds. It puts the job back to **Pending** with **Last error** "lease expired", or to **Dead** if it has no attempts left. On a normal app shutdown, running jobs are released back to **Pending** and the attempt is not counted.

**Disk full:** while the storage disk is 95 % full or more, **Fetch Source** and **Publish** jobs stay **Pending** and are not picked up. Their attempts are not used up. They run again as soon as usage drops. Publications an admin asked for (Generate now, Resume, a takedown) still run.

### Filters

| Control | What it does |
|---|---|
| **State** | **Any state**, **Pending**, **Leased**, **Succeeded**, **Failed**, **Cancelled**, **Dead**. The list reloads as soon as you change it. |
| **Type** | **Any type** or one of the types above. The list reloads as soon as you change it. |
| **Apply** | Reloads from page 1 with the current filters. Not normally needed, because the filters already apply on change. |
| **Clear** | Sets both filters back to **Any state** / **Any type** and reloads. |

The page can be opened with filters already set from a link, for example `jobs.html?state=Dead`. **Clear** goes back to "Any", not to the link's values.

### Table columns

The list shows 50 jobs per page, highest job number (newest row) first. Because recurring jobs reuse old rows, a job that ran a minute ago can sit on a later page. Filter by **Type** to find it.

| Column | What it shows |
|---|---|
| **Job** | The job type; under it `#` job number and, when there is one, `entity #N` (see the table of types). |
| **State** | The state badge. |
| **Priority** | Lower numbers run first. For example, publications an admin asked for use 0, scheduled publications 10, scheduled source fetches 100. |
| **Due** | The earliest time the job may run. |
| **Attempts** | "n of m": attempts used of the maximum. |
| **Lease** | For a running job: the worker's name and "until <time>". Empty otherwise. |
| **Last error** | **Show error** opens the error text of the last failed attempt. |
| **Updated** | When the row last changed. |
| **Actions** | **Retry…** and/or **Cancel…** (Owner and Operator only). |

Pager: **Previous**, "Page N", **Next**. **Reload** reloads the page you are on, with the same filters. Use **Apply** or **Clear** to go back to page 1.

If nothing matches: "No jobs match these filters."

### Retry…

Shown on jobs in state **Failed**, **Dead** or **Cancelled**.

**Dialog:** title **Retry job #N**. "The <type> job is queued again to run as soon as a worker is free." Field: **Reason**. Button: **Retry**.

**What it changes:** the job becomes **Pending**, due now, with **Attempts** back to 0 and **Last error** cleared. The maximum number of attempts is unchanged. Audit entry: `job.retry` (records the state and attempts before and after, the type and the entity). Message: "Job #N queued for retry."

If a worker picked the job up in the meantime, the server refuses: "The job is running (leased); wait for it to finish or for its lease to expire."

**Undo:** **Cancel…** the job while it is still **Pending**.

Retrying a **Publish** job while a rollback pin is set runs the job, but it publishes nothing (see Publications).

### Cancel…

Shown on jobs in state **Pending**, **Leased** or **Failed**.

**Dialog:** title **Cancel job #N**. "The <type> job is cancelled and will not run again unless someone retries it." For a Leased job it adds "It is currently leased by <worker>." Field: **Reason**. Button: **Cancel job** (red).

**What it changes:** the job becomes **Cancelled** and its lease is cleared. Audit entry: `job.cancel`. Message: "Job #N cancelled."

**A running job cannot be cancelled.** The button is shown on **Leased** jobs, but the server always refuses: "The job is running (leased) and cannot be cancelled." In practice **Cancel…** works on **Pending** jobs. It also refuses jobs that are already **Cancelled** or **Succeeded**.

**Undo:** **Retry…** (shown on Cancelled jobs).

### What the scheduler does with cancelled and dead jobs

The scheduler runs every 30 seconds. It queues fetches for sources that are due and a Publish job when the catalog has changed. It also starts the periodic jobs (discovery, download checks, retention, quality scores, notifications).

When it queues recurring work, it only brings back a row that **Succeeded**. It never revives a **Cancelled**, **Dead** or **Failed** row. So:

| You cancel, or the job dies | Effect | How it comes back |
|---|---|---|
| A source's **Fetch Source** job | That source is **no longer polled at all**. The scheduler skips sources whose fetch job is Cancelled or Dead. | **Retry…** the job, or **Refresh now** for the source on the **Sources** page. |
| The **Publish** job | **All automatic publishing stops.** Catalog changes pile up. After **Publication overdue after (hours)** a `publication_stale` incident opens. | **Retry…** the job, or **Generate now** / **Resume automatic publishing…** on **Publications**, or a takedown (it queues a publication). |
| Any other job | That piece of work is not done again until retried or queued again on request. | **Retry…** |

No incident opens for cancelled jobs. Only **Dead** jobs raise the `dead_jobs` incident.

### Clean-up of old job rows

The daily **Retention** job deletes **Succeeded** and **Cancelled** job rows older than **Finished jobs (days)** (default 7, **Settings**, group **Retention**). Two kinds of rows are kept so that a deliberate cancel is not undone silently: the cancelled **Publish** job, and the cancelled fetch job of a source that still exists. **Dead** jobs are never deleted automatically; they stay until someone retries them.

### Pitfalls

- **Cancelling is a lasting pause, not a skip.** Cancelling a Publish or Fetch Source job stops that work until someone acts.
- **Cancel… on a Leased job always fails.** Wait for the job to finish, or for its lease to expire.
- **Failed never matches.** To find jobs waiting to try again, filter **Pending** and look for a **Last error**.
- **Dead jobs keep the `dead_jobs` incident open.** The page does not offer Cancel on Dead jobs. Retry them; if they die again, read **Last error** and fix the cause first.
- **A failed source fetch is not a failed job.** Source fetch problems show on the **Sources** page and as `source_failing` incidents, not here.

### Common tasks

**Find out why something failed**
1. Open **Jobs**. Set **State** to **Dead** (or **Pending** for jobs that are still retrying).
2. Optionally set **Type**.
3. Press **Show error** in the **Last error** column.

**Restart a dead job after fixing the cause**
1. Filter **State: Dead**.
2. Press **Retry…** on the job, enter what you fixed as the reason, press **Retry**.
3. Press **Reload** later. The job should be **Succeeded** (or back to **Pending** for recurring work).

**Stop a job that is waiting to run**
1. Find the **Pending** job.
2. Press **Cancel…**, enter a reason, press **Cancel job**.
3. Remember it stays stopped. For a fetch or Publish job, see "What the scheduler does with cancelled and dead jobs".

**Publishing has stopped and Publications shows no pin**
1. On **Jobs**, set **Type: Publish**.
2. If the Publish job is **Cancelled** or **Dead**, read **Last error**, then press **Retry…** (or press **Generate now** on **Publications**).
3. If it is **Pending** with a future **Due** and a **Last error**, it is waiting to try again; read the error.

---

## Incidents

### What it is for

The health checks run every **Health check interval** (default 60 seconds, **Settings**, group **Health and alerts**). They look for known problems and open an *incident* for each one. Incidents close by themselves when the problem goes away. Opening, becoming more severe and closing can send a message to your notification channels (see `06-people-and-alerts.md`).

The page lead says: "Problems detected by the operations checks."

### Incident kinds

The kind is shown as a code under the title.

| Kind | Severity | Opens when | Title example |
|---|---|---|---|
| `source_failing` | Warning | One approved source failed **Source failures before an incident** fetches in a row (default 6). Only sources that are polled (Active, Degraded, Offline, Validating) count. | "Source #12 failed 6 consecutive fetches" |
| `source_failing` (aggregate) | Major | More than 5 failing sources started failing within 12 hours of each other. They are reported as one incident instead of one each, because a shared cause (DNS, the network) is likely. | "40 sources failing at once (likely a shared cause such as DNS or the network)" |
| `publication_stale` | Major | The catalog has had unpublished changes for longer than **Publication overdue after (hours)** (default 2) and no publication succeeded in that time. | "No successful publication for 3.5 h while catalog changes are waiting" |
| `disk_usage` | Warning at 75 %, Major at 85 %, Critical at 95 % | The storage disk is at least 75 % full. At 85 % discovery and download checks pause. At 95 % source fetching and scheduled publication also pause; takedowns still publish. | "Storage disk 87.0% used; discovery and download checks paused" |
| `dead_jobs` | Warning | At least one job is **Dead**. | "3 background job(s) failed permanently" |
| `backup_stale` | Major | The last successful backup is older than **Backup overdue after (hours)** (default 36), or no successful backup was ever recorded. | "Last successful backup is 2.1 days old" / "No successful backup recorded" |
| `telegram_rest` | Major | Telegram asked for a wait several times in a short time, so reading and copying Telegram channels rests. It closes when the rest is over. | "Telegram asked for several waits, so reading and copying rests until 2026-12-31 18:00 UTC" |
| `database_unavailable` | Critical | The database could not be reached. Messages are sent directly during the outage. The incident is written afterwards, already **Resolved**. | "Database unreachable for 4.5 minutes" |

**Aggregation details.** "Started failing" means the first failed fetch after the source's last success. Sources that have been failing for longer, or whose start is unknown, keep their own incidents. While the aggregate incident is open, a source that starts failing much later gets its own incident (and its own message). A source whose own incident was already open keeps it. The evidence of the aggregate lists the source IDs (up to 200). The limits of 5 sources and 12 hours are set in the server configuration; they are not on the Settings page.

### How incidents open, update and close

- **Opening:** a problem must be seen in **Checks before an incident opens** checks in a row (default 2) before its incident opens. With the default interval that is about 2 minutes. Opening sends an "incident opened" message.
- **While open:** each check updates **Last seen**, the title and the evidence. If the severity goes up (for example disk from Warning to Major), it changes in place and an "incident opened" message is sent again with the new severity. A lower severity is updated without a message.
- **Closing by itself:** after **Checks before an incident resolves** clean checks in a row (default 3), the incident becomes **Resolved** and an "incident resolved" message is sent.
- If a check cannot run (for example the disk cannot be measured), its incidents are left as they are. A failed check never closes anything.
- There is at most one open incident per problem. A problem that comes back after its incident closed gets a new incident with a new number.

### Filter and table

| Control | What it does |
|---|---|
| **State** | **Any state**, **Open**, **Resolved**. Opens on **Open**. The list reloads as soon as you change it. |
| **Clear** | Sets the filter to **Any state** (not back to Open) and reloads. |
| **Reload** | Loads the list again with the current filter. |

The list shows up to 200 incidents: open ones first, then newest opened first. No paging. If nothing matches: "No incidents match this filter."

| Column | What it shows |
|---|---|
| **Incident** | The title; under it `#` incident number and the kind code. Source incidents name the source by ID only. |
| **Severity** | **Warning**, **Major** or **Critical**. |
| **State** | **Open** or **Resolved**. |
| **Opened** | When the incident opened. |
| **Last seen** | The last check that still saw the problem. |
| **Resolved** | When it was closed (by itself or by hand). |
| **Evidence** | **Show evidence** opens the technical details as JSON (for example the source ID and failure count, disk sizes, dead jobs per type, the last backup time). |
| **Actions** | **Resolve…** on open incidents, for Owner and Operator. |

### Resolve…

**Dialog:** title **Resolve incident #N**. "\"<title>\" is marked resolved." Field: **Reason**. Button: **Resolve**.

**What it changes:** the incident becomes **Resolved** with the current time. Audit entry: `incident.resolve`. Message: "Incident #N resolved."

**What it does not do:**

- It does **not** fix the cause.
- It does **not** send an "incident resolved" message. Only closing by itself does.
- If the problem still exists, the health checks open a **new** incident about 2 minutes later (after **Checks before an incident opens** checks), and an "incident opened" message is sent again.

If the incident closed by itself just before you pressed **Resolve**, the server answers "Incident N is already resolved."

**Undo:** none. There is no reopen button. If the problem is still there, a new incident appears by itself.

Usually you do not need **Resolve…**. Fix the cause and let the incident close itself. Use **Resolve…** for an incident whose cause you know is gone, when you do not want to wait for the clean checks.

### Pitfalls

- **Resolving by hand while the problem remains causes a repeat alert.** This is the most common source of duplicate messages.
- **`dead_jobs` stays until the Dead jobs are gone.** Retry them on **Jobs**.
- **`publication_stale` during a deliberate rollback pin is expected.** It closes after you resume publishing.
- **The default filter hides closed incidents.** Choose **Resolved** or **Any state** to see history, for example a `database_unavailable` record.

### Common tasks

**Deal with a source_failing incident**
1. Note the source number in the title (`Source #N`), or the IDs in **Show evidence** for an aggregate.
2. Open **Sources**, find the source, and look at its last error.
3. Fix or disable the source. The incident closes by itself after 3 clean checks once the source succeeds, or once it is no longer polled.

**Clear a dead_jobs incident**
1. Open **Jobs** with **State: Dead**.
2. Read **Last error**, fix the cause, press **Retry…** on each job.
3. The incident closes by itself about 3 minutes after no Dead jobs remain.

**Disk usage incident**
Follow `../runbooks.md`, section "Disk pressure". The incident closes by itself when usage drops below 75 %.

---

## Backups

### What it is for

A read-only list of database backups and the results of restore tests. The page lead says: "Database backup history and restore tests."

The rows are written by scripts on the server, not by the app:

- **The backup script** runs every day at 03:30 UTC, and before every database migration during a deploy. Each run adds one row, **Succeeded** or **Failed**. A backup normally also saves the encryption key ring next to the database dump (shown as `keys=yes` in **Note**). Without the key ring, two-factor sign-in data in a restored database cannot be read.
- **The restore test (drill)** runs monthly (on the 1st of the month), or by hand on the server. It loads a backup into a temporary, isolated database, checks it, and writes the result into **Restore tested** on that backup's row. It never changes the live data otherwise.

Old backup files are deleted on the server by the backup script's own retention: the newest daily backup of each of the last 7 days, the newest of each of the last 4 weeks, and the newest 10 pre-deploy backups plus every one younger than 48 hours. The rows on this page stay.

### Who can see and use it

Every admin role sees the same list. There are no buttons except **Reload**, for any role, Owner included.

### The info box

**Restoring a backup**: "Restore is a manual, operator-run procedure and cannot be started from this page. See docs/runbooks.md."

Restoring is deliberately not possible from the web interface. The steps are in [`../runbooks.md`](../runbooks.md#database-failure--restore), section "Database failure / restore". They are run on the server by someone with server access. Run a restore drill on the chosen file first; the runbook shows how.

### Table columns

The list shows the 100 newest backups, newest first. No paging. If there are none: "No backups recorded yet."

| Column | What it shows |
|---|---|
| **Backup** | `#` and the row number. |
| **Started** / **Finished** | When the backup run started and ended. |
| **State** | **Succeeded** or **Failed**. |
| **Size** | Size of the dump file as stored. |
| **SHA-256** | Hash of the dump file. The server keeps the same hash in a `.sha256` file next to the dump, and the restore steps check it. |
| **Restore tested** | The date of the restore test and a **Passed** or **Failed** badge, or a dash when this backup was never tested. The monthly drill tests the newest backup, so most rows show a dash. |
| **Note** | For a successful backup: `encrypted=yes|no, offsite=off|uploaded|failed, keys=yes|none`, plus `kind=predeploy` for a backup taken before a deploy. For a failed backup: the short reason, for example `low disk`, `dump failed`, `verify failed`, `keys failed`, `keys verify failed`. |

The dump file name is not shown. On the server, match a row to its file by the **Started** time: files are named `sideload-YYYYMMDD-HHMMSS…` in UTC.

### Related incident

If no backup has succeeded for **Backup overdue after (hours)** (default 36), a `backup_stale` incident (Major) opens. In production it also opens when no backup was ever recorded. It closes by itself after the next successful backup.

### Pitfalls

- **`offsite=failed` in Note means the off-site copy did not happen.** The local backup is still usable.
- **`keys=none` means the key ring was not saved with this backup.** A restore from it would lock out every user with two-factor sign-in. See `../runbooks.md`, section "Lost authenticator or lost key ring".
- **A row only records that a backup was made.** Only a **Passed** restore test proves that it can be loaded.

### Common tasks

**Check that backups are healthy**
1. Open **Backups**.
2. The newest row should be **Succeeded** and less than a day old.
3. Its **Note** should say `keys=yes`, and `offsite=uploaded` if off-site copies are set up.
4. The newest row with a **Restore tested** date should show **Passed** and be at most about a month old.

**Restore the database**
Not possible here. Follow `../runbooks.md`, section "Database failure / restore", on the server.

---

## Proxies and tokens

### GitHub tokens

GitHub's API answers 60 requests per hour from one address without a token, and 5,000 per hour with one. **For GitHub, a token is the recommended way**: one is enough, and no proxy is needed. The limit counts per GitHub account, so a second token of the same account does not raise it.

| Button (Owner only) | What it does |
|---|---|
| **Add token** | Asks for a name and the token, checks it with GitHub, and stores it encrypted. At most 10. Audit action `github-token.add`. |
| **Check…** | Checks it again, for example after you changed it on GitHub. If it fails it stays in the list but is not used. Audit action `github-token.check`. |
| **Remove…** | Removes it from Sideload. It stays valid on GitHub until you revoke it there. Audit action `github-token.remove`. |

To create one: GitHub › Settings › Developer settings › Personal access tokens › Fine-grained tokens. Choose **Public repositories** and add no permissions. A classic token works only without any scope. A token that can read private repositories is refused, because what Sideload fetches can become public.

The token is sent only to `api.github.com`, over the server's own connection, never through a proxy and never along a redirect to another host. Fetches there use the tokens first. If GitHub refuses one or its limit is used up, it rests and the fetch goes on with the server's own connection and the proxies.

### What the proxies are for

Some services limit how many requests one address may make. GitHub's API, for example, answers at most 60 requests per hour from one address without a sign-in, and Sideload's GitHub sources share that. With proxies stored here, fetches of the listed hosts take turns between the proxies and the server's own connection.

- Only hosts in the setting **Hosts that use proxies** (default `api.github.com`) are affected. Everything else, and every download-link check, stays direct.
- Without a stored proxy, every fetch uses the server's own connection.
- **Before you use this, check the terms of the service you fetch from.** Using several addresses to get past a rate limit can break them. Fetching less often (a source's own poll interval, section 2) has no such risk.

### How a connection is chosen

1. The connection with the fewest problems in a row goes first; equal ones take turns.
2. When the host answers "too many requests" or refuses (HTTP 403, 429 or 451), that connection rests for that host: until the time the host gives, otherwise 5 minutes, doubling up to 60.
3. When a proxy itself fails (no connection, refused login, no answer in 15 seconds), it rests for every host in the same way.
4. The next connection is tried at once, up to 3 per request.

If every connection is resting, the source is not contacted and its fetch history shows `exits_resting`; if every proxy tried failed, it shows `proxy_error`. Neither counts towards Degraded or Offline, and the source is read again once a connection is ready. The numbers above are settings (group **Proxies**, [section 5](05-settings.md)).

### Buttons (Owner only)

| Button | What it does |
|---|---|
| **Add proxies** | Opens a dialog for pasted proxies, a text or CSV file, and up to 10 https addresses of proxy lists. Each proxy is checked first and only working ones are added, until the list is full. Audit action `proxy.import`. |
| **Check all** | Checks every stored proxy and shows the result. Removes nothing. Audit action `proxy.check`. |
| **Remove not working** | Checks every stored proxy, then removes the ones that do not work. If you stop it part way, it removes nothing. Audit action `proxy.prune`. |
| **Remove all** | Removes every proxy. Audit action `proxy.clear`. |
| **Remove…** (one row) | Removes that proxy. Audit action `proxy.remove`. |
| **Stop** (while a run is going) | Ends the run. An import keeps the working proxies it had found. |

Adding, checking and removing not-working proxies run in the background, one at a time, and the page shows the progress by itself. A restart of Sideload ends a run.

A check asks the **Check address** (default `https://api.github.com/`) through the proxy. Any HTTP answer counts as working, also 403: the proxy did its job, and the message shows the code.

### Accepted formats

`host:port`, `host:port:user:password`, `user:password:host:port`, `user:password@host:port`, `host:port@user:password`, and any of them with `http://`, `https://`, `socks4://`, `socks4a://` or `socks5://` in front. Separate proxies with new lines, spaces, commas or semicolons. A CSV table with a header (host, port, username, password, type) also works. Lines starting with `#` are ignored. A line that cannot be read is reported by its number only, because it may hold a password.

### Logins

A proxy's user name and password are stored encrypted and never shown, logged or put in the audit log. Do not type them into the **Reason** box. If the page says **Login not readable**, the server's encryption keys were lost: remove the proxy and add it again.

The proxy's operator sees which host is contacted, but not the address or the content, because the connection is encrypted from Sideload to the source.

---

## Telegram

Telegram channels can be sources, public and private. Files uploaded to an approved channel are stored and served by Sideload, because a Telegram file has no web address of its own; posts that link to an `.ipa` elsewhere are listed by that link ([ADR 0016](../adr/0016-telegram-channels.md)).

### Set it up (Owner only)

1. **Account.** Use a separate Telegram account: the stored sign-in gives full access to it. At my.telegram.org create an application, then choose **Sign in** and enter its API ID, API hash and the phone number. Enter the code Telegram sends, and the password if the account has one. Audit action `telegram.sign-in`.
2. **Cloudflare (optional).** In Cloudflare create an R2 bucket (automatic location), connect a custom domain to it, and create an API token with **Object Read & Write** for that bucket only. Choose **Set up Cloudflare** and enter the values. Sideload stores, reads and deletes a test file before it saves them. Audit action `telegram.cloud`.

### Choose where files are kept (Owner only)

**Choose for all channels** sets it for every channel; **Storage** beside a channel sets it for that one. Both can be changed at any time, and download links stay the same.

| Choice | What happens |
|---|---|
| Telegram (default) | Files are in a private channel of the account, "Sideload storage". Sideload streams downloads, which uses the server's traffic. |
| Cloudflare | Files are in the bucket. Downloads do not touch the server. Above 10 GB Cloudflare charges for space. |
| Both | A copy in each. Downloads come from Cloudflare; Sideload streams the one in Telegram when Cloudflare's cannot be reached. |

The files move at the next look at the channels. An old copy is deleted only after the new one is there. Moving from Cloudflare back to Telegram needs the original post: a file whose post is gone stays in Cloudflare.

### Speed

Telegram limits how fast an account may read and copy, and does not say how fast that is. Settings, group Telegram, **Reading and copying speed** decides how long Sideload pauses between two steps: 100 posts, one file read or one file copied. The Telegram page shows the pause now and how often Telegram asked for a wait in the last 24 hours.

| Choice | What happens |
|---|---|
| Smart (default) | Starts with 3 seconds. Every 20 steps without trouble it gets a quarter faster, down to **Smart: smallest pause**. When Telegram asks to wait, the pause doubles, up to 2 minutes. Smart then stays a quarter slower than the speed that led to the wait, for 7 days and also after a restart. |
| Fixed | Always the seconds in **Fixed: pause**. |
| Rapid | No pause. Good for one small channel; with a large one Telegram is more likely to limit the account. |

When Telegram asks to wait, Sideload always does, at every speed, and then continues by itself where it stopped. The page says **Waiting** and until when. A wait of more than 20 seconds also stops downloads streamed from Telegram for that time.

Two more limits protect the account at every speed. The page shows how much of them is used:

- **A daily limit**: 5,000 reading steps and 300 copied files. A big channel is then spread over several days. The last tenth of the reading steps is kept for new posts. A new day starts at midnight UTC.
- **A rest**: after 3 waits within 30 minutes Sideload stops reading and copying for 6 hours, and an incident `telegram_rest` tells you ([incidents](#incidents)). Downloads go on. An owner can choose **Continue now** on the page. Audit action `telegram.resume`.

Every number here can be changed in Settings, and each limit can be turned off there.

### Add a channel

1. **Add channel**, with an address such as `https://t.me/name`. It waits for approval.
2. After a minute or two open its **Files**. Look at what it really offers. A channel with pirated apps must be set to **Quarantined** on the Sources page: it is then no longer read, and nothing of it is stored or public. Before approval Sideload reads the details of the newest 200 files only (setting **Files read before approval**), which spares the account; the others follow after it.
3. To approve it, open **Source**, set the rights to **Permitted** with the evidence, and the status to **Active**. You also approve that Sideload hosts these files. If the channel offers modified apps, state that in the source's settings (`{"modification": "Modified"}`).

### Add a private channel (Owner only)

The account Sideload uses must be a member. Approving the channel makes its files public on your site, so get its owner's permission first and note it in the rights evidence.

1. Choose **Join with a link** and paste the invitation link, or join in the Telegram app with the same account. The link is not stored. Audit action `telegram.join`.
2. Choose **Add private channel** and pick it from the list. From there it is like any other channel.

| Message | What to do |
|---|---|
| Its admins must accept the account first | Wait. Once they accept, the channel is in the list under **Add private channel**. |
| Telegram limits how often an account may join | Wait for the time shown. Reading channels and downloads go on. |
| The link has expired or is not valid | Ask the channel's owner for a new one. |
| Telegram asks for an extra check | Join in the Telegram app. |
| The account is not a member of this private channel | It left or was removed. Updates stop, and files already stored stay. Join again to go on. |

Groups and paid invitations are refused. Visitors see the channel's name and files, but not its description, its address or invitation links in its posts.

### What the file states mean

| State | Meaning |
|---|---|
| Waiting to be read | The bundle ID, version and icon have not been read yet. In a channel that waits for approval, files beyond the newest 200 stay here until you approve it. |
| Not readable | Not a usable app file, or it could not be read five times. |
| Linked | Hosted elsewhere; listed by its own address, not copied. |
| To be copied / Stored | The copy is waiting / is public. |
| Not copied | The source is not approved, newer versions replaced the file, or it was taken down. |
| Too large | Above the setting **Largest file**. |
| Cloudflare limit reached | Kept in Cloudflare only, and the setting **Most space in Cloudflare** is used up. |

### Good to know

- **Take down, do not exclude, when a file must go.** A takedown stops the link at once and deletes the copy within about a minute; an exclusion only hides the listing.
- A post that was edited or deleted is noticed within about an hour. In a channel with thousands of files it takes longer: each look checks up to 2,000 of them, and starts with that only after the whole channel has been read.
- An app stays when its original post is deleted. It goes when newer versions replace it, it is taken down, or the channel is put away.
- Leave the channel "Sideload storage" alone in the Telegram app: deleting a post there deletes the app's file.
- The limits are in Settings, group Telegram. **Most space in Cloudflare** also caps the bill.
- The bucket can be changed or removed only while no file is kept in it. To empty it, set every channel to Telegram and wait until **In Cloudflare** shows 0 files.
- If Telegram ends the sign-in, a **Problem** shows here. Then streamed downloads and updates stop until you sign in again; downloads from Cloudflare go on.
- The account's phone number is partly hidden, so the page can be shared in a screenshot. An owner can choose **Show**.
- Signing in with another account starts a new storage channel, and the files are copied again.
- Cloudflare may limit a site that streams many large files. Keep busy channels in Cloudflare.
