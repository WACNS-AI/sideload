# Deploying IPAHub

IPAHub runs on the owner's existing Oracle Cloud server (Always Free VM.Standard.A1.Flex: 2 arm64 OCPU, 12 GB RAM,
96 GB disk, Ubuntu 24.04, Docker with Compose v2; facts checked read-only on 2026-12-17). Only SSH (22) is open;
web traffic arrives through Cloudflare tunnels.

**The server is shared.** It already runs the compose projects `kingshot` (`/opt/kingshot`, the live site
`kingshot.wacns.com`, its own MySQL, cloudflared and an idle-floor memory holder) and `ipabot` (`/opt/ipabot`).
IPAHub is a third, separate compose project:

| | IPAHub uses | never touches |
|---|---|---|
| Folder | `/opt/ipahub` (compose file, scripts, `.env`, `data/`, `backups/`) | `/opt/kingshot`, `/opt/ipabot` |
| Database files | `/var/lib/ipahub-mysql` | `/var/lib/kingshot-mysql` |
| Compose project | `ipahub` (every command has `-p ipahub`) | `kingshot`, `ipabot` |
| Network | `ipahub_ipahub`, `172.31.250.0/24` (kingshot uses `172.30.0.0/24`) | other networks |
| Images removed | old `ghcr.io/wacns-ai/ipahub` tags only (newest 3 kept) | anything else; never `docker system/image/volume/network prune` |
| Cron / logs | `/etc/cron.d/ipahub-*`, `/var/log/ipahub-*.log`, `/etc/logrotate.d/ipahub` | other files |
| Tunnel | its own Cloudflare tunnel and token | kingshot's tunnel |

Two interactions with the other projects to know about:

- The kingshot deploy runs `docker image prune -f`, which deletes **untagged** images server-wide. IPAHub images are
  always tagged (`sha-<commit>`), so they survive; a rollback to an image that was pruned simply pulls it again.
- kingshot's self-heal cron restarts any container that is `unhealthy` and carries the compose service label `app`, in
  any project. An unhealthy IPAHub `app` container may therefore be restarted by it as well as by IPAHub's own heal job.
  That is harmless (it is the same action), and IPAHub's job only ever matches `project=ipahub`.

## What runs

`deploy/compose.yml`, project `ipahub`, no published ports:

| Service | Image | Limits | Notes |
|---|---|---|---|
| `db` | `mysql:8.0.44` | 768 MiB, cpu_shares 256 | utf8mb4, buffer pool 256M, `max_connections=60`, performance_schema off, data in `/var/lib/ipahub-mysql` |
| `app` | `ghcr.io/wacns-ai/ipahub:sha-<12>` | 768 MiB, 1.0 CPU, cpu_shares 256, 512 pids | read-only root, tmpfs `/tmp`, `/opt/ipahub/data:/data`, no capabilities, no-new-privileges, non-root uid 1654 |
| `cloudflared` | `cloudflare/cloudflared:2026.10.4` | 128 MiB, cpu_shares 256 | `tunnel --no-autoupdate run` with this project's own `TUNNEL_TOKEN` |

`cpu_shares 256` (default 1024) means the owner's live site wins when the CPU is contended; it has no effect while the
machine is idle. Container logs are capped (json-file, 10 MB x 3).

The app image runs as the aspnet image's non-root `app` user, uid **1654** (`APP_UID` in the .NET 8 and later aspnet
images). `deploy/setup.sh` creates `/opt/ipahub/data` owned by 1654 so the app can write publications and snapshots
there while its root filesystem is read-only.

## One-time setup

### 1. Cloudflare tunnel and public hostname

IPAHub has its **own** tunnel (not kingshot's), so its token can be rotated or revoked on its own.

1. Cloudflare dashboard -> Zero Trust -> Networks -> Tunnels -> **Create a tunnel** -> type **Cloudflared**.
   Name it `ipahub`.
2. On the "Install connector" page choose **Docker** and copy only the token (the long string after `--token`).
   Do not run the shown command; the compose file runs cloudflared. Store the token as the `TUNNEL_TOKEN` secret
   (step 3).
3. **Public hostname**: add one, e.g. subdomain `ipahub` on your zone (giving `https://ipahub.example.com`, use your own
   domain), service type **HTTP**, URL **`app:8080`** (that is, `http://app:8080`, the app's name on the compose network).
4. Optional: Cloudflare Access in front of `/admin*` for a second factor at the edge.

### 2. GitHub repository

The repository is `WACNS-AI/ipahub` (public). Images go to `ghcr.io/wacns-ai/ipahub`.

- Settings -> Environments: create **`production`** (the deploy job runs in it; add required reviewers if you want a
  manual approval before every deploy).
- Settings -> Branches: protect `main` (pull requests only; require the `ci` checks).
- After the first image push, Packages -> `ipahub` -> settings: either make the package public, or keep it private;
  the deploy job hands the server a short-lived read token either way.

### 3. Secrets and variables

Set them as **repository** secrets/variables (the `gate` job, which decides whether to deploy, cannot see
environment secrets). `bash scripts/new-secrets.sh --help` sets most of them without showing any value.

| Name | Kind | Required | What |
|---|---|---|---|
| `DEPLOY_HOST` | secret | yes (deploy skipped while empty) | Server address. The same value the owner's other projects use. |
| `DEPLOY_SSH_KEY` | secret | yes | Private SSH key for user `ubuntu` (the same deploy key the other projects use). |
| `DEPLOY_SSH_HOST_KEY` | secret | yes | The server's host key: a known_hosts line or a bare `ssh-ed25519 AAAA...` key. Verify the fingerprint independently (Oracle console serial connection, or the value the other projects already use). |
| `MYSQL_ROOT_PASSWORD` | secret | yes | 16-128 letters and digits. Applied by MySQL only when the database is first created. |
| `MYSQL_PASSWORD` | secret | yes | Same rules; the app's database user `ipahub`. |
| `ADMIN_INITIAL_PASSWORD` | secret | yes | At least 12 characters. Creates the owner account on the first start; you sign in with it, then change it. |
| `TUNNEL_TOKEN` | secret | yes | From step 1. |
| `BACKUP_PASSPHRASE` | secret | no | When set, backups are encrypted (AES-256-CBC, PBKDF2). Keep a copy in your password manager. |
| `PUBLIC_BASE_URL` | variable | yes | e.g. `https://ipahub.example.com` (no trailing slash). Written into every export. |
| `RCLONE_REMOTE` | variable | no | Off-site backup target such as `r2:ipahub-backups` (rclone must be installed and configured for root on the server). |
| `IPAHUB_SUBNET` | variable | no | Overrides `172.31.250.0/24` if that ever collides with another Docker network. |
| `CLOUDFLARED_TAG` | variable | no | Overrides the pinned cloudflared release. |
| `DEPLOY_USER` | variable | no | SSH user, default `ubuntu`. |

Example (from a PC that already deploys the other projects; the key path and host are yours):

```bash
bash scripts/new-secrets.sh --public-url https://ipahub.example.com \
  --deploy-key ~/.ssh/<the-deploy-key> --host <server-address>
# prompts (hidden) for ADMIN_INITIAL_PASSWORD and TUNNEL_TOKEN; generates the two MySQL passwords
bash scripts/new-secrets.sh --backup-passphrase   # optional, later
```

The script never overwrites an existing secret and prints only names.

## First deploy

Merge to `main` (or run the **deploy** workflow by hand). The workflow:

1. `gate`: picks the tag `sha-<first 12 of the commit>` and checks that `DEPLOY_HOST` is set.
2. `test`: build and all tests against a MySQL 8.0 service, plus the deploy scripts' tests and lint.
3. `build`: `linux/arm64` image pushed to `ghcr.io/wacns-ai/ipahub:sha-<12>` (no provenance/SBOM attestations: the
   server's containerd failed on attestation blobs in another project).
4. `deploy` (environment `production`, `main` only): SSH with the pinned host key; copies `compose.yml`, `setup.sh`,
   `backup.sh`, `restore-drill.sh`, `rollback.sh` into `/opt/ipahub` (root-owned) with `sudo install ... /dev/stdin`;
   writes `/opt/ipahub/.env` (root, mode 600) from the secrets and variables; runs
   `sudo /opt/ipahub/setup.sh sha-<12>` with the job's short-lived registry token on stdin; then checks the public
   address (a warning only, so a missing hostname does not fail a healthy deploy); always deletes the key.

`deploy/setup.sh` on the server: checks the tag (`^sha-[0-9a-f]{7,40}$`) and that the machine is aarch64; logs in to
ghcr.io with a throwaway Docker config (root's own `~/.docker` is untouched); creates `/opt/ipahub/data` (uid 1654),
`/opt/ipahub/backups` and `/var/lib/ipahub-mysql`; refuses a subnet that overlaps another Docker network; writes
`IMAGE_TAG` to `.env`; pulls the three images one at a time; starts `db` and waits for it; **if the database already
existed, takes a backup and stops if it fails**; runs migrations (`docker compose -p ipahub run --rm --no-deps app
--migrate`); `up -d --remove-orphans`; waits up to 5 minutes for the app to be healthy (if not, starts the previous
image again and fails); installs the cron jobs; removes old ipahub images (newest 3 kept); finally checks that
`https://kingshot.wacns.com/healthz` still reports `"db":"ok"`. If it does not, setup exits **2** and says to tell the
owner; it never tries to fix the other site.

Cron jobs installed (`/etc/cron.d`):

| File | When | What |
|---|---|---|
| `ipahub-backup` | daily 03:30 UTC | `backup.sh` |
| `ipahub-restore-drill` | 04:45 UTC on the 1st of each month | `restore-drill.sh` |
| `ipahub-heal` | every minute | restarts the `ipahub` project's `app` service container when Docker reports it `unhealthy` (never one-off containers, the database or other projects) |

Deploy log on the server: `/var/log/ipahub-deploy.log`.

## Verification

```bash
# From anywhere
curl -fsS https://ipahub.example.com/health/live     # {"status":"ok"}
curl -fsS https://ipahub.example.com/health/ready    # {"status":"ok","db":"ok","publication":"ok"|"none"}

# On the server
sudo docker compose -p ipahub -f /opt/ipahub/compose.yml --env-file /opt/ipahub/.env ps
sudo docker compose -p ipahub -f /opt/ipahub/compose.yml --env-file /opt/ipahub/.env logs --tail 50 app
sudo tail -n 50 /var/log/ipahub-deploy.log
curl -fsS https://kingshot.wacns.com/healthz          # the owner's site: must still say "db":"ok"
```

`publication":"none"` is expected until the first publication runs (after sources are approved). Then sign in with
the owner account and change its password.

The shell examples below use this alias:

```bash
alias dc='sudo docker compose -p ipahub -f /opt/ipahub/compose.yml --env-file /opt/ipahub/.env'
```

## Rollback

The newest 3 images stay on the server. Either:

- **GitHub**: Actions -> deploy -> Run workflow -> `image_tag` = `sha-<12>` of a previous good deploy (skips test and
  build, runs `setup.sh` with that tag: backup, migrations (none new), start, health check).
- **Server**: `sudo /opt/ipahub/rollback.sh` lists the local images; `sudo /opt/ipahub/rollback.sh sha-<12>` starts one
  (no backup, no migrations; data kept). If the image is no longer local it pulls it (pipe a registry user and token
  on stdin if the package is private).

Migrations are forward-only: rolling back the code does not undo a schema change. See
[runbooks.md](runbooks.md#bad-deploy) and, if a migration damaged data, [restore](runbooks.md#database-failure--restore).

## Removing IPAHub (only if the owner asks)

```bash
dc down                       # stops and removes only the ipahub containers and network (data stays)
sudo rm -f /etc/cron.d/ipahub-* /etc/logrotate.d/ipahub
# The data (/var/lib/ipahub-mysql, /opt/ipahub) is deleted only by an explicit decision of the owner, after a final backup.
```
