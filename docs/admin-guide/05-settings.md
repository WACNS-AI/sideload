# 5. Settings

The **Settings** page is where the owner tunes how Sideload behaves: limits on downloads, polling and health
thresholds, how and when the catalog is published, retention of old data, caching, the background worker and a few
security values. This section explains the page control by control, then lists every setting the page offers, then
lists the settings that are deliberately **not** on the page and live only in the server's environment.

In the menu the page is called **Settings** (address `/admin/settings.html`).

## 5.1 How settings work

Every setting on the page can get its value from one of three places. The badge next to the setting says which one is
in use:

| Badge on the page | Meaning |
|---|---|
| **Source: Default** | Nothing sets this value, so the built-in default is in use. |
| **Source: Configuration** | The configuration file or the server environment sets the value. It was not changed on this page. |
| **Source: Changed here** | An owner saved a value on this page. It is stored in the database and wins over configuration and the default until someone resets it. |

In the audit log and the admin API the same three sources are written `default`, `config` and `db`.

The order is: a value **Changed here** wins; if there is none, the **Configuration** value is used; if configuration
does not set it either, the **Default** is used.

> **Most settings show "Source: Configuration" on a fresh install.** The configuration file that ships with
> Sideload writes out almost every setting, with the same value as the built-in default. So "Source: Configuration"
> does not mean someone changed something; it means the value comes from that file. A few settings, such as
> *Repository icon URL* and *Repository website*, are not in that file and show "Source: Default".

**Values saved here live in the database.** They are stored in the `SystemSettings` table, together with a version
number, the time of the change and the user who made it. They survive restarts, upgrades and redeployments, and they
are included in database backups. Only the settings listed in [5.4](#54-reference-every-setting-on-the-page) can be
stored there; nothing else is read from that table as a setting.

### When a change takes effect

Each setting is marked one of two ways:

| Marking | Meaning |
|---|---|
| **Applies after restart** (yellow badge) | The value is stored when you save, but the running app keeps using the value it started with. The new value takes effect the next time Sideload starts. 66 of the 102 settings work this way. |
| No badge (live) | The value takes effect without a restart. **Download checks on**, **Checks per hour** and the settings of the groups **Proxies** (ten) and **Telegram** (24) are live. These two groups are picked up within about 15 seconds. The download-check scheduler reads them from the database at each pass, and a pass runs at most once a minute, so a change is picked up within about a minute. |

While at least one saved "after restart" value is not yet in use, the page shows a **Restart pending** badge on
those settings and a yellow banner at the top (see [5.2.5](#525-restart-banner-and-restart-sideload-now)).

### What a change does and does not do

- A save or reset writes the value to the database and one entry to the audit log. That is all. It does **not**
  queue a job, republish the catalog, end anyone's session or restart anything.
- Settings that change the published files (for example **Repository name**) show up in the files from the first
  publication after the restart. To get it out at once, restart, then use **Generate now** on the Publications page
  (see section 4).
- Every save and reset is audited with the value before and after, its source and its version. In the Audit log,
  filter **Action** by `settings.` to see them (`settings.update` and `settings.reset`; the target type is `Setting`
  and the target ID is the setting key). A restart is audited as `system.restart`.

## 5.2 The Settings page

### 5.2.1 Who can see and use it

| Who | What they can do |
|---|---|
| **Owner** | See every value, save, reset to default, and restart Sideload. |
| **Operator**, **Moderator**, **Auditor** | See every value, read-only. The page shows the note "Only owners can change settings or restart Sideload. You can view every value." In place of the input and buttons, each setting shows **Current value:**. |
| API keys | A key with any admin scope (`admin.read`, `admin.operate`, `admin.moderate`, `admin.publish` or `admin.settings`) can read the settings through the admin API. Only a key with `admin.settings` can save and reset them, except the five marked **Not by API key**: the two in the group Security, **Suspicious shrink threshold** and the two **Auto-accept a shrink after** settings. No API key can restart Sideload, so a setting marked **Applies after restart** that a key saves waits for the next restart. |

The server enforces these rules whatever the browser shows.

### 5.2.2 Page header and search

| Control | What it does |
|---|---|
| **Expand all** | Opens every group that is visible (groups hidden by the search stay hidden). |
| **Collapse all** | Closes every group. |
| **Reload** | Reads all settings from the server again and redraws the page. Groups you had open stay open. **Pitfall:** anything you typed but did not save is lost. |
| **Search settings** | Filters as you type. It matches the group name, the key, the label and the description (any part, upper or lower case). Groups without a match are hidden, groups with a match open, and each group's count shows "*n* of *m*". The line below says "*n* of *m* settings match." or "No settings match “…”." Clear the box to show everything again. |

### 5.2.3 Groups

Settings are shown in collapsible groups, in this order: **Limits**, **Polling**, **Health and alerts**,
**Publication**, **Discovery**, **Download checks**, **Retention**, **Notifications**, **Network**, **Proxies**, **Caching**,
**Worker**, **Security**. Click a group's name to open or close it. The number beside the name is how many settings
it holds. When the page first loads, only the first group (Limits) is open.

### 5.2.4 One setting

Each setting is a small card with these parts:

| Part | What it shows or does |
|---|---|
| Label (heading) | The setting's name, for example **Fetch time limit**. |
| Key (grey code text) | The internal name, for example `Ingestion:FetchDeadlineSeconds`. It is the same name used in the configuration file and in the audit log. |
| **Source: …** badge | Where the value comes from (see [5.1](#51-how-settings-work)). Hover over it for a short explanation. |
| **Applies after restart** badge | The value takes effect only after a restart. Settings without this badge are live. |
| **Restart pending** badge (red) | A value has been saved (or reset) since Sideload started and is not in use yet. It goes away after a restart. |
| Description | What the setting does, in one or two sentences. |
| Input (owners only) | The new value. The kind of input depends on the setting: a number box for numbers (whole numbers, or decimals for the three settings that allow them), an on/off switch for **Download checks on**, a text box for text and lists. Next to a number of seconds, a hint shows the same time in minutes, hours or days (for example "seconds = 10 min"). |
| **Save** (owners only) | Opens the Save dialog (see below). |
| **Reset to default** (owners only) | Shown only when the source is **Changed here**. Opens the Reset dialog (see below). |
| **Current value:** (other roles) | The value in use, read-only. A switch is shown as **On** or **Off**; an empty text as "(empty)". |
| **Default** | The built-in default. |
| **Allowed** | The range for numbers, for example "5 to 300 seconds". Not shown for text and on/off settings. |
| **Last changed** | When and by whom a value was saved on this page, or **Never changed here**. After a reset it goes back to "Never changed here" (the audit log keeps the history). |
| **Version** | Shown only while a value is saved here. It starts at 1 and goes up by one with every save. It is used to detect two people changing the same setting at once. |

#### Checks before the dialog opens

When you click **Save**, the page checks the value first and shows a red message under the input if something is
wrong. Nothing is sent until it is fixed. Examples:

- "Enter a whole number." / "Enter a number." / "Enter 5 or more." / "Enter 300 or less."
- "This is already the current value." (you did not change anything)
- "Use at most 4000 characters."

The server checks the value again when you save (see the *Allowed values* column in [5.4](#54-reference-every-setting-on-the-page)).

#### The Save dialog

Title: **Save** *label*. It says what will change ("Change `key` from *old* to *new*.") and when it applies: either
"This setting applies after a restart: the value is stored now and takes effect when Sideload restarts." or "The new
value takes effect without a restart."

| Field or button | What it does |
|---|---|
| **Reason** | Required, 3 to 1000 characters. Stored in the audit log with the change. |
| **Save** | Stores the value. On success the dialog closes, the card shows the new value with **Source: Changed here**, and a message "Saved *label*." appears at the top. |
| **Cancel** / the close button | Closes the dialog. Nothing is saved. |

Errors the server can return in the dialog:

- **A value outside the range or in the wrong form**, for example "Fetch time limit: Enter a value from 5 to 300."
  Text settings also refuse line breaks and control characters, and text longer than that setting's limit.
- **A rule between two settings is broken.** Three pairs of settings must stay in order:

  | Lower setting | Upper setting | Rule |
  |---|---|---|
  | Largest download per fetch (bytes) | Largest decompressed document (bytes) | lower must be **at most** upper |
  | Degraded after failures | Offline after failures | lower must be **less than** upper |
  | Quiet time before publishing | Longest wait before publishing | lower must be **at most** upper |

  The message names both settings, for example "Degraded after failures must be less than Offline after failures (6)."
  To move both, save them in the order that keeps the rule true at every step (for example raise the upper one first).
- **Someone else saved first (a version conflict).** If another owner changed the same setting after you opened the
  page, the dialog stays open and shows "Someone changed this setting while you were looking at it.", the newer value
  and who changed it. The card behind the dialog is updated too. Click **Save** again to replace their value with
  yours, or **Cancel** to keep theirs.

#### The Reset dialog

Title: **Reset** *label*. It says "The value saved here for `key` is removed." and that the setting goes back to the
value from configuration, or to the default if configuration does not set it. For an "after restart" setting it adds
that the running app keeps the current value until the restart. It also shows the default.

| Field or button | What it does |
|---|---|
| **Reason** | Required, 3 to 1000 characters. Stored in the audit log. |
| **Reset to default** | Deletes the value saved on this page. The card then shows **Source: Configuration** or **Source: Default**, and a message "Reset *label* to its default." appears. |
| **Cancel** | Closes the dialog. Nothing changes. |

Pitfalls:

- **"Reset to default" really means "go back to configuration".** If the configuration file or the environment sets
  the value, that value comes back, not necessarily the **Default** shown on the card.
- A reset is refused if the value it falls back to would break one of the rules above, with a message ending in
  "Change the other setting first." Change the other setting, then reset.
- If someone changed the setting while the dialog was open, the dialog shows their value. If they saved a newer
  value, click **Reset to default** again to remove it too. If they already reset it, there is nothing left to reset:
  the button is disabled and the dialog says "Cancel to close this dialog."
- For the two live download-check settings (**Download checks on**, **Checks per hour**): after a reset, the card shows the
  configuration or default value, but the running app falls back to the value it started with, which may be the value
  that was saved here at that time. No **Restart pending** badge or banner appears for these two settings, so nothing
  on the page warns you. The configuration or default value is fully in use only after the next restart. To be sure
  a live setting has a given value right now, **save** that value instead of resetting.

#### Undoing a change

There is no undo button. To undo a save, either save the old value again or, if the setting had no value saved here
before, use **Reset to default**. The old value is in the audit log entry of the change (`settings.update`, "before").
Each undo is a new audited change. For "after restart" settings, the undo also needs a restart to take effect, unless
the app has not been restarted since the first change: in that case the **Restart pending** badge simply disappears,
because the app is already running with the old value.

### 5.2.5 Restart banner and "Restart Sideload now"

When at least one "after restart" setting has a saved value that is not yet in use, a yellow banner appears at the top:
"Saved changes are waiting for a restart." It lists those settings by label and key.

- **Owners** see the button **Restart Sideload now** in the banner. It is the only place on the page to restart
  Sideload, and it only appears while a restart is pending.
- Other roles see "An owner can restart Sideload from this page."

**Restart Sideload now** opens a dialog titled **Restart Sideload**. It says that Sideload stops and starts again now,
and that the public site, the API and the admin are unavailable for a few seconds; requests made in that time fail and
can be retried. Enter a **Reason** (3 to 1000 characters) and click **Restart now**.

What happens:

1. The restart is written to the audit log (`system.restart`, with the list of pending settings).
2. About one second later Sideload stops gracefully. Running background jobs get the normal shutdown time to finish
   or hand back their work.
3. The container's restart policy starts Sideload again. It reads all saved values from the database at start-up.
4. The banner shows "Sideload is restarting. This page reloads when it is back." The page checks every 2 seconds
   and reloads itself as soon as Sideload answers with no restart pending. If the server says you are signed out,
   the page also reloads (sign in again if asked).
5. If that has not happened after 3 minutes, a red box says either "Sideload has not come back yet." (no answer: check
   the container on the server) or "Sideload still reports a pending restart." (it answers but did not restart:
   reload the page to check again, or restart the container on the server).

A restart cannot be undone or cancelled once confirmed. It is safe to repeat.

Pitfall: if the database could not be read when Sideload started, the app runs on configuration and defaults, and
every value saved here counts as pending until a restart reads them.

### 5.2.6 Other things worth knowing

- **Saving is per setting.** Each card has its own **Save**. Typing in several cards and saving one keeps the others'
  typing, but **Reload** throws it away.
- **Stored values that no longer fit.** If a later version of Sideload narrows a setting's range, a value saved here
  that is now out of range is moved to the nearest allowed value when it is read; a stored value that cannot be read
  at all is ignored and configuration or the default applies.
- **Secret settings.** The page can hide secret values (shown as "Hidden" with a lock), but no setting on the page is
  secret today. Secrets stay in the environment (see [5.5](#55-settings-that-stay-in-the-environment)).
- Some database rows look like settings but are not on this page and cannot be edited here: the rollback pin of the
  Publications page (released with **Resume automatic publishing…** there, see section 4) and the records that accept
  a suspicious shrink of one source (written by the Owner-only **Accept the smaller document…** button in the source panel, see section 2).

## 5.3 Common tasks

**Change a setting**

1. Open **Settings**. Type part of the label or key (for example `deadline`) in **Search settings**.
2. Enter the new value in the setting's input and click **Save**.
3. Read the dialog: check the old and new value and whether it applies after a restart.
4. Enter a reason (for example "Slow upstream hosts time out at 60 s") and click **Save**.
5. If the setting is marked **Applies after restart**, restart when convenient (next task).

**Apply saved changes (restart)**

1. Make all the changes you need first; one restart applies them all.
2. Pick a quiet moment: the site is down for a few seconds.
3. In the yellow banner, click **Restart Sideload now**, enter a reason and click **Restart now**.
4. Wait for the page to reload. Check that the banner is gone and the **Restart pending** badges have disappeared.

**Go back to the shipped value**

1. Find the setting (its badge says **Source: Changed here**).
2. Click **Reset to default**, enter a reason and confirm.
3. Restart if it is an "after restart" setting.

**Pause download-link checks at once (no restart)**

1. Open the **Download checks** group.
2. Turn **Download checks on** off and click **Save**, with a reason.
3. Within about a minute no new check batches start, and a batch that is already queued does nothing.
   Turning it back on works the same way. (Alternatively set **Checks per hour** to 0.)

**Raise both failure thresholds**

Example: Degraded 2 → 5 and Offline 6 → 10. Save **Offline after failures** = 10 first, then **Degraded after
failures** = 5. In the other order the first save is refused, because Degraded must stay below Offline.

**See who changed a setting and what it was before**

Open **Audit log**, type `settings.` in **Action (prefix, e.g. catalog.)** and click **Filter**. Each entry has the before and
after value, the source, the version, the user and the reason.

## 5.4 Reference: every setting on the page

102 settings, in the groups and order the page shows. "Applies" is **Live** or **After restart**. Defaults are the
built-in defaults (the shipped configuration file uses the same values). Byte sizes use 1 MiB = 1,048,576 bytes.

Lists (**Auto-approved hosts**): separate items with commas, semicolons, spaces or line breaks; empty items and
duplicates (ignoring upper/lower case) are removed, and the value is stored comma-separated. Text values are trimmed
and may not contain line breaks or control characters.

#### Limits (6)

| Label | Key | Default | Allowed values | Applies | What it means |
|---|---|---|---|---|---|
| Largest download per fetch (bytes) | `Ingestion:MaxResponseBytes` | 20,971,520 (20 MiB) | 1,048,576 (1 MiB) to 104,857,600 (100 MiB) | After restart | Largest compressed response, in bytes, that a source fetch or discovery check downloads before giving up. Must not exceed the largest decompressed size. |
| Largest decompressed document (bytes) | `Ingestion:MaxDecompressedBytes` | 104,857,600 (100 MiB) | 1,048,576 (1 MiB) to 268,435,456 (256 MiB) | After restart | Largest size, in bytes, a response may reach after gzip or brotli decompression before the fetch is rejected. Protects memory against decompression bombs. |
| Deepest JSON nesting | `Ingestion:MaxJsonDepth` | 64 | 16 to 128 | After restart | Deepest JSON nesting accepted when a source document is parsed. Too low rejects valid repositories; too high risks running out of stack. |
| Most apps per source | `Ingestion:MaxEntriesPerSource` | 20,000 | 100 to 100,000 | After restart | Most app entries read from one source document; further entries are ignored. |
| Custom repository cache size (bytes) | `CustomRepos:CacheSizeLimitBytes` | 67,108,864 (64 MiB) | 1,048,576 (1 MiB) to 268,435,456 (256 MiB) | After restart | Memory, in bytes, the custom-repository cache may use. Keep it well below the container memory limit. |
| Custom repository builds at once | `CustomRepos:MaxConcurrentBuilds` | 2 | 1 to 16 | After restart | Custom repositories built at the same time when the cache has no copy. |

#### Polling (1)

| Label | Key | Default | Allowed values | Applies | What it means |
|---|---|---|---|---|---|
| Fetch time limit | `Ingestion:FetchDeadlineSeconds` | 60 s (1 min) | 5 s to 300 s (5 min) | After restart | Seconds allowed for one source fetch (connect, download and decompress) before it fails. |

#### Health and alerts (12)

| Label | Key | Default | Allowed values | Applies | What it means |
|---|---|---|---|---|---|
| Suspicious shrink threshold | `Ingestion:MinRetainedShare` | 0.2 | 0 to 1 (decimals allowed) | After restart | When a new fetch keeps less than this share of a source's previous app count (0 to 1), the drop is treated as suspicious and the last good data is kept. 0 turns the check off. Only applies to sources that had at least 20 apps. |
| Auto-accept a shrink after (fetches) | `Ingestion:ShrinkAutoAcceptObservations` | 3 | 0 to 50 | After restart | Identical fetches of the same shrunken document after which the drop is accepted automatically. 0 turns automatic acceptance off. |
| Auto-accept a shrink after (hours) | `Ingestion:ShrinkAutoAcceptHours` | 24 | 0 to 720 | After restart | Hours the same shrunken document must have been seen before it is accepted automatically. |
| Degraded after failures | `Ingestion:DegradedAfterFailures` | 2 | 1 to 50 | After restart | Failed fetches in a row after which an active source is marked Degraded. Must be less than the Offline threshold. |
| Offline after failures | `Ingestion:OfflineAfterFailures` | 6 | 2 to 200 | After restart | Failed fetches in a row after which a source is marked Offline (also for sources still being validated). |
| Health check interval | `Health:IntervalSeconds` | 60 s (1 min) | 10 s to 3,600 s (1 h) | After restart | Seconds between health checks (incident checks, metrics, notification delivery). |
| Source failures before an incident | `Health:SourceFailureThreshold` | 6 | 1 to 1,000 | After restart | Failed fetches in a row of one source before a source incident opens. |
| Publication overdue after (hours) | `Health:PublicationStaleHours` | 2 | 0.1 to 720 (decimals allowed) | After restart | Hours the catalog may wait for a successful publication after a change before an incident opens. |
| Backup overdue after (hours) | `Health:BackupMaxAgeHours` | 36 | 1 to 720 (decimals allowed) | After restart | Hours since the last successful backup before an incident opens. |
| Checks before an incident opens | `Health:OpenAfterEvaluations` | 2 | 1 to 100 | After restart | Health checks in a row that must see a problem before its incident opens. |
| Checks before an incident resolves | `Health:ResolveAfterEvaluations` | 3 | 1 to 100 | After restart | Clean health checks in a row before an open incident resolves. |
| CPU sample time (ms) | `Admin:SystemMetrics:CpuSampleMilliseconds` | 250 | 10 to 2,000 | After restart | Milliseconds between the two CPU readings taken when the admin overview measures CPU use. |

#### Publication (12)

| Label | Key | Default | Allowed values | Applies | What it means |
|---|---|---|---|---|---|
| Repository name | `Publication:RepositoryName` | `Sideload` | Text, up to 100 characters; required | After restart | Name written into every published repository file. Custom repositories add " (custom)". |
| Repository identifier | `Publication:RepositoryIdentifier` | `com.wacns.sideload` | Text, up to 100 characters; required. Letters, digits, dots and hyphens only. | After restart | Base identifier of repo.json; other editions add a suffix. Changing it makes installers treat the repository as a new source. |
| Repository description | `Publication:Description` | `Sideload by WACNS: an aggregated iOS app repository. Listings link to their original, authorized upstream downloads.` | Text, up to 1,000 characters; may be empty | After restart | Description written into the published files (AltStore subtitle and description, ESign message). May be empty. |
| Repository icon URL | `Publication:IconUrl` | (empty) | Text, up to 2,000 characters; may be empty. Must be an https URL without a user name or password. | After restart | Icon of the repository itself, also the fallback icon of AltStore listings without one. Empty (the Sideload logo; a private feed shows its first listing's icon) or an https URL. |
| Repository website | `Publication:Website` | (empty) | Text, up to 2,000 characters; may be empty. Must be an https URL without a user name or password. | After restart | Website link written into the AltStore-format files. Empty or an https URL. |
| Generations kept for rollback | `Publication:KeepGenerations` | 10 | 2 to 100 | After restart | Published generations kept on disk so you can roll back; older ones are deleted after each publication. |
| Quiet time before publishing | `Publication:CoalesceSeconds` | 60 s (1 min) | 0 s to 3,600 s (1 h) | After restart | Seconds the catalog must stay unchanged after a change before a publication is queued, so bursts of changes are published together. Must not exceed the longest wait. |
| Longest wait before publishing | `Publication:MaxDelaySeconds` | 600 s (10 min) | 1 s to 86,400 s (1 d) | After restart | Seconds a changed catalog waits at most before it is published, even while changes keep arriving. |
| Previous generation grace period | `Publication:PreviousGenerationGraceSeconds` | 300 s (5 min) | 1 s to 86,400 s (1 d) | After restart | Seconds the previous published generation stays downloadable after a new one goes live, so clients in the middle of a download can finish. |
| Versions per listing | `Catalog:MaxVersionsPerListing` | 25 | 1 to 1,000 | After restart | Versions of each app listing written into the published files. |
| Days a removed listing stays | `Catalog:AbsentGraceDays` | 7 | 0 to 365 | After restart | Days a listing stays published after its source stopped listing it; retention also uses it as the cut-off. |
| Custom repository cache time | `CustomRepos:CacheSeconds` | 300 s (5 min) | 1 s to 86,400 s (1 d) | After restart | Seconds one built custom repository is reused within a publication; also sent to clients as max-age. |

#### Discovery (4)

| Label | Key | Default | Allowed values | Applies | What it means |
|---|---|---|---|---|---|
| Auto-approved hosts | `Discovery:AutoApproveHosts` | (empty) | Comma-separated list, up to 100 items and 4,000 characters. Plain host names only (no https://, port or path). | After restart | Host names, separated by commas, whose validated discovered sources are added without review. Their rights stay Unknown. |
| New candidates per run | `Discovery:MaxCandidatesPerRun` | 200 | 0 to 10,000 | After restart | Most new source candidates recorded from one source per discovery run. 0 records none. |
| Discovery interval (hours) | `Discovery:IntervalHours` | 6 | 1 to 168 | After restart | Every active source is re-read for links to other sources once per this many hours. |
| Validation attempts | `Discovery:ValidationAttempts` | 3 | 1 to 20 | After restart | Temporary validation failures a discovery candidate may have before it is rejected. |

#### Download checks (5)

| Label | Key | Default | Allowed values | Applies | What it means |
|---|---|---|---|---|---|
| Download checks on | `DownloadChecks:Enabled` | On | On or Off | Live | Turns the periodic availability checks of download links on or off. |
| Checks per hour | `DownloadChecks:MaxPerHour` | 600 | 0 to 10,000 | Live | Most download-link checks per rolling hour across all workers. 0 stops checking. |
| Links per batch | `DownloadChecks:BatchSize` | 200 | 1 to 200 | After restart | Most download links put into one check batch. |
| Time limit per link | `DownloadChecks:ProbeDeadlineSeconds` | 20 s | 2 s to 120 s (2 min) | After restart | Seconds allowed for checking one download link. |
| Links checked at once | `DownloadChecks:ProbeConcurrency` | 4 | 1 to 16 | After restart | Download links checked at the same time within a batch (the fetcher's own limits still apply). |

#### Retention (8)

| Label | Key | Default | Allowed values | Applies | What it means |
|---|---|---|---|---|---|
| Fetch history (days) | `Retention:FetchHistoryDays` | 90 | 1 to 3,650 | After restart | Days of source fetch history kept before older rows are deleted. |
| Fetch history kept per source | `Retention:FetchHistoryKeepPerSource` | 50 | 0 to 10,000 | After restart | Fetch history rows always kept for each source, whatever their age. |
| Job runs (days) | `Retention:JobExecutionDays` | 30 | 1 to 3,650 | After restart | Days of job run records kept. |
| Finished jobs (days) | `Retention:FinishedJobDays` | 7 | 1 to 3,650 | After restart | Days that succeeded and cancelled jobs are kept. |
| Download check results (days) | `Retention:DownloadCheckDays` | 30 | 1 to 3,650 | After restart | Days of download-check results kept. |
| Sent notifications (days) | `Retention:NotificationDays` | 30 | 1 to 3,650 | After restart | Days that sent and failed notifications are kept. |
| Rows deleted per step | `Retention:BatchSize` | 5,000 | 1 to 50,000 | After restart | Rows deleted per statement while old data is cleaned up. |
| Raw copies kept per source | `Storage:SnapshotsPerSource` | 5 | 1 to 100 | After restart | Raw downloaded copies of each source's feed kept on disk, newest first. |

#### Notifications (3)

| Label | Key | Default | Allowed values | Applies | What it means |
|---|---|---|---|---|---|
| Delivery attempts | `Notifications:MaxAttempts` | 8 | 1 to 100 | After restart | Attempts to deliver one notification before it is marked failed. |
| Notifications per run | `Notifications:BatchSize` | 50 | 1 to 500 | After restart | Notifications sent per delivery run. |
| Send time limit | `Notifications:TimeoutSeconds` | 15 s | 2 s to 120 s (2 min) | After restart | Seconds allowed for one Telegram or Discord message. |

#### Network (5)

| Label | Key | Default | Allowed values | Applies | What it means |
|---|---|---|---|---|---|
| User-Agent | `Fetcher:UserAgent` | `Sideload/1.0 (+https://sideload.wacns.com; metadata aggregator)` | Text, up to 300 characters; required. Must be a valid User-Agent header, for example product/version (comment). | After restart | User-Agent header sent with every request to upstream sources. |
| Redirects followed | `Fetcher:MaxRedirects` | 5 | 0 to 10 | After restart | Most HTTP redirects followed for one upstream request; every hop is checked again. 0 follows none. |
| Requests at once | `Fetcher:GlobalConcurrency` | 4 | 1 to 64 | After restart | Most upstream requests in flight at the same time, across all hosts. |
| Requests at once per host | `Fetcher:PerHostConcurrency` | 2 | 1 to 16 | After restart | Most requests in flight at the same time to any one upstream host. |
| Wait for a free slot | `Fetcher:QueueTimeoutSeconds` | 120 s (2 min) | 1 s to 600 s (10 min) | After restart | Seconds a request may wait for a free slot before it fails locally (the upstream is not contacted). |

#### Proxies (10)

The proxies themselves are managed on the **Proxies and tokens** page ([section 4](04-operations.md#proxies-and-tokens)). Without a stored
proxy only the attempts and rest settings matter, for GitHub tokens.

| Label | Key | Default | Allowed values | Applies | What it means |
|---|---|---|---|---|---|
| Hosts that use proxies | `Proxies:Hosts` | `api.github.com` | Comma-separated host names, up to 1000 characters; may be empty. | Live | Source fetches of these hosts go through the stored proxies; every other host is fetched directly. Empty turns the proxies off. |
| Also use the direct connection | `Proxies:UseDirect` | On | On or Off | Live | Whether the server's own connection takes turns with the proxies. |
| Connections tried per request | `Proxies:MaxAttempts` | 3 | 1 to 10 | Live | Most connections tried for one request when a proxy fails or is rate limited. |
| Time limit per proxied try | `Proxies:AttemptSeconds` | 15 s | 3 s to 120 s (2 min) | Live | Seconds one try through a proxy may take. All tries together also stay within the fetch deadline. |
| First rest after a problem (minutes) | `Proxies:RestMinutes` | 5 | 1 to 1,440 | Live | Rest of a connection after a problem, doubling with each further problem in a row. Must not be more than the longest rest. |
| Longest rest (minutes) | `Proxies:MaxRestMinutes` | 60 | 1 to 1,440 | Live | Longest rest after repeated problems. |
| Check address | `Proxies:CheckUrl` | `https://api.github.com/` | An https address, up to 300 characters; required. | Live | The address a proxy check asks through each proxy. Any HTTP answer means the proxy works. |
| Check time limit | `Proxies:CheckSeconds` | 15 s | 3 s to 60 s (1 min) | Live | Seconds a proxy check waits for an answer. |
| Checks at once | `Proxies:CheckParallel` | 10 | 1 to 50 | Live | Proxy checks running at the same time. |
| Most proxies in the list | `Proxies:MaxProxies` | 50 | 1 to 1,000 | Live | Most proxies stored. An import stops checking once the list is full. |

#### Telegram (24)

The account, the Cloudflare bucket and the channels are managed on the **Telegram** page ([section 4](04-operations.md#telegram)).

| Label | Key | Default | Allowed values | Applies | What it means |
|---|---|---|---|---|---|
| Where files are kept | `Telegram:Storage` | Telegram | Telegram, Cloudflare, Both | Live | Where the files of approved channels are kept, unless a channel has its own choice. Links stay the same. |
| Time between looks at a channel (minutes) | `Telegram:ScanMinutes` | 15 | 5 to 1,440 | Live | Minutes between two looks at the same channel. |
| Versions kept per app | `Telegram:KeepVersions` | 3 | 1 to 20 | Live | Highest versions of each app whose uploaded files are stored, whatever was posted last. Older copies are deleted. |
| Files read before approval | `Telegram:FilesBeforeApproval` | 200 | 0 to 100,000 | Live | Newest files of a channel waiting for approval whose app details are read. The others are only listed, and read once you approve the channel. 0 reads all. |
| Reading and copying speed | `Telegram:Pace` | Smart | Smart, Fixed, Rapid | Live | How long Sideload pauses between two steps in Telegram. See [section 4](04-operations.md#speed). |
| Smart: first pause (seconds) | `Telegram:SmartStartSeconds` | 3 | 1 to 120 | Live | The pause between two steps until Smart has learned another. |
| Smart: smallest pause (seconds) | `Telegram:SmartMinSeconds` | 1 | 1 to 60 | Live | Smart does not go faster than this. |
| Smart: longest pause (seconds) | `Telegram:SmartMaxSeconds` | 120 | 60 to 600 | Live | Smart does not go slower than this. |
| Smart: steps before going faster | `Telegram:SmartCalmSteps` | 20 | 5 to 1,000 | Live | Steps in a row without a wait before the pause gets shorter. |
| Smart: how much faster (%) | `Telegram:SmartFasterPercent` | 25 | 5 to 75 | Live | How much shorter the pause gets after those steps. |
| Smart: how much slower (%) | `Telegram:SmartSlowerPercent` | 100 | 10 to 400 | Live | How much longer the pause gets when Telegram asks to wait. 100 doubles it. |
| Smart: remember the safe speed | `Telegram:SmartRemember` | On | On, Off | Live | Smart stays slower than the speed at which Telegram asked to wait, also after a restart. |
| Smart: distance from the unsafe speed (%) | `Telegram:SmartMarginPercent` | 25 | 0 to 200 | Live | How much longer than the pause that led to a wait the pause stays. |
| Smart: try faster again after (days) | `Telegram:SmartForgetDays` | 7 | 0 to 365 | Live | Days without a wait after which Smart may go faster than the remembered safe speed. 0 is never. |
| Fixed: pause (seconds) | `Telegram:PauseSeconds` | 3 | 1 to 60 | Live | Used only when the speed is Fixed. |
| Most reading steps per day | `Telegram:MaxReadsPerDay` | 5,000 | 0 to 100,000 | Live | A step reads 100 posts or the details of one file. A big channel is then spread over several days. The last tenth is kept for new posts. The day starts at midnight UTC. 0 is no limit. |
| Most files copied per day | `Telegram:MaxCopiesPerDay` | 300 | 0 to 10,000 | Live | Files copied to Telegram or Cloudflare. The day starts at midnight UTC. 0 is no limit. |
| Rest after this many waits | `Telegram:RestAfterWaits` | 3 | 0 to 100 | Live | When Telegram asks to wait this often within the time below, Sideload stops reading and copying for some hours. Downloads go on. 0 turns this off. |
| Rest: time in which waits count (minutes) | `Telegram:RestWindowMinutes` | 30 | 5 to 1,440 | Live | Waits further apart than this do not lead to a rest. |
| Rest: length (hours) | `Telegram:RestHours` | 6 | 1 to 168 | Live | How long Sideload rests. An owner can end it early on the Telegram page. |
| Rest: alert me | `Telegram:AlertOnRest` | On | On, Off | Live | A rest opens an incident, which is sent to the notification channels. |
| Largest file (MB) | `Telegram:MaxFileMegabytes` | 2,048 | 10 to 4,096 | Live | Larger files are not copied. |
| Downloads at once | `Telegram:MaxDownloads` | 8 | 1 to 100 | Live | Most files streamed from Telegram at the same time. One visitor gets at most half of them. |
| Most space in Cloudflare (GB) | `Telegram:MaxCloudGigabytes` | 100 | 1 to 10,000 | Live | Nothing more is copied to Cloudflare beyond it, so it also caps the bill. |

#### Caching (6)

| Label | Key | Default | Allowed values | Applies | What it means |
|---|---|---|---|---|---|
| Catalog answer cache time | `ReadModels:CacheSeconds` | 60 s (1 min) | 0 s to 3,600 s (1 h) | After restart | Seconds whole-catalog answers (statistics, category and tag counts, the first updates page) are reused while the catalog is unchanged. 0 turns the cache off. |
| Cached answers | `ReadModels:CacheMaxEntries` | 512 | 16 to 100,000 | After restart | Most cached answers kept in memory before old ones are dropped. |
| App order: stale limit | `ReadModels:ProjectionMaxStaleSeconds` | 3,600 s (1 h) | 0 s to 86,400 s (1 d) | After restart | How old the app ordering may be and still be served while it is refreshed in the background. 0 always waits for a fresh one. |
| App order: minimum refresh gap | `ReadModels:ProjectionMinRefreshIntervalSeconds` | 60 s (1 min) | 0 s to 3,600 s (1 h) | After restart | Fewest seconds between two background refreshes of the app ordering. |
| App order: maximum age | `ReadModels:ProjectionMaxAgeSeconds` | 600 s (10 min) | 1 s to 86,400 s (1 d) | After restart | Seconds after which the app ordering is refreshed even when the catalog has not changed. |
| App order: batch size | `ReadModels:ProjectionBatchSize` | 5,000 | 100 to 100,000 | After restart | Apps processed per batch when the app ordering is refreshed. |

#### Worker (4)

| Label | Key | Default | Allowed values | Applies | What it means |
|---|---|---|---|---|---|
| Jobs at once | `Worker:Concurrency` | 4 | 1 to 32 | After restart | Background jobs this process runs at the same time. |
| Job lease | `Worker:LeaseSeconds` | 300 s (5 min) | 30 s to 3,600 s (1 h) | After restart | Seconds a claimed job is reserved for this worker; a job whose worker stopped is picked up again after this time. |
| Queue check interval (ms) | `Worker:PollMilliseconds` | 2,000 | 100 to 60,000 | After restart | Milliseconds between checks of the job queue. |
| Result retry delay (ms) | `Worker:OutcomeRetryMilliseconds` | 500 | 1 to 60,000 | After restart | Milliseconds before a job result is written again after a database error; doubles with each retry. |

#### Security (2)

| Label | Key | Default | Allowed values | Applies | What it means |
|---|---|---|---|---|---|
| API key last-used update interval | `Security:ApiKeyTouchSeconds` | 300 s (5 min) | 1 s to 86,400 s (1 d) | After restart | Fewest seconds between two updates of an API key's last-used time. |
| Authenticator app issuer | `Security:TotpIssuer` | `Sideload by WACNS` | Text, up to 100 characters; required. Must not contain a colon. | After restart | Name shown in authenticator apps for new two-factor sign-in enrollments. Existing enrollments keep the old name. |

## 5.5 Settings that stay in the environment

Some settings are deliberately **not** on the Settings page and are never read from the database. They are set in the
configuration file that ships inside the app image, or in the server's environment. In production the environment
values come from the deployment's `.env` file, which the deploy job writes from the repository's GitHub secrets and
variables (see `docs/deploy.md`). Changing them means changing that secret or variable and redeploying (or editing the
environment on the server and recreating the container). They all take effect only when the app starts.

The rule the code follows: **connection strings, secrets, file paths, network trust, and anything needed before the
database can be reached stay in configuration.** A web page backed by the database cannot hold the value that is
needed to reach the database, and a stolen admin session must not be able to read a secret or widen what the server
trusts.

> A setting that *is* on the page can also be set in the environment (for example `Fetcher__UserAgent`). It then
> shows **Source: Configuration**, and a value saved on the page still wins over it.

### Values of the app

| Configuration key (environment variable form) | What it controls | Why it is not on the Settings page |
|---|---|---|
| `Database:ConnectionString` (`Database__ConnectionString`) | How the app reaches MySQL, including the database password. Production builds it from `MYSQL_PASSWORD`. | A secret, and needed before the database can be reached. |
| `Database:MigrateOnStart` | Whether the app updates the database schema when it starts. Production sets it to `false`: schema updates run only in the deploy's migration step, after a backup. | Decides what happens before the database is otherwise used. |
| `Database:CommandTimeoutSeconds` | Time limit of one database command (default 60 s, at least 5 s). | Part of the database connection itself. |
| `Storage:Root` | The data folder: published files, raw copies of source feeds, the key ring that encrypts sign-in cookies, two-factor secrets and notification channel secrets, and the start-up alert stamp. Production uses the container's data volume. | A file path tied to the server's disk; pointing it elsewhere would lose data and keys. |
| `Storage:MaxPublicationBytes` | Total disk size all kept published generations may use (default 2 GiB) before the oldest are deleted. | Not offered on the page in this version. |
| `Storage:RollbackAnchorHours` | Published generations built in the last this-many hours are kept as rollback points (default 24). | Not offered on the page in this version. |
| `Publication:BaseUrl` (from `PUBLIC_BASE_URL`) | The public address written into every exported repository file as absolute links. Required in production. | Tied to the deployment's public hostname; a wrong value would publish broken links in every file. |
| `Catalog:OfflineFreshnessDays` | How many days after its last successful fetch an Offline source's listings stay published (default 30). | Not offered on the page in this version. |
| `Fetcher:AllowHttp` | Whether plain `http://` upstream URLs are allowed (default off: HTTPS only). | Security policy for every upstream fetch. |
| `Fetcher:AllowPrivateHosts` | Host names allowed to resolve to private or internal addresses (default none). | Network trust: it is the escape hatch of the protection against requests to internal addresses. |
| `ForwardedHeaders:KnownNetworks` (from `SIDELOAD_SUBNET`) | The network whose proxy (the Cloudflare tunnel) may tell the app the visitor's real IP and scheme. | Network trust: it decides who may set the client address used for rate limits and sign-in lockouts. |
| `AllowedHosts` | Host names the web server answers for (`*` = any). | Host and network trust. |
| `Metrics:Enabled`, `Metrics:AllowedNetworks` | Whether the `/metrics` endpoint is on (default off) and which networks besides the machine itself may read it. | Network exposure of an endpoint without sign-in. |
| `Security:RevalidateSeconds` | How often a signed-in session is re-checked against the user's account (disabled, roles changed, signed out everywhere). Default 60 s. | Not offered on the page in this version. It controls how fast a revoked session stops working. |
| `Security:MaxSessionHours` | Longest life of a sign-in session, however active (default 24 hours; 0 = only the idle expiry). | Not offered on the page in this version. It is a session security control. |
| `Admin:InitialPassword` (from `ADMIN_INITIAL_PASSWORD`) | Password of the `owner` account created when no Owner exists (at least 12 characters). Change it under **Your account** after the first sign-in. | A secret, used before any account exists. |
| `Admin:SystemMetrics:ProcStatPath`, `Admin:SystemMetrics:CgroupRoot` | Where the Overview page reads CPU and memory figures from on the server. | File paths on the server. |
| `Reports:Salt` | Secret mixed into the anonymous reporter fingerprints of public reports. When unset, a random secret is used per process. | A secret. |
| `Worker:Enabled` | Whether this process runs background work: the job worker, the scheduler and the database outage alerts (default on). | The process's role; turning it off stops all background work, including alerts. Not offered on the page. |
| `Worker:WorkerId` | The name this process uses when it claims, finishes and releases jobs (default: machine name and process number). | Identifies one process, so it is not a shared setting. |
| `Notifications:SecretRefPrefix` | The only configuration keys a notification channel may name when it refers to a secret by configuration key instead of storing its own (default `Notifications:`). | Security boundary: it stops a channel from pointing at other secrets such as the database connection. |
| `Notifications:TelegramBotToken` (from `TELEGRAM_BOT_TOKEN`), `Notifications:DiscordWebhookUrl` (from `DISCORD_WEBHOOK_URL`) | A Telegram bot token and a Discord webhook URL. Optional; empty when not set. Used by channels that refer to a secret by configuration key (the older way) and by the outage-alert channels listed in configuration. A channel can instead store its own secret, encrypted, from the Notifications page (section 6). | Secrets, and needed for outage alerts while the database is down. |
| `Health:DatabaseAlerts:*` (`Enabled`, `ProbeSeconds`, `ProbeTimeoutSeconds`, `FailuresToAlert`, `SuccessesToRecover`, `ReminderMinutes`, `MinMessageIntervalSeconds`, `UseDatabaseChannels`, `ChannelRefreshMinutes`, `Channels`) | Alerts when MySQL itself is down: how often it is probed, after how many failures an alert goes out, reminders, the rate limit, and the alert channels listed in configuration. | They must work when the database is unreachable, including at start-up, so they cannot be stored in it. |
| `Serilog:*` | Log detail levels. | Logging starts before the database is read. Not offered on the page. |
| `ASPNETCORE_ENVIRONMENT`, `ASPNETCORE_HTTP_PORTS` | The hosting mode (Production) and the port the app listens on inside the container. | Fixed when the process starts; part of the image and the tunnel setup. |

**Why are the outage-alert channels in configuration, when the other channels are in the database?** Ordinary
notification channels (the **Notifications** page, section 6) are stored in the database like everything else you
manage in the admin. Only the channels for *"the database is down"* alerts are listed in configuration, because when
the database is down nothing can be read from it. With `UseDatabaseChannels` on (the default), the outage alerts also
go to the enabled database channels that subscribe to incident events, using a copy the app keeps in memory while
the database is reachable (refreshed every `ChannelRefreshMinutes`).

### Values of the deployment (compose and `.env` only)

These are not read by the app as settings at all; the deploy and Docker use them.

| Variable | Used for | Why it is not on the Settings page |
|---|---|---|
| `MYSQL_PASSWORD`, `MYSQL_ROOT_PASSWORD` | Passwords of the database user and the database administrator. | Secrets of the database server. |
| `TUNNEL_TOKEN` | Connects the Cloudflare tunnel that brings web traffic to the app. | A secret of the network setup. |
| `PUBLIC_BASE_URL` | Becomes `Publication:BaseUrl` (above). | Deployment hostname. |
| `ADMIN_INITIAL_PASSWORD` | Becomes `Admin:InitialPassword` (above). | A secret. |
| `TELEGRAM_BOT_TOKEN`, `DISCORD_WEBHOOK_URL` | Become the two notification secrets (above). | Secrets. |
| `SIDELOAD_SUBNET` | The private Docker network; becomes `ForwardedHeaders:KnownNetworks`. | Network setup. |
| `APP_MEMORY_LIMIT` | The app container's memory limit (default 3g). A GitHub variable, applied by the next deploy. | Deployment, not app behaviour. |
| `IMAGE_TAG`, `MYSQL_IMAGE`, `CLOUDFLARED_TAG` | Which versions of the app, MySQL and the tunnel run. Written by the deploy. | Deployment, not app behaviour. |
