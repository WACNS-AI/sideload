# Runbooks

Spec §15. Sideload by WACNS. Every command is scoped to the `sideload` compose project. On the shared server **never**
run `docker system/image/volume/network prune`, never `docker compose down` without `-p sideload`, and never touch
`/opt/kingshot` or `/opt/ipabot`. After any change on the server, check the owner's live site:
`curl -fsS https://kingshot.wacns.com/healthz` must contain `"db":"ok"`; if it does not, stop and tell the owner.

```bash
# Used below. Run on the server (ssh ubuntu@<server>).
alias dc='sudo docker compose -p sideload -f /opt/sideload/compose.yml --env-file /opt/sideload/.env'
# The MySQL database inside the db container keeps its internal name "ipahub". SQL on stdin, as root, with the root
# password from /opt/sideload/.env (passed on stdin, never on a command line; deploy/backup.sh, db_root).
dbsql() { sudo bash -c '. /opt/sideload/backup.sh && load_env && db_root mysql ipahub'; }
```

The SQL helpers here and `backup.sh` sign in with `MYSQL_ROOT_PASSWORD` from `.env`, not with the value the db
container was created with (which only matters for a root password rotation, see "Credential leak").

Admin API calls below use `/api/v1/admin/...` (docs/api-contract.md); every mutation needs a `reason`, and cookie
sessions also need `X-CSRF-Token`. The admin UI does the same through buttons.

## Upstream outage

Symptoms: a source turns Degraded/Offline, fetch history shows timeouts/5xx/429.

1. Nothing to do for the catalog: the last good snapshot stays published (a failed or malformed fetch never replaces
   it; `IngestionService` keeps last-good data and `Catalog:AbsentGraceDays` protects listings for 7 days).
2. The scheduler backs off with jitter and honours `Retry-After`. Do not force refreshes in a loop: manual refreshes
   obey the same limits.
3. If the source stays Offline past the grace period, decide: keep (listings age out), disable
   (`PATCH /admin/sources/{id}`), or contact the publisher. Never retire on a single failure.

## Bad export (wrong or broken repository file)

Publication generations are immutable; the live one is a pointer (`/data/publications/current`).

1. Admin UI -> Publications -> pick the last good generation -> **Rollback** (or
   `POST /api/v1/admin/publications/{id}/rollback` with a reason). The pointer switch is atomic; clients get the old
   files on their next request.
2. The rollback **pins** that generation: automatic publishing is held, so the scheduler does not rebuild the bad
   export a minute later. Listings added or changed since then stay out of the exports while the pin holds. The pin is
   the setting `Publication:PinnedGeneration` (admin UI -> Settings, or `GET /admin/settings`; its value is the pinned
   publication id) and the Publications page shows it.
3. Find the cause (exporter change, bad source data), fix forward, then end the pin with either
   `POST /admin/publications/generate` (queues a publication of the fixed catalog and removes the pin) or
   `POST /admin/publications/unpin` (Publications page -> resume automatic publishing; also queues a publication).
   Both need a reason and are audited (`publication.generate`, `publication.unpin`).
4. Emergency takedown always wins over rollback:
   - A rollback **past a takedown is refused** (409): when a takedown, an exclusion or a source revocation (rights
     revoked or restricted, quarantine, block) was recorded after the requested generation was built, it cannot be
     restored. Pick a newer generation, or fix forward and generate.
   - A takedown, exclusion or source revocation recorded **while a generation is pinned releases the pin**: the
     scheduler publishes the live catalog at once, so the taken-down entry leaves the exports without anyone having
     to unpin (see "Emergency takedown").
   - A rollback is also refused while a publication is being generated (retry when it has finished) and for a
     generation that has been pruned (`Publication:KeepGenerations`).

## Bad deploy

Symptom: the deploy job fails at "app did not become healthy" (setup.sh already started the previous image again), or
the new version misbehaves after a successful deploy.

**Before rolling the image back to a build older than the unlisted-sources release, disable every Unlisted source.**
Builds before that release do not know the `Sources.Visibility` column (migration
`0160_unlisted_sources.sql`): they treat every approved source with rights `Permitted` as public, so an Unlisted source
would be published at their first publication, its name and apps included. A Disabled source is not published by any
build. Steps, with the current image still running:

1. Admin UI -> Sources -> Visibility filter **Unlisted** -> select every source (every page) -> bulk **Disable** ->
   Preview -> apply, with a reason such as "image rollback". Or by API: list them with
   `GET /api/v1/admin/sources?visibility=Unlisted&limit=200` (follow `nextCursor`), then
   `POST /api/v1/admin/sources/bulk` with `{ "ids": [...], "action": "disable", "reason": "image rollback", "preview": false }`.
   Setting their rights to something other than `Permitted` works too.
2. Check that the list `GET /api/v1/admin/sources?visibility=Unlisted&status=Active` (and `Degraded`, `Offline`) is
   empty, then roll back.
3. Their private feed addresses answer 404 while they are disabled (and the old build has no `/private` route at all).
   After rolling forward again to a build of this release or later, set them back to Active (bulk **Enable**; the
   audit entry of the disable shows each one's earlier status if it was not Active).
4. After rolling forward, check the placeholders. Applications, variants and versions an Unlisted source created carry
   `UnlistedOnly = 1` until a Listed source observes them. The old build ignores the flag: a Listed source that lists
   one of them while the old build runs fills in its data but leaves the flag set, so after rolling forward the new
   build hides that listing until the Listed source's document is applied again, and an unchanged upstream document
   never is. Find those sources, let their next fetch apply the document again, and refresh them:
   ```bash
   printf "SELECT DISTINCT vs.SourceId FROM VersionSources vs JOIN Sources s ON s.Id = vs.SourceId JOIN Versions ver ON ver.Id = vs.VersionId JOIN Variants v ON v.Id = ver.VariantId JOIN Applications a ON a.Id = v.ApplicationId WHERE s.Visibility = 'Listed' AND (a.UnlistedOnly = 1 OR v.UnlistedOnly = 1 OR ver.UnlistedOnly = 1);\n" | dbsql
   printf "DELETE FROM SourceParseState WHERE SourceId IN (<the ids above>);\n" | dbsql
   ```
   Then Admin UI -> Sources -> select them -> bulk **Refresh now**. Until then those listings are hidden, never
   published wrongly.

The automatic fallback of a failed deploy starts the image that ran before; once this release has been deployed, that
image knows the column, so the warning applies to a manual rollback to an older tag.

```bash
sudo /opt/sideload/rollback.sh                    # lists local images and the running tag
sudo /opt/sideload/rollback.sh sha-<previous 12>  # starts it; data kept; no migrations run
dc ps && curl -fsS https://sideload.wacns.com/health/ready
```

Or GitHub: Actions -> deploy -> Run workflow with `image_tag`. Then revert the bad commit on `main`.

Migrations are forward-only (`MigrationRunner` has no down step). Older code keeps working only while migrations are
backward compatible (add columns/tables first, remove later). If a migration damaged data, restore the backup
`setup.sh` took right before it, `sideload-YYYYMMDD-HHMMSS-predeploy-sha-<tag>.sql.gz[.enc]` (the tag is the image
that was being deployed; `/var/log/sideload-deploy.log` and `/var/log/sideload-backup.log` show the name), using the
next runbook. Pre-deploy backups are kept apart from the daily ones: the newest 10 and every one younger than 48 hours
survive, however many deploys run in a day.

## Database failure / restore

Symptoms: `/health/ready` returns 503 with `"db":"down"`; `dc ps` shows `db` restarting or unhealthy.

1. Look first: `dc logs --tail 100 db`, `df -h /var/lib/sideload-mysql`, `free -m`. A full disk or an OOM kill is fixed
   by freeing space (next runbook) and `dc up -d db`, not by a restore.
2. Restart once: `dc restart db`, wait for `healthy`, then `dc restart sideload-app`.
3. Restore only when the data is lost or corrupt. Check the backup first, then restore:

```bash
ls -l /opt/sideload/backups/                                  # newest last
sudo /opt/sideload/restore-drill.sh sideload-YYYYMMDD-HHMMSS.sql.gz[.enc]   # proves the file loads (result: Passed)

dc stop sideload-app                                           # no writes during the restore
sudo cp -a /opt/sideload/data/publications/generations "/opt/sideload/generations-before-restore-$(date -u +%Y%m%dT%H%M%SZ)"   # for step 4
sudo bash -c '
  set -euo pipefail
  . /opt/sideload/backup.sh          # functions only (plain_dump decrypts with BACKUP_PASSPHRASE from .env)
  load_env                           # also MYSQL_ROOT_PASSWORD, which db_root uses
  f=/opt/sideload/backups/sideload-YYYYMMDD-HHMMSS.sql.gz        # or .sql.gz.enc, or a -predeploy- one
  (cd /opt/sideload/backups && sha256sum -c "$(basename "$f").sha256")
  dump_complete "$f" || { echo "$f does not decrypt or is incomplete: nothing was dropped" >&2; exit 1; }
  printf "DROP DATABASE ipahub; CREATE DATABASE ipahub CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci;\n" | db_root mysql
  plain_dump "$f" | db_root mysql ipahub
'
```

   An encrypted backup made before the last `BACKUP_PASSPHRASE` rotation decrypts with `BACKUP_PASSPHRASE_PREVIOUS`
   (tried automatically when it is in `.env`). One from before an earlier rotation needs its passphrase from the
   password manager: in the block above, right after `load_env` (which would overwrite anything set before it), add
   `IFS= read -r -s -p "passphrase: " BACKUP_PASSPHRASE_PREVIOUS; export BACKUP_PASSPHRASE_PREVIOUS` (hidden input,
   never on the command line), and check the file first with
   `sudo /opt/sideload/restore-drill.sh --passphrase-stdin sideload-YYYYMMDD-HHMMSS.sql.gz.enc` (it asks for it).
   The drill's check does not cover what is typed in the block: `dump_complete` does. It decrypts and reads the whole
   file before the `DROP DATABASE`, so a mistyped passphrase, a wrong file or a truncated dump stops the block with the
   database untouched (start the app again with `dc start sideload-app`, or retry).

   Then bring the schema and the image together (the app never migrates on start). The app's own database user keeps
   its grant on `ipahub.*`.

   - **A migration damaged the data** and you restored the pre-deploy backup: do not migrate again. Start the image
     that dump belongs to, `sudo /opt/sideload/rollback.sh sha-<previous 12>` (it also writes that tag into `.env`),
     and fix the migration forward in a new deploy.
   - **Anything else** (lost or corrupt data, the image unchanged): apply the migrations the dump may lack (a
     pre-deploy dump is one deploy behind the image in `.env`), then start the app:

     ```bash
     dc run --rm --no-deps migrate
     dc up -d sideload-app       # only after the unlisted-sources check below
     ```

   **Before the app starts** (before `rollback.sh` in the first case, after `migrate` and before `dc up -d sideload-app`
   in the second), check the unlisted sources. The dump holds each source's visibility and private feed token as they
   were when it was made, and the audit rows of later changes are lost with it. A source made Unlisted after the dump
   is Listed again, and the app publishes it, name and apps included, on its first scheduler tick; an address rotated
   or revoked after the dump (a leaked one, for example) works again. Disabled sources are neither published nor served
   through `/private`, so disable the doubtful ones now and put them right once the app runs:

   ```bash
   # Every source the app would publish or serve once it starts, with its status (keep this list for step 4):
   printf "SELECT Id, Name, Status, Visibility, FeedTokenPrefix FROM Sources WHERE Status IN ('Active','Degraded','Offline') AND TrustState NOT IN ('Quarantined','Blocked') AND RightsState = 'Permitted' ORDER BY Visibility, Id;\n" | dbsql
   # The sources of the newest generation published before the restore (the ids in its "sources" array):
   ls -1 /opt/sideload/generations-before-restore-*/ | tail -n 3
   sudo less /opt/sideload/generations-before-restore-<time>/<newest generation>/sources.json
   # Disable every Listed source of the list above that is missing from that sources.json (it may have been made
   # Unlisted after the dump), and every Unlisted one unless you know its address was not rotated or revoked since:
   printf "UPDATE Sources SET Status = 'Disabled' WHERE Id IN (<ids>);\n" | dbsql
   ```

   A Listed source can also be missing from that file for other reasons (rights, trust or status changed after the
   dump, or it was approved after the newest generation); step 4 sorts them out. A schema from before the
   unlisted-sources release (migration `0160_unlisted_sources.sql`, for example a pre-deploy dump restored to undo that
   migration) has no `Visibility` or `FeedTokenPrefix` column: leave both out of the SELECT; every source in it is
   Listed, and an older image publishes every one of them (see "Bad deploy").

4. After the restore, first re-apply every takedown, exclusion, source revocation, **visibility change and private feed
   address rotation or revocation** made since the backup was taken, as soon as the app runs again (end of step 3):
   they are not in the dump, and neither are their audit rows or the
   reports that asked for them (the audit log and the report form both write to the same database). The app publishes
   from the restored catalog on its own: on its first scheduler tick when the generation live on disk is newer than
   the one the restored database names, otherwise once ingestion marks the catalog changed. Anything taken down after
   the dump is then public again until it is re-applied. Find them outside the
   database: the operator's own notes and correspondence, and the copy of the generations taken in step 3
   (`/opt/sideload/generations-before-restore-*`; the live directory is no help, because every publication prunes it to
   the newest `Publication:KeepGenerations` by name). An app or source in the generation built just before the dump
   but missing from a later one is a candidate to check: it was taken down or excluded, or its upstream dropped it.
   Redo other admin changes made since the dump (moderation, settings, users) by hand the same way. Delete the copy
   once done.

   For each source disabled in step 3: set it Unlisted if it was made Unlisted after the dump (admin UI -> Sources ->
   the source -> Edit -> Visibility; this queues the publication that drops it from the public files). For every
   Unlisted source whose address may have been rotated or revoked since the dump, **rotate** it (Owner; "Rotate
   address…") and send the new address to the people who should have it, or revoke it if nobody should; see "A private
   feed address leaked". Then set each one back to the status it had in the step 3 list (bulk **Enable** for Active).

   Everything ingested since the backup is fetched again by the normal schedule (sources keep their upstream URLs;
   conditional GETs simply miss). Trigger a publication (`POST /admin/publications/generate`) once the catalog has
   caught up. RPO is 24 h (daily backup) plus any deploy-time backups. There is no point-in-time
   recovery between two dumps: MySQL runs without a binary log ([deploy.md, Database settings](deploy.md#database-settings)).
5. If the data directory itself is unusable: `dc stop db`, move `/var/lib/sideload-mysql` aside (do not delete it),
   `sudo install -d -m 700 /var/lib/sideload-mysql`, `dc up -d db` (a fresh init with the passwords from `.env`), then
   step 3 without the DROP.

## Disk pressure

Thresholds (spec §3): act at 75%, stop non-essential work at 85%, emergency at 95%.

```bash
df -h / /var/lib/sideload-mysql /opt/sideload
sudo du -sh /opt/sideload/data/* /opt/sideload/backups /var/lib/sideload-mysql
sudo docker system df                      # read-only report; do NOT run any prune
```

In order, stopping when there is room again:

1. MySQL binary log files left from before the binary log was switched off
   ([deploy.md, Database settings](deploy.md#database-settings)); MySQL no longer removes them itself, nothing reads
   them, and they are often the largest item, so they go before anything that is still useful. Only when
   `sudo ls -l /var/lib/sideload-mysql/ | grep binlog` lists any, and only with the database stopped:

   ```bash
   printf "SELECT @@log_bin;\n" | dbsql              # must print 0: the binary log is off
   dc stop sideload-app db
   sudo sh -c 'rm -f /var/lib/sideload-mysql/binlog.[0-9]* /var/lib/sideload-mysql/binlog.index'
   dc start db && dc start sideload-app             # start, not up: the containers stay as they are
   ```
2. Old sideload images: `sudo docker image ls ghcr.io/wacns-ai/sideload`, then
   `sudo docker image rm ghcr.io/wacns-ai/sideload:<old tag>` (never the running one; deploys keep 3).
3. Backups: keep at least the newest two; delete older ones together with their `.sha256` and their
   `.keys.tar.gz[.enc]` (+ `.sha256`) companion (`backup.sh` retention: 7 daily + 4 weekly, pre-deploy dumps: newest
   10 and anything younger than 48 h). Make sure an off-site copy exists first if `RCLONE_REMOTE` is set.
4. Publication generations beyond the newest few under `/opt/sideload/data/publications/generations/` (never the one
   in `/opt/sideload/data/publications/current`, and not a generation you may still want to roll back to). Deleting
   them by hand frees the space at once. How many the app keeps (`Publication:KeepGenerations`, default 10) is set as
   described below the list.
5. Source snapshots under `/opt/sideload/data/snapshots/` are caches of upstream documents: they are refetched as needed,
   so old ones can be deleted by hand. How many the app keeps per source is `Storage:SnapshotsPerSource` (default 5).
6. Pause discovery/ingestion of new sources (disable them in the admin UI) until there is room.
7. Logs: delete the rotated `/var/log/sideload-*.log.*` files. Container logs are already capped (json-file,
   10 MB x 3). Do not vacuum the systemd journal: it is the whole server's, holding the other projects' and the
   system's history, and Sideload writes nothing there. Report its size (`journalctl --disk-usage`) to the owner instead.

Lowering `Publication:KeepGenerations` or `Storage:SnapshotsPerSource` so that less is kept from now on:

- **Today** both are configuration values (`src/IPAHub.Host/appsettings.json`), read at start-up, and
  `deploy/compose.yml` does not set them. A row with that key in admin UI -> Settings is stored but nothing reads it:
  do not use it for these two. Change the value in `appsettings.json` in the repository and deploy, or keep deleting
  by hand as in steps 4 and 5.
- **Once a release lists them in admin UI -> Settings** (runtime settings, read at each publication and fetch), lower
  them there instead (with a reason; audited); no deploy is needed. Check the Settings page of the running version
  (`/api/v1/status` names it) before relying on this.

Never delete `/opt/sideload/data/keys`: it is the Data Protection key ring (TOTP secrets, sign-in cookies).

Other projects' data on the server is the owner's call; report the numbers instead of deleting anything of theirs.

## VM loss

The server is a single failure domain. Recovery on a replacement server:

1. New VM with Docker + Compose plugin, user `ubuntu` with sudo, SSH key access. Update `DEPLOY_HOST` and
   `DEPLOY_SSH_HOST_KEY` (verify the new host key fingerprint out of band).
2. Run the deploy workflow (Run workflow on `main`). It creates `/opt/sideload`, a fresh empty database (the MySQL
   secrets still apply because the data directory is new) and starts the app.
3. Copy the newest off-site backup and its key archive into `/opt/sideload/backups/` (root, mode 600), e.g.
   `sudo rclone copy <RCLONE_REMOTE> /opt/sideload/backups/ --include 'sideload-YYYYMMDD-HHMMSS*'`, then
   `dc stop sideload-app` and restore the database with the "Database failure / restore" steps, up to and including
   `dc run --rm --no-deps migrate` (the image the deploy just started may be newer than the dump), but do not start the
   app yet. The backup passphrase reaches the new server through the `BACKUP_PASSPHRASE` secret; to decrypt
   somewhere else, use the copy in your password manager.
4. **Restore the Data Protection key ring of the same backup before the app starts.** The TOTP secrets in the database
   are encrypted with it: with the new, empty key ring the new server generated, every MFA user (the owner included)
   fails the second factor and gets locked out. The sign-in cookies issued before are also only valid with it.

   ```bash
   sudo bash -c '
     set -euo pipefail
     . /opt/sideload/backup.sh       # functions only
     load_env
     restore_keys sideload-YYYYMMDD-HHMMSS.sql.gz.enc   # the dump just restored; moves the new empty ring aside
   '
   dc up -d sideload-app
   ```

   The key archive is copied off-site only when it is encrypted (`BACKUP_PASSPHRASE` set). Without a passphrase it
   exists only on the old server. Then MFA has to be switched off for every user, who enrol again after signing in
   with their password:

   ```bash
   printf 'UPDATE Users SET MfaEnabled = 0, TotpSecret = NULL, TotpPendingSecret = NULL, TotpLastStep = NULL, FailedLogins = 0, LockedUntil = NULL WHERE MfaEnabled = 1 OR TotpPendingSecret IS NOT NULL;\n' | dbsql
   ```
   A user who tried the second factor before that, and whose network got locked, is unlocked with the "Locked out of
   the admin UI" steps below.
5. Publications and snapshots regenerate from the database and the sources; no other file restore is needed.
6. The Cloudflare tunnel follows automatically (the token is the same); no DNS change.

Without `RCLONE_REMOTE` the only backups were on the lost VM: configure off-site backups (and `BACKUP_PASSPHRASE`, so
the key ring goes off-site too) before relying on this.

## Compromised source

Symptoms: a source starts serving malicious or misleading metadata, hijacked download URLs, or the publisher reports a
compromise.

1. Quarantine it immediately: admin UI -> Sources -> Quarantine (or `POST /api/v1/admin/sources/bulk` with action
   `quarantine`). Quarantined sources are excluded from every export (`PublicationPolicy`).
2. Generate a new publication right away (`POST /admin/publications/generate`) so the exports drop its entries; do
   not roll back to a generation that still contains them.
3. Review what it changed: fetch history and snapshots (`/admin/sources/{id}/history`), affected listings, the audit
   log (`/admin/audit`).
4. Set its rights/trust state (`Revoked` / blocked) if it should not return; record the reason.
5. If it was a discovery parent, review the candidates it produced.

## Locked out of the admin UI

Symptoms: sign-in answers "invalid credentials" although the password is right; the app log has
`Login refused for user <id>: the client network is locked until ...` or `... needs MFA until ...` (user id only, never
the address or the password).

How the lockout works (`src/IPAHub.Infrastructure/Identity/LockoutPolicy.cs`): it is per account **and client network**
(IPv4 /24, IPv6 /64). After 5 consecutive failures from one network that network is locked out of that account for
15 minutes, doubling with each further failure up to 24 hours; other networks are unaffected. 20 failures across all
networks within 24 hours also restrict the account for 24 hours: a network that has failed recently and has not signed
in successfully within 90 days then needs the password plus an MFA code (an account without MFA cannot sign in from
it). Every counter restarts 24 hours after its last failure.

1. Usually nothing is needed: sign in from another network (for example a phone hotspot), or wait for the lock to
   expire. Another Owner can also reset the password in the admin UI, which clears the counters.
2. When nobody who could help can sign in (typically the only Owner), unlock the account from the server. It works
   whether `sideload-app` is running or not; the arguments replace the migrate service's `--migrate`, so nothing is
   migrated and no web server starts:

   ```bash
   dc run --rm --no-deps migrate --unlock-user owner    # the account's user name; case-insensitive
   echo $?                                               # 0 unlocked; 1 no such user (or the database is unreachable: see the log line); 2 name missing
   ```

   It clears `Users.FailedLogins`, `LockedUntil` and `LastFailedLoginAt` and deletes every `LoginThrottles` row of that
   user (every network's counters and locks, and with them the "known network" marks), in one transaction with an
   audit entry: action `user.unlock`, actor `cli`, before/after counts (`/admin/audit?action=user.unlock`). It does not
   enable a disabled account and does not touch the password, MFA or existing sessions.
3. Then find out why. If the failures were not yours, someone is guessing the password: change it, turn MFA on, and
   check `/admin/audit` and the "Credential leak" table below.

A lost password is not a lockout: see "User lost their password" below. When no Owner account exists at all, the next
start re-arms the `owner` account with `ADMIN_INITIAL_PASSWORD` (`AdminBootstrapOptions`).

## User lost their password

Any signed-in user changes their own password under **Your account** in the admin UI (`POST /api/v1/auth/password`:
current password, new password and, with MFA on, a current code). Their other sessions end within a minute; the session
they changed it from stays signed in. A wrong current password counts toward the sign-in lockout like a failed sign-in.

When someone has lost theirs:

1. Confirm who is asking through a channel you trust (not the ticket or chat the request came from).
2. An Owner opens **Users and API keys**, chooses **Reset password…** for that user, enters a temporary password and a
   reason (`PATCH /api/v1/admin/users/{id}` with `newPassword`). Their sessions end, their sign-in locks are cleared and
   the user is marked **Must change password**.
3. Give them the temporary password privately. At their next sign-in they land on **Your account** with "Choose a new
   password to continue"; until they choose their own, every other admin call answers 403 `password_change_required`.
4. Check `/admin/audit?action=user.` for `user.update` (the reset) and `user.password_changed` (their own change).

New users created by an Owner are marked the same way. An Owner resetting their **own** password through the users
page is not asked to change it again (use Your account instead: it does not end your own session). The bootstrap
`owner` account is never marked, since whoever set `ADMIN_INITIAL_PASSWORD` already knows it. If the user also lost
their authenticator, reset their MFA too ("Lost authenticator or lost key ring", step 1).

## Lost authenticator or lost key ring

Symptoms: a user with MFA cannot produce a valid code (phone lost or reset), or every MFA user fails the second factor
after the Data Protection key ring (`/opt/sideload/data/keys`) was lost and could not be restored (see "VM loss"):
the TOTP secrets in the database are encrypted with that ring and cannot be read without it. Sign-in answers
`invalid_code`; repeated attempts lead to the lockout above.

1. **Another Owner can sign in**: admin UI -> Users -> the user -> reset MFA, or
   `POST /api/v1/admin/users/{id}/mfa/reset` with `{ "reason": "..." }` (204). It turns MFA off, clears the active and
   pending TOTP secrets and rotates the user's security stamp (all their sessions end); audited `user.mfa.reset`. Nobody
   can reset their own MFA this way (409; with a working code use `/auth/mfa/disable`). The user signs in with the
   password and enrols again (`/auth/mfa/setup` with the password, then `/auth/mfa/enable` with the password and a
   code). If their network was locked meanwhile, unlock it as in "Locked out of the admin UI".
2. **No Owner can sign in** (typically the only Owner lost the authenticator, or the key ring is gone): recover through
   the owner bootstrap. When no account holds the Owner role, the next start re-arms the account named `owner` with
   the current `ADMIN_INITIAL_PASSWORD` and **clears its MFA** (MFA off, TOTP secrets cleared, failure counters and
   locks reset, new security stamp).

   ```bash
   # 1. Remove every Owner role row (roles are stored by name). Note who held it, to grant it back afterwards.
   printf "SELECT u.Id, u.UserName FROM Users u JOIN UserRoles r ON r.UserId = u.Id WHERE r.Role = 'Owner';\n" | dbsql
   printf "DELETE FROM UserRoles WHERE Role = 'Owner';\n" | dbsql
   # 2. Restart the app: the start-up task finds no Owner and re-arms "owner" from Admin__InitialPassword.
   dc restart sideload-app
   dc logs --since 5m sideload-app | grep -i 'owner'     # "Created the initial Owner account 'owner' ..."
   ```

   `Admin__InitialPassword` comes from `ADMIN_INITIAL_PASSWORD` in `/opt/sideload/.env` (the GitHub secret). If you no
   longer know it, set a new secret (at least 12 characters) and run the deploy workflow instead of the restart: it
   rewrites `.env` and recreates the container with the new value, and the same start-up task re-arms `owner`.
   Then sign in as `owner` with that password, change the password at once, enrol MFA again, and give the Owner role
   back to the accounts listed in step 1 (admin UI -> Users).

   Side effects while no account is an Owner: every API key stops authenticating (a key works only while its creator
   is an Owner) until its creator is an Owner again. Only the account named `owner` is re-armed; when the lost Owner
   had another name, the bootstrap creates (or re-arms) `owner` beside it, and that account's MFA is then reset by
   `owner` through step 1. With a lost key ring, every other MFA user needs the reset of step 1 too (or the bulk
   `UPDATE` in "VM loss", step 4).
3. **Locked out, MFA intact** (too many failures, the code still works): this is not an MFA problem; use
   `--unlock-user` from "Locked out of the admin UI".

## Credential leak

Rotate the leaked secret, then look for misuse (audit log, `/var/log/auth.log`, GitHub audit log).

| Leaked | Rotate |
|---|---|
| `DEPLOY_SSH_KEY` | Shared with the other projects: tell the owner. New key pair, add the public key to `~ubuntu/.ssh/authorized_keys`, remove the old one, update the secret in every repository that uses it. |
| `TUNNEL_TOKEN` | Cloudflare -> Tunnels -> sideload -> refresh/rotate the token; update the secret (`pwsh scripts/Set-TunnelToken.ps1`); redeploy. |
| `MYSQL_PASSWORD` | `printf "ALTER USER 'ipahub'@'%%' IDENTIFIED BY '<new>';\n" \| dbsql`, update the secret (letters and digits), redeploy. |
| `MYSQL_ROOT_PASSWORD` | In one sitting, so the daily 03:30 UTC backup does not fall in between: 1. `dc exec db sh -c 'mysql -uroot -p'` (type the old one), `ALTER USER 'root'@'%' IDENTIFIED BY '<new>'; ALTER USER 'root'@'localhost' IDENTIFIED BY '<new>';` 2. update the secret (letters and digits). 3. Redeploy: the deploy job writes the new value into `.env`; `backup.sh` signs in with `.env`'s value, so the pre-deploy backup works, and `setup.sh`'s `compose up -d db` then recreates the db container with the new value in its environment (no data change). 4. Check: `dc exec -T db printenv MYSQL_ROOT_PASSWORD \| sudo sh -c '. /opt/sideload/.env; read -r v; [ "$v" = "$MYSQL_ROOT_PASSWORD" ] && echo same \|\| echo differs'` says `same` (no value is printed). If it says `differs` (the deploy stopped before "start db"), run `dc up -d --no-deps db` once `.env` holds the new value, wait for `healthy`, and deploy again. |
| `ADMIN_INITIAL_PASSWORD` | Only used on the first start: change the owner's password under Your account in the admin UI and replace the secret. |
| `BACKUP_PASSPHRASE` | Set the old value as the secret `BACKUP_PASSPHRASE_PREVIOUS` (`gh secret set BACKUP_PASSPHRASE_PREVIOUS`, value from the password manager on the prompt), then the new `BACKUP_PASSPHRASE`, and redeploy. New backups use the new one; restores, `restore-drill.sh` and `restore_keys` try the previous one when the new one does not decrypt a file, so older backups stay restorable until they age out (about a month). Keep every old passphrase in the password manager (also off-site copies may outlive the server's retention); a backup from before an earlier rotation is decrypted as in "Database failure / restore". If the old passphrase itself leaked, the backups made with it are exposed: delete them (and their off-site copies) once newer ones exist. |
| Admin password / API key | Your own password: change it under Your account (ends your other sessions). Someone else's: an Owner resets it (they must choose a new one at next sign-in). Revoke a key with `POST /admin/apikeys/{id}/revoke`; check `/admin/audit`. Revoke a leaked key with `POST /admin/apikeys/{id}/revoke` and check `/admin/audit`. |
| `GITHUB_TOKEN` | Short-lived per job; nothing to rotate. |

MySQL applies `MYSQL_*` environment values only when the data directory is first created: changing the secret alone
does not change a password, which is why the `ALTER USER` comes first. A secret that differs from the real password
breaks things: for `MYSQL_PASSWORD` the app can no longer connect; for `MYSQL_ROOT_PASSWORD` every backup fails
(`backup.sh` and the SQL helpers sign in with the `.env` value), so the daily backup fails and every deploy stops at
its pre-deploy backup until the two match again.

## A private feed address leaked

An address `https://sideload.wacns.com/private/ihf_.../<installer>.json` of an Unlisted source reached someone who
should not have it (posted publicly, forwarded, a device lost).

1. Rotate the token at once: admin UI -> Sources -> the source -> "Private feed" section -> **Rotate** ("Rotate address…", Owner only; reason
   and confirmation), or `POST /api/v1/admin/sources/{id}/feed-token` with a reason from an Owner's signed-in session
   (no API key can do it). The old address answers 404 from the next request, for every installer.
2. Copy the new addresses from the one-time block and send them privately to the people who should keep access. They
   must delete the old entry in their installer **first** and then add the new address: Feather and KSign refuse the
   new one ("Repository already added.") while the old entry exists, because the repository identifier does not
   change with the token; AltStore, SideStore and LiveContainer would otherwise keep the old entry, failing.
3. If nobody should have access for now, **Revoke** instead (`POST /api/v1/admin/sources/{id}/feed-token/revoke`,
   Operator or Owner).
4. The audit log records `source.feed_token.rotate` or `.revoke` with the token prefix only. The token is never in
   the application's logs; Cloudflare's own request logs, outside the application, do contain full paths.
5. Know what rotation cannot do. There is one token per source, so rotation stops the address for everyone, and it is
   the only control. Devices that already read the feed can keep the app list they last read (AltStore keeps it after
   the address answers 404, SideStore probably too, and LiveContainer keeps the last file on disk); its download links
   are the upstream ones. Installers show and
   copy the address, store it, and some send it to their vendor (docs/compatibility.md, "Private feeds"), so a leak
   is likely to recur if the same people get the new address the same way.
6. If the source's content must not be seen at all any more, follow "Emergency takedown" too: a takedown removes the
   entries from the private feed at its next request as well.
7. A database restore brings back the token the source had when the dump was made, so a rotated or revoked address
   works again. After any restore, rotate again as "Database failure / restore" (steps 3 and 4) describes.

## Emergency takedown

A rights holder, the publisher or the owner asks for an entry or a source to be removed now.

1. Moderation: admin UI -> Catalog -> the listing or variant -> takedown, with the request as reason
   (`POST /api/v1/admin/catalog/moderate`). For a whole source: set its rights state to `Revoked` and quarantine it.
2. Publish immediately: `POST /api/v1/admin/publications/generate`. Takedowns override grace periods and rollback
   eligibility: a rollback to a generation built before the takedown is refused (409), and a rollback pin that holds
   such a generation is released by the takedown itself (the scheduler then publishes at once).
3. Once the new generation is live, `/g/{generation}/...` refuses every generation created before the takedown (404),
   for listing takedowns/exclusions and for source-level revocation (rights revoked or restricted, quarantine, block).
   Older generation folders stay on disk for rollback only; delete them
   (`/opt/sideload/data/publications/generations/<gen>`, never the current one) if the request requires the data gone.
4. Cloudflare may cache public JSON for up to the `/g/` max-age (5 minutes by default): purge the affected URLs
   (Cloudflare dashboard -> Caching -> Purge by URL) if that is too long.
5. Record the request, the action and the time (the audit log records the admin action); answer the requester.

For almost every source Sideload never hosted the binary; the upstream link simply disappears from every export. A file of a
Telegram channel is stored by us: after a takedown (not an exclusion) its link stops at once, and the copy is deleted within about a minute. Check
**Telegram** -> **Files** in the admin site: the file must say *Not copied*. If it still says *Stored*, read the error beside
it; a copy can also be deleted by hand, in the Cloudflare dashboard or in the account's channel "Sideload storage" ([ADR 0016](adr/0016-telegram-channels.md)).
