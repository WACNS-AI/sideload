# Deploying Sideload by WACNS

Sideload by WACNS (the code keeps its internal `IPAHub.*` project names) runs on the owner's existing Oracle Cloud
server (Always Free VM.Standard.A1.Flex: 2 arm64 OCPU, 12 GB RAM, 96 GB disk, Ubuntu 24.04, Docker with Compose v2;
facts checked read-only on 2026-12-17). Only SSH (22) is open; web traffic arrives through Cloudflare tunnels. The
public address is `https://sideload.wacns.com`.

**The server is shared.** It already runs the compose projects `kingshot` (`/opt/kingshot`, the live site
`kingshot.wacns.com`, its own MySQL, cloudflared and an idle-floor memory holder) and `ipabot` (`/opt/ipabot`).
Sideload is a third, separate compose project:

| | Sideload uses | never touches |
|---|---|---|
| Folder | `/opt/sideload` (compose file, scripts, `.env`, `data/`, `backups/`) | `/opt/kingshot`, `/opt/ipabot` |
| Database files | `/var/lib/sideload-mysql` | `/var/lib/kingshot-mysql` |
| Compose project | `sideload` (every command has `-p sideload`) | `kingshot`, `ipabot` |
| Network | `sideload`, `172.31.250.0/24` (kingshot uses `172.30.0.0/24`) | other networks |
| Images removed | old `ghcr.io/wacns-ai/sideload` tags only (newest 3 kept) | anything else; never `docker system/image/volume/network prune` |
| Cron / logs | `/etc/cron.d/sideload-*`, `/var/log/sideload-*.log`, `/etc/logrotate.d/sideload` | other files |
| Tunnel | its own Cloudflare tunnel and token | kingshot's tunnel |

Two interactions with the other projects to know about:

- The kingshot deploy runs `docker image prune -f`, which deletes **untagged** images server-wide. Sideload images are
  always tagged (`sha-<commit>`), so they survive; a rollback to an image that was pruned simply pulls it again.
- kingshot's self-heal cron restarts, every minute, any container that is `unhealthy` and carries the compose service
  label `app` (or `app-staging`), in **any** project and including one-off containers. That is why no Sideload service
  is called `app`: the app service is `sideload-app` (with the network alias `app`, so the tunnel target
  `http://app:8080` still works), and migrations run in a separate `migrate` one-off that has no health check at all.
  An earlier layout named the service `app` and ran migrations as `compose run app --migrate`; that one-off inherited
  the image's health check, turned `unhealthy` after about 3.5 minutes (it never starts Kestrel), and a long migration
  could have been restarted by kingshot's cron in the middle of its DDL. `scripts/lint-deploy.sh` now refuses a service
  named `app` or `app-staging`.

## What runs

`deploy/compose.yml`, project `sideload`, no published ports:

| Service | Image | Limits | Notes |
|---|---|---|---|
| `db` | `mysql:8.0.44@sha256:9c3380ea…` (or the `MYSQL_IMAGE` variable) | 768 MiB, cpu_shares 256 | utf8mb4, buffer pool 256M, `max_connections=60`, performance_schema off, **no binary log** (`--skip-log-bin`, see "Database settings"), data in `/var/lib/sideload-mysql`; database and user keep the internal name `ipahub` |
| `sideload-app` | `ghcr.io/wacns-ai/sideload:sha-<12>` | 3 GiB (or the `APP_MEMORY_LIMIT` variable), 1.0 CPU, cpu_shares 256, 512 pids | network alias `app`; read-only root, tmpfs `/tmp`, `/opt/sideload/data:/data`, no capabilities, no-new-privileges, non-root uid 1654; `Database__MigrateOnStart=false` |
| `migrate` | same image | same | profile `migrate` (never started by `up`); `command: --migrate`; health check disabled; run only by `setup.sh` after the pre-migration backup |
| `cloudflared` | `cloudflare/cloudflared:2026.10.4@sha256:c6c7ae1d…` (or the `CLOUDFLARED_TAG` variable) | 128 MiB, cpu_shares 256 | `tunnel --no-autoupdate run` with this project's own `TUNNEL_TOKEN` |

`cpu_shares 256` (default 1024) means the owner's live site wins when the CPU is contended; it has no effect while the
machine is idle. Container logs are capped (json-file, 10 MB x 3).

The app image runs as the aspnet image's non-root `app` user, uid **1654** (`APP_UID` in the .NET 8 and later aspnet
images). `deploy/setup.sh` creates `/opt/sideload/data` owned by 1654 so the app can write publications, snapshots and
its Data Protection key ring (`/opt/sideload/data/keys`) there while its root filesystem is read-only.

The app never migrates the database on start (`Database__MigrateOnStart=false` in compose): only the `migrate` one-off
does, and only `setup.sh` runs it, after a backup. A container that a person or a restart brings up can therefore never
apply migrations without a backup.

The image's base images are pinned by digest (`Dockerfile`), so are the default MySQL and cloudflared images in
`deploy/compose.yml` (tag and digest, e.g. `mysql:8.0.44@sha256:<digest>`; the digest is the multi-arch index, which
covers linux/arm64; resolved with the Docker Hub registry API) and the MySQL service of both workflows, and every GitHub
Action by full commit SHA (the release is in the comment next to it). `scripts/lint-deploy.sh` refuses a tag alone in
any of these places; bump digest/SHA and tag/comment together. `DEFAULT_MYSQL_IMAGE` in `deploy/setup.sh` must be the
same string as the compose default (`scripts/lint-deploy.sh` and `scripts/test-deploy.sh` check). To find a digest:

```bash
repo=library/mysql tag=8.0.44   # or repo=cloudflare/cloudflared tag=2026.10.4
token=$(curl -fsS "https://auth.docker.io/token?service=registry.docker.io&scope=repository:$repo:pull" | jq -r .token)
curl -fsSI -H "Authorization: Bearer $token" \
  -H 'Accept: application/vnd.oci.image.index.v1+json,application/vnd.docker.distribution.manifest.list.v2+json' \
  "https://registry-1.docker.io/v2/$repo/manifests/$tag" | grep -i docker-content-digest
```

### Database settings

MySQL 8 turns the **binary log** on by default: every change in row format with full before and after images, kept
for 30 days. Sideload switches it off (`--skip-log-bin` in `deploy/compose.yml`, also for the restore drill's
throwaway server):

- There is no replica, and nothing reads the binary log: it exists only for replication and point-in-time recovery.
- Ingestion rewrites every version row of a source whenever its document changes; with full row images that would be
  gigabytes a day, kept for 30 days in `/var/lib/sideload-mysql` on a disk shared with the owner's other projects.
- Recovery relies on the backups instead: the daily `mysqldump` at 03:30 UTC and the dump `setup.sh` takes before
  every deploy's migrations. The recovery point is therefore the newest dump (RPO 24 hours, the spec's target), not
  any moment in between; data ingested since then is fetched again from the sources by the normal schedule
  ([runbooks.md, Database failure / restore](runbooks.md#database-failure--restore)). Admin changes made since then
  (takedowns, moderation, settings, users) are lost together with their audit rows, which live in the same database,
  and must be re-applied from records kept outside it (step 4 of that runbook). Point-in-time replay is not
  possible. If that is ever needed, enable the log with a short retention instead
  (`--binlog-expire-logs-seconds=172800 --binlog-row-image=MINIMAL`) and back up the binary log files as well.

Binary log files written before it was switched off (`binlog.000001`, ... and `binlog.index`) are not removed by
MySQL once the log is off (`PURGE BINARY LOGS` and the expiry no longer run), and they can be the largest thing in
`/var/lib/sideload-mysql` (up to 30 days of full row images).

**One-time step after the first deploy with `--skip-log-bin`:** once that deploy has succeeded, delete the leftover
files, with the database stopped, exactly as in step 1 of [runbooks.md, Disk pressure](runbooks.md#disk-pressure)
(check `SELECT @@log_bin` prints 0 first). A server set up after this change never had them; later deploys need nothing.

## One-time setup

### 1. Cloudflare tunnel and public hostname

Sideload has its **own** tunnel (not kingshot's), so its token can be rotated or revoked on its own.

1. Cloudflare dashboard -> Zero Trust -> Networks -> Tunnels -> **Create a tunnel** -> type **Cloudflared**.
   Name it `sideload`.
2. On the "Install connector" page choose **Docker**. Do not run the shown command; the compose file runs cloudflared.
   Store the token as the `TUNNEL_TOKEN` secret: on Windows, `pwsh scripts/Set-TunnelToken.ps1` takes the whole pasted
   command (hidden input), finds the token in it and stores it in `WACNS-AI/sideload`; otherwise copy the long string
   after `--token` into `scripts/new-secrets.sh` (step 3).
3. **Public hostname**: subdomain `sideload` on `wacns.com` (giving `https://sideload.wacns.com`), service type
   **HTTP**, URL **`app:8080`** (that is, `http://app:8080`: `app` is the network alias of the `sideload-app` service).
4. Optional: Cloudflare Access in front of `/admin*` for a second factor at the edge.

### 2. GitHub repository

The repository is `WACNS-AI/sideload` (public). Images go to `ghcr.io/wacns-ai/sideload`.

- Settings -> Environments: **`production`** (the deploy job runs in it), with deployments limited to `main`. Add
  required reviewers if you want a manual approval before every deploy.
- Settings -> Branches: protect `main` (pull requests only; require the `ci` checks).
- After the first image push, Packages -> `sideload` -> settings: either make the package public, or keep it private;
  the deploy job hands the server a short-lived read token either way.

### 3. Secrets and variables

Set them as **repository** secrets/variables (the `gate` job, which decides whether to deploy, cannot see
environment secrets). `bash scripts/new-secrets.sh --help` sets most of them without showing any value.

| Name | Kind | Required | What |
|---|---|---|---|
| `DEPLOY_HOST` | secret | yes (deploy skipped while empty) | Server address. The same value the owner's other projects use. |
| `DEPLOY_SSH_KEY` | secret | yes | Private SSH key for user `ubuntu` (the same deploy key the other projects use). |
| `DEPLOY_SSH_HOST_KEY` | secret | yes | The server's host key: a known_hosts line or a bare `ssh-ed25519 AAAA...` key. Verify the fingerprint independently (Oracle console serial connection, or the value the other projects already use). |
| `MYSQL_ROOT_PASSWORD` | secret | yes | 16-128 letters and digits. Applied by MySQL only when the database is first created; `backup.sh` and the runbooks' SQL helpers sign in with the value in `.env`. To rotate it, see [runbooks.md, Credential leak](runbooks.md#credential-leak). |
| `MYSQL_PASSWORD` | secret | yes | Same rules; the app's database user `ipahub`. |
| `ADMIN_INITIAL_PASSWORD` | secret | yes | At least 12 characters. Creates the owner account on the first start; you sign in with it, then change it. |
| `TUNNEL_TOKEN` | secret | yes | From step 1. |
| `BACKUP_PASSPHRASE` | secret | no, but strongly advised | When set, backups (dumps and key ring archives) are encrypted (AES-256-CBC, PBKDF2), and the key ring archive is copied off-site too. Keep a copy in your password manager. |
| `BACKUP_PASSPHRASE_PREVIOUS` | secret | no | Only after a rotation of `BACKUP_PASSPHRASE`: the passphrase before it. Restores, the restore drill and the key ring restore try it when the current one does not decrypt a backup, so backups made before the rotation stay restorable until they age out (about a month). Also valid without `BACKUP_PASSPHRASE` (encryption turned off): new backups are then plain and the older encrypted ones still decrypt with it; the deploy only prints a notice. See [runbooks.md, Credential leak](runbooks.md#credential-leak). |
| `TELEGRAM_BOT_TOKEN` | secret | no | Telegram bot token (`123456789:AA...` from @BotFather). Written into `.env` and passed to the app as `Notifications__TelegramBotToken`: notification channels (and database outage alerts) whose `SecretRef` is `Notifications:TelegramBotToken` deliver with it ([operations.md](operations.md#monitoring)). Empty when unset. |
| `DISCORD_WEBHOOK_URL` | secret | no | Discord webhook URL (`https://discord.com/api/webhooks/<id>/<token>`, without a query string). Passed to the app as `Notifications__DiscordWebhookUrl` for channels whose `SecretRef` is `Notifications:DiscordWebhookUrl`. Empty when unset. |
| `PUBLIC_BASE_URL` | variable | yes | `https://sideload.wacns.com` (no trailing slash). Written into every export. |
| `RCLONE_REMOTE` | variable | no | Off-site backup target such as `r2:sideload-backups` (rclone must be installed and configured for root on the server). |
| `SIDELOAD_SUBNET` | variable | no | Overrides `172.31.250.0/24` if that ever collides with another Docker network. |
| `CLOUDFLARED_TAG` | variable | no | Overrides the pinned cloudflared release: `2026.11.0`, or pinned `2026.11.0@sha256:<digest>` (preferred). |
| `MYSQL_IMAGE` | variable | no | Moves MySQL forward, e.g. `mysql:8.4.7@sha256:<digest>` (an exact version, the digest optional but preferred). See "Upgrading MySQL". |
| `APP_MEMORY_LIMIT` | variable | no | Memory limit of the app container, `1g` to `6g`; default `3g`. Takes effect at the next deploy. See [operations.md, Memory budget](operations.md#memory-budget). |
| `DEPLOY_USER` | variable | no | SSH user, default `ubuntu`. |

Example (from a PC that already deploys the other projects; the key path and host are yours):

```bash
bash scripts/new-secrets.sh --public-url https://sideload.wacns.com \
  --deploy-key ~/.ssh/<the-deploy-key> --host <server-address>
# prompts (hidden) for ADMIN_INITIAL_PASSWORD and TUNNEL_TOKEN; generates the two MySQL passwords
bash scripts/new-secrets.sh --backup-passphrase   # optional, later
```

The script never overwrites an existing secret and prints only names.

The optional notification secrets (`TELEGRAM_BOT_TOKEN`, `DISCORD_WEBHOOK_URL`) are not handled by the script: set them
with `gh secret set TELEGRAM_BOT_TOKEN` / `gh secret set DISCORD_WEBHOOK_URL` (the value is read from the prompt or
stdin, never from the command line) and deploy. The deploy job refuses a value that does not look like a bot token or
a `https://discord.com/api/webhooks/...` URL, writes it into `.env`, and `deploy/compose.yml` hands it to the app.
Deleting the secret and deploying again removes it. A notification channel then refers to it by key, never by value
(docs/operations.md, "Monitoring").

## First deploy

Merge to `main` (or run the **deploy** workflow by hand). The workflow:

1. `gate`: picks the tag `sha-<first 12 of the commit>` and checks that `DEPLOY_HOST` is set.
2. `test`: build and all tests against a MySQL 8.0 service, the vulnerable-package gate
   (`scripts/ci/vulnerable-packages.sh`: a High or Critical advisory on any NuGet package, direct or transitive, fails
   the run, as in `ci.yml`), plus the deploy scripts' tests and lint.
3. `build`: `linux/arm64` image pushed to `ghcr.io/wacns-ai/sideload:sha-<12>` (no provenance/SBOM attestations: the
   server's containerd failed on attestation blobs in another project).
4. `deploy` (environment `production`, `main` only): SSH with the pinned host key; copies `compose.yml`, `setup.sh`,
   `backup.sh`, `restore-drill.sh`, `rollback.sh` into `/opt/sideload` (root-owned) with `sudo install ... /dev/stdin`;
   pipes the secrets and variables into `sudo /opt/sideload/setup.sh --install-env`, which writes
   `/opt/sideload/.env` (root, mode 600) but **keeps the `IMAGE_TAG` already there**; runs
   `sudo /opt/sideload/setup.sh sha-<12>` with the job's short-lived registry token on stdin; then checks the public
   address (a warning only, so a missing hostname does not fail a healthy deploy); always deletes the key.

`deploy/setup.sh` on the server: checks the tag (`^sha-[0-9a-f]{7,40}$`) and that the machine is aarch64; logs in to
ghcr.io with a throwaway Docker config (root's own `~/.docker` is untouched); creates `/opt/sideload/data` (uid 1654),
`/opt/sideload/backups` and `/var/lib/sideload-mysql`; refuses a subnet that overlaps another Docker network; pulls the
three images one at a time, using the new tag for its own commands only (`.env` keeps the running tag); refuses a
`MYSQL_IMAGE` older than the one the db container runs; **if the database already existed, takes a backup from the
running db container (before it is recreated on a new MySQL image and before any migration) and stops if it fails**;
starts `db`; runs migrations (`docker compose -p sideload run --rm --no-deps migrate`); only then writes the new
`IMAGE_TAG` into `.env`; `up -d --remove-orphans`; waits up to 5 minutes for `sideload-app` to be healthy (if it is not,
or if `up` itself fails, it puts the previous tag back into `.env`, starts the previous image again and fails); installs
the cron jobs; removes old sideload images (newest 3 kept); finally checks that `https://kingshot.wacns.com/healthz`
still reports `"db":"ok"`. If it does not, setup exits **2** and says to tell the owner; it never tries to fix the other
site.

What a deploy that stops early leaves behind:

- **The running app is unchanged** when the deploy stops before its migrations succeeded (failed pull, refused MySQL
  change, failed backup, failed migration): its container is not touched.
- **`IMAGE_TAG` in `.env` still names the running image**: `setup.sh` writes the new tag only after that image's
  migrations succeeded, so a later `dc up` can never start an unmigrated image.
- **Every other value in `.env` is already the new one.** The deploy job's "Write /opt/sideload/.env" step
  (`setup.sh --install-env`) runs before `setup.sh` and replaces the file (all but `IMAGE_TAG`), and `setup.sh`'s own
  pulls, backup and database start need those values. New secrets and variables therefore stay in `.env` after a
  failed deploy, and the next `dc` command uses them.
- **Except a refused MySQL image change**: when `setup.sh` refuses `MYSQL_IMAGE` (an older version than the db
  container runs, or an upgrade while the db container is stopped), it writes the image the db container runs back
  into `.env` as `MYSQL_IMAGE`, so a later `dc up -d db` (a runbook step) cannot recreate the database on an older
  MySQL, which would not start on the upgraded data directory. Fix the GitHub variable before the next deploy, or
  every deploy is refused the same way.
- When the db container was already recreated (the deploy got as far as "start db") and the migration then failed,
  the database runs on the new `MYSQL_IMAGE` and `.env` names it: do not set the variable back afterwards.

Cron jobs installed (`/etc/cron.d`):

| File | When | What |
|---|---|---|
| `sideload-backup` | daily 03:30 UTC | `backup.sh` (database dump and key ring archive) |
| `sideload-restore-drill` | 04:45 UTC on the 1st of each month | `restore-drill.sh` |
| `sideload-heal` | every minute | restarts the `sideload` project's `sideload-app` container when Docker reports it `unhealthy` (never one-off containers, the database or other projects) |

Deploy log on the server: `/var/log/sideload-deploy.log`.

## Verification

```bash
# From anywhere
curl -fsS https://sideload.wacns.com/health/live     # {"status":"ok"}
curl -fsS https://sideload.wacns.com/health/ready    # {"status":"ok","db":"ok","publication":"ok"|"none"}

# On the server
sudo docker compose -p sideload -f /opt/sideload/compose.yml --env-file /opt/sideload/.env ps
sudo docker compose -p sideload -f /opt/sideload/compose.yml --env-file /opt/sideload/.env logs --tail 50 sideload-app
sudo tail -n 50 /var/log/sideload-deploy.log
curl -fsS https://kingshot.wacns.com/healthz          # the owner's site: must still say "db":"ok"
```

`publication":"none"` is expected until the first publication runs (after sources are approved). Then sign in with
the owner account and change its password.

On a server whose database ran before the binary log was switched off, the first deploy that switches it off is
followed by the one-time binary log cleanup in "Database settings" above (`sudo ls -l /var/lib/sideload-mysql/ | grep
binlog` lists the files; nothing listed means nothing to do).

The shell examples below use this alias:

```bash
alias dc='sudo docker compose -p sideload -f /opt/sideload/compose.yml --env-file /opt/sideload/.env'
```

## Rollback

Before rolling back to a build older than the unlisted-sources release, disable every Unlisted source
([runbooks.md, Bad deploy](runbooks.md#bad-deploy)): older builds publish them.

The newest 3 images stay on the server. Either:

- **GitHub**: Actions -> deploy -> Run workflow -> `image_tag` = `sha-<12>` of a previous good deploy (skips test and
  build, runs `setup.sh` with that tag: backup, migrations (none new), start, health check).
- **Server**: `sudo /opt/sideload/rollback.sh` lists the local images; `sudo /opt/sideload/rollback.sh sha-<12>` starts
  one (no backup, no migrations; data kept). If the image is no longer local it pulls it (pipe a registry user and token
  on stdin if the package is private). Use it to go back only: an image newer than the schema would start without its
  migrations; go forward with the deploy workflow.

Migrations are forward-only: rolling back the code does not undo a schema change. See
[runbooks.md](runbooks.md#bad-deploy) and, if a migration damaged data, [restore](runbooks.md#database-failure--restore).

## Upgrading MySQL

Set the repository variable `MYSQL_IMAGE` (e.g. `mysql:8.4.7`) and deploy. The deploy job writes it into `.env` on
every run, so it is never lost by a later deploy. `setup.sh` takes the pre-deploy backup from the running container
**before** recreating it on the new image (the upgrade rewrites the data directory in place, and an older MySQL cannot
start on it afterwards), and refuses to deploy when `MYSQL_IMAGE` names an older version than the one running, or when
the db container is stopped and its image would change (start it first: `dc start db`); a refused change puts the
running image back into `.env` (see above). Never remove or lower the variable after an upgrade. Moving only from the
tag to the same version pinned by digest (`mysql:8.0.44` -> `mysql:8.0.44@sha256:...`) is not a version change: the
container is recreated on it like on any deploy. Read the MySQL release notes before skipping a series (8.0 -> 8.4 is supported; 8.0 -> 9.x
is not).

## Removing Sideload (only if the owner asks)

```bash
dc down                       # stops and removes only the sideload containers and network (data stays)
sudo rm -f /etc/cron.d/sideload-* /etc/logrotate.d/sideload
# The data (/var/lib/sideload-mysql, /opt/sideload) is deleted only by an explicit decision of the owner, after a final backup.
```
