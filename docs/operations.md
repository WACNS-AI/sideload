# Operations

How Sideload runs on the shared Oracle server: resource budget, backups, monitoring, and what has **not** been measured.
Deployment is in [deploy.md](deploy.md), incident procedures in [runbooks.md](runbooks.md).

## Capacity: what is and is not known

- **Not benchmarked.** The spec's targets (500,000 listings, 500 sources, five-minute polling, API p95 < 500 ms,
  generation within 5 minutes; spec §1, §17) have **not** been tested on this server or anywhere else. No load test,
  no large-catalog generation run and no memory profile under load exists yet. Treat them as goals.
- The memory limits below are configuration, chosen to fit beside the other projects; they are not derived from
  measurements of Sideload. Watch actual use after the first weeks with real sources and adjust.
- Availability: one VM is a single failure domain. The spec's 99.9% is an aspiration, not a promise.

## Memory budget

Server: 12 GB RAM, about 3 GB in use before Sideload (read-only check, 2026-12-17). Limits are hard caps enforced by
Docker (`mem_limit` = `memswap_limit`, so no swap); a container that exceeds its cap is OOM-killed and restarted.

| Sideload component | Limit (MiB) | When | Source |
|---|---:|---|---|
| `db` (MySQL 8.0, buffer pool 256M, max_connections 60, performance_schema off) | 768 | always | `deploy/compose.yml` |
| `sideload-app` (API, website, workers, publisher in one .NET process) | 3,072 | always | `deploy/compose.yml` |
| `cloudflared` | 128 | always | `deploy/compose.yml` |
| **Steady-state ceiling** | **3,968** | | |
| Migration one-off (`compose run --rm --no-deps migrate`), beside the old `sideload-app` | 3,072 | during a deploy, seconds to minutes | `deploy/setup.sh` |
| Restore-drill MySQL container | 1,024 | monthly, a few minutes | `deploy/restore-drill.sh` |
| `--healthcheck` probe process | inside `sideload-app`'s 3,072 | every 30 s, about a second | `Dockerfile` |
| **Worst-case transient ceiling** | **about 8,064** | deploy and drill at the same time (they are not scheduled together) | |

The .NET GC sizes its heap from the container limit (by default 75% of it), so the app's 3 GiB caps its managed
heap at roughly 2.25 GiB.

The app's limit was 768 MiB until 2026-12-30. That day, with about 14,400 listings, its container was seen at the limit
(805 of 805 MB) and the process restarted in the middle of a publication; the retry five minutes later succeeded, again
at the limit. The publisher holds every published listing in memory while it writes the files, so its need grows with
the catalog. Not measured: the peak at 50,000 listings.
The "Memory used" figure on the Overview page counted the cache of written files until 2026-12-31, so the readings at the
limit above and later ones near 3 GiB overstate what the app needed. One publication of 20,621 listings writes 916 MB of
files. The app's own peak has not been measured; the restart during a publication was real.
Since 2026-12-31 the live server runs with `APP_MEMORY_LIMIT` = `5g` (the owner's decision).
The GitHub variable `APP_MEMORY_LIMIT` (`1g` to `6g`) changes the limit at the next deploy, without a code change.

The other projects' own limits, as written in their compose files (their business; listed only to show the server is
overcommitted on paper, which is normal because limits are ceilings, not use): kingshot `db` 5 GiB, `app` 3 GiB,
`app-staging` 1 GiB (only when its staging profile is on), `idle-floor` about 2.1 GiB, `cloudflared` 256 MiB;
ipabot `telegram-bot-api` 512 MiB, `bot` 512 MiB, `worker` 2 GiB.

Kingshot's `idle-floor` keeps the machine's memory use at about 25% so Oracle does not reclaim an idle Always Free
VM; it holds less when other containers use more. Sideload's memory therefore mostly replaces idle-floor's filler
rather than adding to the peak.

## CPU

`sideload-app` is capped at 1.0 CPU of 2; every Sideload container has `cpu_shares 256` (default 1024), so under contention the
owner's live site gets about four times Sideload's share. Fetch concurrency is bounded (`Fetcher:GlobalConcurrency` 4,
`Fetcher:PerHostConcurrency` 2, `Worker:Concurrency` 4).

## Disk

Server: 96 GB, 83 GB free (2026-12-17). Sideload uses:

| What | Where | Bounded by |
|---|---|---|
| Database | `/var/lib/sideload-mysql` | catalog size (not measured) |
| Publication generations | `/opt/sideload/data/publications` | `Publication:KeepGenerations` (10) |
| Source snapshots (gzip) | `/opt/sideload/data/snapshots` | `Storage:SnapshotsPerSource` (5) per source |
| Backups | `/opt/sideload/backups` | 7 daily + 4 weekly, pre-deploy dumps: newest 10 plus any younger than 48 h (`deploy/backup.sh`); a backup refuses to start under 1 GiB free |
| Images | Docker | newest 3 `ghcr.io/wacns-ai/sideload` tags kept (`deploy/setup.sh`) plus mysql and cloudflared |
| Container logs | Docker | json-file 10 MB x 3 per container |
| Script logs | `/var/log/sideload-*.log` | logrotate weekly, 8 kept, compressed (`/etc/logrotate.d/sideload`) |
| App icons | `/opt/sideload/data/icons` | about 20 KB per app icon; read again from the app files when lost ([ADR 0015](adr/0015-icons-from-app-files.md)) |
| IPA binaries | none on the server | never stored here ([ADR 0004](adr/0004-no-binary-hosting.md)); files of approved Telegram channels are in a private Telegram channel or in Cloudflare R2, capped there by `Telegram:MaxCloudGigabytes` ([ADR 0016](adr/0016-telegram-channels.md)) |

Image and database sizes have not been measured yet. The spec's high-water marks (75/85/95%) are the thresholds to act
on ([runbooks.md, Disk pressure](runbooks.md#disk-pressure)). Automatic disk alerts belong to the Operations module;
until it is merged and verified, check `df -h` by hand.

## Backups

| | |
|---|---|
| What | Consistent `mysqldump --single-transaction` of the database (internal name `ipahub`; routines, triggers, events), gzip; and the Data Protection key ring `/opt/sideload/data/keys` as a tar.gz |
| When | Daily 03:30 UTC (cron) and before every deploy's migrations (`setup.sh`, only when a database exists) |
| Where | `/opt/sideload/backups/sideload-YYYYMMDD-HHMMSS.sql.gz[.enc]` (daily) or `sideload-YYYYMMDD-HHMMSS-predeploy-sha-<tag>.sql.gz[.enc]` (before a deploy's migrations), each with `.sha256`, and the key ring as `<same stem>.keys.tar.gz[.enc]` + `.sha256`; root-only (mode 700 folder) |
| Encryption | Optional: AES-256-CBC, PBKDF2 (200,000 iterations, SHA-256) with `BACKUP_PASSPHRASE`; `.enc` suffix. Restores also try `BACKUP_PASSPHRASE_PREVIOUS` (the one before the last rotation) |
| Integrity | Checked after writing (decrypts, decompresses, ends with `-- Dump completed`; the key archive lists `keys/`); SHA-256 files and DB row |
| Retention | Daily dumps: newest of each of the 7 most recent days with a dump, plus the newest of each of the 4 most recent ISO weeks. Pre-deploy dumps, counted apart (several deploys a day never evict a daily dump or the backup taken before an earlier deploy): the newest 10 and every one younger than 48 hours. A key archive goes with its dump |
| Off-site | Optional `rclone copyto` to `RCLONE_REMOTE` (off by default); the key archive only when encrypted (`BACKUP_PASSPHRASE`); exit code 3 when only the off-site copy failed |
| Record | One `BackupHistory` row per run: `State` = `Succeeded` or `Failed`, `StartedAt`, `FinishedAt`, `StorageKey` (file name), `SizeBytes`, `Sha256`, `Note` (e.g. `encrypted=yes, offsite=off, keys=yes, kind=predeploy`) |
| Restore test | Monthly (1st, 04:45 UTC) and on demand: `restore-drill.sh` verifies the key archive, loads the dump into a throwaway MySQL and sets `RestoreTestedAt` and `RestoreStatus` = `Passed` or `Failed` on that row |
| Logs | `/var/log/sideload-backup.log`, `/var/log/sideload-restore-drill.log` |

Not backed up, on purpose: the rest of `/opt/sideload/data` (publications are rebuilt from the database, snapshots are
caches of upstream documents) and `.env` (its values are GitHub secrets). The key ring **is** backed up: the TOTP
secrets in the database are encrypted with it, so a database restored onto a new server without it would lock every
MFA user out ([runbooks.md, VM loss](runbooks.md#vm-loss)). The spec's RPO is 24 hours; without `RCLONE_REMOTE`
the backups share the VM's fate ([runbooks.md, VM loss](runbooks.md#vm-loss)). The dumps are the only recovery
points: MySQL runs without a binary log, so there is no point-in-time replay between two dumps
([deploy.md, Database settings](deploy.md#database-settings)).

The daily backup starts at the same minute as kingshot's own nightly dump; both are small and the two databases are
separate, but if that overlap ever shows up in kingshot's response times, move `/etc/cron.d/sideload-backup` by
changing `install_cron` in `deploy/setup.sh`.

## Monitoring

What exists in this commit:

- `GET /health/live` (process) and `GET /health/ready` (database reachable, publication present; 503 when the database
  is down), `src/IPAHub.Host/Health/HealthEndpoints.cs`. The image's `HEALTHCHECK` probes `/health/live` every 30 s.
- Self-heal: `/etc/cron.d/sideload-heal` restarts the `sideload` project's `sideload-app` container when Docker reports
  it unhealthy (`/var/log/sideload-heal.log`). The service is deliberately not called `app`: kingshot's own heal cron
  restarts every unhealthy container with that service label in any project ([deploy.md](deploy.md)).
- Structured logs (Serilog compact JSON on stdout, correlation id on every line, no query strings):
  `docker compose -p sideload ... logs sideload-app`.
- Deploy, backup and drill logs under `/var/log/sideload-*.log`; backup state in `BackupHistory`.

Incidents, notifications and metrics (spec §15), in the Operations module (`src/IPAHub.Host/Operations`,
`src/IPAHub.Infrastructure/Operations`):

- Health evaluation every `Health:IntervalSeconds` (60 s) opens incidents (`source_failing`, `publication_stale`,
  `disk_usage`, `dead_jobs`, `backup_stale`, `telegram_rest`) and resolves them, with hysteresis: a condition must be seen
  `Health:OpenAfterEvaluations` (2) times in a row to open and be absent `Health:ResolveAfterEvaluations` (3) times in
  a row to resolve, so one slow sample does not page anyone. Thresholds: `Health:SourceFailureThreshold`,
  `Health:PublicationStaleHours`, `Health:BackupMaxAgeHours`. Open incidents are on the admin overview and
  `/api/v1/admin/incidents`.
- A **suspicious shrink** (a source document keeping less than `Ingestion:MinRetainedShare` of the previous listing
  count, for a source that had at least 20) is not applied and does not count as a failure, so it opens no incident and
  sends no alert: the source's fetch history shows Result Rejected with `suspicious_shrink`. The same document is applied
  automatically after `Ingestion:ShrinkAutoAcceptObservations` identical fetches over `Ingestion:ShrinkAutoAcceptHours`,
  or at once by an Owner with **Accept the smaller document…** in the admin source panel, shown while the newest fetch is
  such a rejection. Its dialog shows the fetch time, the listing count of that document against the stored one, the size
  and the content hash; it asks for a reason, is audited as `source.accept_shrink` and queues a fetch for a polled source
  (`POST /api/v1/admin/sources/{id}/accept-shrink`, Owner sessions only; [admin guide 2.3.8](admin-guide/02-sources.md)).
- Notifications go to the Telegram/Discord channels managed on the admin **Notifications** page, through the database
  outbox (`Notifications:*`). Every admin role sees the channel list. An Owner can add a channel (kind, name, Telegram
  chat id, the bot token or Discord webhook URL, and the events it receives), edit it, enable or disable it, replace its
  secret, send a test message (the result is shown in the dialog) and delete it; every change asks for a reason and is
  audited as `notification.channel.create`, `.update`, `.delete` or `.test`. Operators, Moderators and Auditors see the
  list read-only, with a note that only owners can change it. Channels are rows of `NotificationChannels` (`Kind`
  `Telegram` or `Discord`, `Name`, `Target`, `IsEnabled`) with `Subscriptions` rows naming the events
  (`incident.opened`, `incident.resolved`; older rows may hold `incident.*` or `*`).
  The secret is write-only: it is stored encrypted in `NotificationChannels.SecretCiphertext` with ASP.NET Core Data
  Protection (the key ring under `{Storage:Root}/keys`, shared with the auth cookie and TOTP secrets) and the API and
  page show only a short hint and when it was last replaced. If the key ring is lost, delivery fails with
  `secret_undecryptable` until an Owner uses **Replace secret…**; restore `{Storage:Root}/keys` with the backups.
  A channel set up before secrets were stored may instead name a configuration key under `Notifications:` in its legacy
  `SecretRef` (`Notifications:SecretRefPrefix`), shown read-only on the page and used only when no stored secret works.
  `deploy/compose.yml` passes only the variables it lists to the container. It lists two optional notification
  secrets, each empty unless its GitHub secret is set (see the table below and [deploy.md](deploy.md)), so a legacy
  `SecretRef`, or a configuration-only database alert channel (below), must be exactly one of these keys:

  | Channel `SecretRef` | Container variable (`deploy/compose.yml`) | `.env` value | GitHub secret (optional) | Shape |
  |---|---|---|---|---|
  | `Notifications:TelegramBotToken` | `Notifications__TelegramBotToken` | `TELEGRAM_BOT_TOKEN` | `TELEGRAM_BOT_TOKEN` | `123456789:AA...` from @BotFather; the channel's `Target` is the chat id (`-100...`) or `@channelname` |
  | `Notifications:DiscordWebhookUrl` | `Notifications__DiscordWebhookUrl` | `DISCORD_WEBHOOK_URL` | `DISCORD_WEBHOOK_URL` | `https://discord.com/api/webhooks/<id>/<token>`; no `Target` |

  The deploy job writes the secrets into `/opt/sideload/.env` (refusing a value of the wrong shape) and the next
  deploy recreates the container with them. With a secret unset the variable is empty and a channel that names it
  fails with `secret_missing` (recorded on the outbox row, never the secret). Another key needs both a compose line
  and a `.env` value, i.e. a change to `deploy/compose.yml` and the deploy job. A secret entered on the Notifications
  page needs neither.
- **Database outage alerts** (`Health:DatabaseAlerts:*`) do not depend on the database: the app probes it with
  `SELECT 1` every 30 s, declares an outage after 3 failed probes (about 90 s) and recovery after 2 good ones, and
  sends the messages directly, bypassing the outbox. Recipients are the channels listed in
  `Health:DatabaseAlerts:Channels` (configuration: a list of `{ Kind, SecretRef, Target }`, e.g.
  `Health__DatabaseAlerts__Channels__0__Kind=Telegram`,
  `Health__DatabaseAlerts__Channels__0__SecretRef=Notifications:TelegramBotToken`,
  `Health__DatabaseAlerts__Channels__0__Target=<chat id>`; entries without `Kind` or `SecretRef` are ignored) plus, by
  default (`UseDatabaseChannels`), the enabled admin-UI channels subscribed to incident events, from a copy cached
  while the database was up (refreshed every `ChannelRefreshMinutes`). `deploy/compose.yml` does not set
  `Health__DatabaseAlerts__Channels__*`, so in production database alerts reach the admin-UI channels through that
  cache, each with its own secret (the one stored on the Notifications page, or its legacy `SecretRef`); a
  configuration-only channel would need those three lines added to the compose `environment`. At most one message per channel per
  5 minutes (flapping coalesces), and a reminder every 6 hours while the outage lasts. With no channel at all, an
  outage is only visible as `/health/ready` 503 and the logs.
- `GET /metrics` (Prometheus text) is off by default (`Metrics:Enabled`); when on, only loopback and
  `Metrics:AllowedNetworks` may scrape it.

Manual checks remain useful after any change: `/health/ready`, `/api/v1/status` (its `commit` names the running
build), the admin overview, `df -h`, and the newest `BackupHistory` row.
