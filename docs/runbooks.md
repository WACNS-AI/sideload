# Runbooks

Spec §15. Every command is scoped to the `ipahub` compose project. On the shared server **never** run
`docker system/image/volume/network prune`, never `docker compose down` without `-p ipahub`, and never touch
`/opt/kingshot` or `/opt/ipabot`. After any change on the server, check the owner's live site:
`curl -fsS https://kingshot.wacns.com/healthz` must contain `"db":"ok"`; if it does not, stop and tell the owner.

```bash
# Used below. Run on the server (ssh ubuntu@<server>).
alias dc='sudo docker compose -p ipahub -f /opt/ipahub/compose.yml --env-file /opt/ipahub/.env'
dbsql() { dc exec -T db sh -c 'export MYSQL_PWD="$MYSQL_ROOT_PASSWORD"; exec mysql -uroot ipahub'; }   # SQL on stdin
```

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
2. Find the cause (exporter change, bad source data), fix forward, then `POST /admin/publications/generate`.
3. Emergency takedown always wins over rollback: a rolled-back generation must not reintroduce taken-down entries
   (see "Emergency takedown"). Regenerate after a takedown instead of rolling back past it.

## Bad deploy

Symptom: the deploy job fails at "app did not become healthy" (setup.sh already started the previous image again), or
the new version misbehaves after a successful deploy.

```bash
sudo /opt/ipahub/rollback.sh                      # lists local images and the running tag
sudo /opt/ipahub/rollback.sh sha-<previous 12>    # starts it; data kept; no migrations run
dc ps && curl -fsS https://ipahub.example.com/health/ready
```

Or GitHub: Actions -> deploy -> Run workflow with `image_tag`. Then revert the bad commit on `main`.

Migrations are forward-only (`MigrationRunner` has no down step). Older code keeps working only while migrations are
backward compatible (add columns/tables first, remove later). If a migration damaged data, restore the backup
`setup.sh` took right before it (`/var/log/ipahub-deploy.log` shows the backup file name) using the next runbook.

## Database failure / restore

Symptoms: `/health/ready` returns 503 with `"db":"down"`; `dc ps` shows `db` restarting or unhealthy.

1. Look first: `dc logs --tail 100 db`, `df -h /var/lib/ipahub-mysql`, `free -m`. A full disk or an OOM kill is fixed
   by freeing space (next runbook) and `dc up -d db`, not by a restore.
2. Restart once: `dc restart db`, wait for `healthy`, then `dc restart app`.
3. Restore only when the data is lost or corrupt. Check the backup first, then restore:

```bash
ls -l /opt/ipahub/backups/                                    # newest last
sudo /opt/ipahub/restore-drill.sh ipahub-YYYYMMDD-HHMMSS.sql.gz[.enc]   # proves the file loads (result: Passed)

dc stop app                                                    # no writes during the restore
sudo bash -c '
  set -euo pipefail
  . /opt/ipahub/backup.sh            # functions only (plain_dump decrypts with BACKUP_PASSPHRASE from .env)
  load_env
  f=/opt/ipahub/backups/ipahub-YYYYMMDD-HHMMSS.sql.gz            # or .sql.gz.enc
  (cd /opt/ipahub/backups && sha256sum -c "$(basename "$f").sha256")
  printf "DROP DATABASE ipahub; CREATE DATABASE ipahub CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci;\n" \
    | compose exec -T db sh -c "export MYSQL_PWD=\"\$MYSQL_ROOT_PASSWORD\"; exec mysql -uroot"
  plain_dump "$f" | compose exec -T db sh -c "export MYSQL_PWD=\"\$MYSQL_ROOT_PASSWORD\"; exec mysql -uroot ipahub"
'
dc up -d app                                                   # the app's own user keeps its grant on ipahub.*
```

4. After the restore: everything ingested since the backup is fetched again by the normal schedule (sources keep their
   upstream URLs; conditional GETs simply miss). Trigger a publication (`POST /admin/publications/generate`) once the
   catalog has caught up. RPO is 24 h (daily backup) plus any deploy-time backups.
5. If the data directory itself is unusable: `dc stop db`, move `/var/lib/ipahub-mysql` aside (do not delete it),
   `sudo install -d -m 700 /var/lib/ipahub-mysql`, `dc up -d db` (a fresh init with the passwords from `.env`), then
   step 3 without the DROP.

## Disk pressure

Thresholds (spec §3): act at 75%, stop non-essential work at 85%, emergency at 95%.

```bash
df -h / /var/lib/ipahub-mysql /opt/ipahub
sudo du -sh /opt/ipahub/data/* /opt/ipahub/backups /var/lib/ipahub-mysql
sudo docker system df                      # read-only report; do NOT run any prune
```

In order, stopping when there is room again:

1. Old ipahub images: `sudo docker image ls ghcr.io/wacns-ai/ipahub`, then
   `sudo docker image rm ghcr.io/wacns-ai/ipahub:<old tag>` (never the running one; deploys keep 3).
2. Backups: keep at least the newest two; delete older ones with their `.sha256` (`backup.sh` retention: 7 daily +
   4 weekly). Make sure an off-site copy exists first if `RCLONE_REMOTE` is set.
3. Publication generations beyond the newest few under `/opt/ipahub/data/publications/generations/` (never the one in
   `/opt/ipahub/data/publications/current`); lower `Publication:KeepGenerations`.
4. Source snapshots under `/opt/ipahub/data/snapshots/` are caches of upstream documents: they are refetched as needed.
   Lower `Storage:SnapshotsPerSource`.
5. Pause discovery/ingestion of new sources (disable them in the admin UI) until there is room.
6. Logs: `sudo journalctl --vacuum-size=200M` and the rotated `/var/log/ipahub-*.log.*` files.

Other projects' data on the server is the owner's call; report the numbers instead of deleting anything of theirs.

## VM loss

The server is a single failure domain. Recovery on a replacement server:

1. New VM with Docker + Compose plugin, user `ubuntu` with sudo, SSH key access. Update `DEPLOY_HOST` and
   `DEPLOY_SSH_HOST_KEY` (verify the new host key fingerprint out of band).
2. Run the deploy workflow (Run workflow on `main`). It creates `/opt/ipahub`, a fresh empty database (the MySQL
   secrets still apply because the data directory is new) and starts the app.
3. Restore the newest off-site backup (`RCLONE_REMOTE`) into it with the "Database failure / restore" steps. The
   backup passphrase reaches the new server through the `BACKUP_PASSPHRASE` secret; to decrypt somewhere else, use the
   copy in your password manager.
4. Publications and snapshots regenerate from the database and the sources; no file restore is needed.
5. The Cloudflare tunnel follows automatically (the token is the same); no DNS change.

Without `RCLONE_REMOTE` the only backups were on the lost VM: configure off-site backups before relying on this.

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

## Credential leak

Rotate the leaked secret, then look for misuse (audit log, `/var/log/auth.log`, GitHub audit log).

| Leaked | Rotate |
|---|---|
| `DEPLOY_SSH_KEY` | Shared with the other projects: tell the owner. New key pair, add the public key to `~ubuntu/.ssh/authorized_keys`, remove the old one, update the secret in every repository that uses it. |
| `TUNNEL_TOKEN` | Cloudflare -> Tunnels -> ipahub -> refresh/rotate the token; update the secret; redeploy. |
| `MYSQL_PASSWORD` | `printf "ALTER USER 'ipahub'@'%%' IDENTIFIED BY '<new>';\n" \| dbsql`, update the secret (letters and digits), redeploy. |
| `MYSQL_ROOT_PASSWORD` | `dc exec db sh -c 'mysql -uroot -p'` (type the old one), `ALTER USER 'root'@'%' IDENTIFIED BY '<new>'; ALTER USER 'root'@'localhost' IDENTIFIED BY '<new>';`, update the secret, redeploy. |
| `ADMIN_INITIAL_PASSWORD` | Only used on the first start: change the owner's password in the admin UI and replace the secret. |
| `BACKUP_PASSPHRASE` | New secret, redeploy; new backups use it. Old encrypted backups stay readable only with the old one: keep it in the password manager until they age out. |
| Admin password / API key | Admin UI: reset the password, revoke the key (`POST /admin/apikeys/{id}/revoke`), check `/admin/audit`. |
| `GITHUB_TOKEN` | Short-lived per job; nothing to rotate. |

MySQL applies `MYSQL_*` environment values only when the data directory is first created: changing the secret alone
does nothing (or locks the app out), which is why the `ALTER USER` comes first.

## Emergency takedown

A rights holder, the publisher or the owner asks for an entry or a source to be removed now.

1. Moderation: admin UI -> Catalog -> the listing or variant -> takedown, with the request as reason
   (`POST /api/v1/admin/catalog/moderate`). For a whole source: set its rights state to `Revoked` and quarantine it.
2. Publish immediately: `POST /api/v1/admin/publications/generate`. Takedowns override grace periods and rollback
   eligibility: never roll back to a generation that still contains the entry.
3. Once the new generation is live, `/g/{generation}/...` refuses every generation created before the takedown (404),
   for listing takedowns/exclusions and for source-level revocation (rights revoked or restricted, quarantine, block).
   Older generation folders stay on disk for rollback only; delete them
   (`/opt/ipahub/data/publications/generations/<gen>`, never the current one) if the request requires the data gone.
4. Cloudflare may cache public JSON for up to the `/g/` max-age (5 minutes by default): purge the affected URLs
   (Cloudflare dashboard -> Caching -> Purge by URL) if that is too long.
5. Record the request, the action and the time (the audit log records the admin action); answer the requester.

IPAHub never hosted the binary, so there is no file to delete on our side; the upstream link simply disappears from
every export.
