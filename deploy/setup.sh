#!/usr/bin/env bash
# Pulls and starts Sideload by WACNS on the owner's shared Oracle server. Run as root by the deploy job
# (.github/workflows/deploy.yml):
#   printf 'KEY=...\n' | sudo /opt/sideload/setup.sh --install-env      writes .env from the deploy job's values
#   printf '%s\n%s\n' <registry-user> <registry-token> | sudo /opt/sideload/setup.sh <sha-tag>
# The registry login on stdin is optional (a public image needs none). By hand: sudo /opt/sideload/setup.sh sha-<commit>
#
# Steps: check the tag and the machine -> temporary registry login -> folders -> network check -> pull (the new tag is
# used by this run only; .env keeps the running tag) -> database image check (never a downgrade; a refused change puts
# MYSQL_IMAGE in .env back to the running image) -> backup of an
# existing database, taken from the running db container before it is recreated -> start db -> migrations (the
# "migrate" one-off) -> IMAGE_TAG into .env -> start everything -> wait for the app's health (5 min; on failure, also
# when "compose up" itself fails, the previous image is started again) -> cron jobs -> old sideload images -> check
# that the owner's live site (kingshot) is still healthy (exit 2 and tell the owner otherwise; never try to fix it).
#
# Scope: touches only /opt/sideload, /var/lib/sideload-mysql, /var/log/sideload-*.log, /etc/cron.d/sideload-*,
# /etc/logrotate.d/sideload, the "sideload" compose project and images named ghcr.io/wacns-ai/sideload. It never runs
# docker system/image/volume/network prune, never touches the other projects on this server (kingshot, ipabot) or
# their folders, and never runs compose without "-p sideload".
#
# This file is also the shared function library of backup.sh, restore-drill.sh and rollback.sh (they source it);
# main() runs only when it is executed directly.
set -euo pipefail

DIR=/opt/sideload
PROJECT=sideload
# The app's compose service. Never "app" or "app-staging": kingshot's heal cron restarts unhealthy containers with
# those service labels in every project (docs/deploy.md).
APP_SERVICE=sideload-app
MIGRATE_SERVICE=migrate
NETWORK=sideload
IMAGE_REPO=ghcr.io/wacns-ai/sideload
# The MySQL database and user inside the db container (internal names, unchanged by the product rename).
DB_NAME=ipahub
# The same string as the default in compose.yml (tag and digest; scripts/test-deploy.sh checks).
DEFAULT_MYSQL_IMAGE=mysql:8.0.44@sha256:9c3380eac945af0736031b200027f581925927c81e010056214a4bd6b6693714
KEEP_IMAGES=3
HEALTH_TIMEOUT=300
KINGSHOT_HEALTH_URL=https://kingshot.wacns.com/healthz
# APP_UID of the non-root "app" user in mcr.microsoft.com/dotnet/aspnet (8.0 and later): the app writes /data as it.
DATA_UID=1654
MYSQL_DIR=/var/lib/sideload-mysql
BACKUP_DIR=$DIR/backups
DEPLOY_LOG=/var/log/sideload-deploy.log
CRON_DIR=/etc/cron.d
LOGROTATE_DIR=/etc/logrotate.d
DEFAULT_SUBNET=172.31.250.0/24

log() { printf '%s %s\n' "$(date -u +%FT%TZ)" "$*"; }
die() { printf '!! %s\n' "$*" >&2; exit 1; }

# compose <args>: the only way these scripts call Docker Compose. Explicit project, file and env file, so it works from
# cron (no working directory) and can never act on another project.
compose() { docker compose -p "$PROJECT" -f "$DIR/compose.yml" --env-file "$DIR/.env" "$@"; }

# valid_tag <tag>: an image tag the deploy job produces (sha-<7 to 40 hex>).
valid_tag() { [[ "${1:-}" =~ ^sha-[0-9a-f]{7,40}$ ]]; }

# env_set <file> <key> <value>: replace or add KEY='value' (single-quoted: literal for both compose and bash).
env_set() {
  local file=$1 key=$2 value=$3 tmp
  [[ "$key" =~ ^[A-Z][A-Z0-9_]*$ ]] || die "bad .env key: $key"
  [[ "$value" != *"'"* && "$value" != *$'\n'* ]] || die "value for $key contains a quote or newline"
  tmp=$(mktemp "$file.XXXXXX")
  grep -v "^${key}=" "$file" > "$tmp" || true
  printf "%s='%s'\n" "$key" "$value" >> "$tmp"
  chmod 600 "$tmp"
  mv -f "$tmp" "$file"
}

# env_get <file> <key>: the value of KEY='value' (empty when absent). Only for non-secret keys.
env_get() {
  [[ -f "$1" ]] || return 0
  sed -n "s/^$2='\(.*\)'\$/\1/p" "$1" | tail -n 1
}

# ENV_LINE_RE: one line of .env as the deploy job writes it.
ENV_LINE_RE="^([A-Z][A-Z0-9_]*)='([^']*)'$"

# write_env <file>: the deploy job's KEY='value' lines on stdin become <file>, replacing it whole, except IMAGE_TAG:
# that one is kept from the current file, because setup.sh writes it only after the image's migrations succeeded
# (a later "compose up" must never start an image whose migrations did not run). Values are never printed.
write_env() {
  local file=$1 tmp line n=0 key keep=""
  tmp=$(mktemp "$file.XXXXXX")
  chmod 600 "$tmp"
  while IFS= read -r line || [[ -n "$line" ]]; do
    n=$((n + 1))
    line=${line%$'\r'}
    [[ -z "$line" ]] && continue
    if [[ ! "$line" =~ $ENV_LINE_RE ]]; then rm -f "$tmp"; die "install-env: line $n is not KEY='value'"; fi
    key=${BASH_REMATCH[1]}
    if [[ "$key" == IMAGE_TAG ]]; then rm -f "$tmp"; die "install-env: IMAGE_TAG is written by setup.sh only"; fi
    if grep -q "^${key}=" "$tmp"; then rm -f "$tmp"; die "install-env: $key appears twice"; fi
    printf '%s\n' "$line" >> "$tmp"
  done
  keep=$(env_get "$file" IMAGE_TAG)
  if valid_tag "$keep"; then printf "IMAGE_TAG='%s'\n" "$keep" >> "$tmp"; fi
  mv -f "$tmp" "$file"
}

install_env_main() {
  [[ "$(id -u)" -eq 0 ]] || die "run as root"
  install -d -m 755 -o root -g root "$DIR"
  write_env "$DIR/.env"
  chown root:root "$DIR/.env"
  chmod 600 "$DIR/.env"
  echo "wrote $DIR/.env (IMAGE_TAG: $(env_get "$DIR/.env" IMAGE_TAG || true))"
}

# load_env: export every value of /opt/sideload/.env into this shell (root-only file written by the deploy job).
load_env() {
  [[ -f "$DIR/.env" ]] || die "$DIR/.env is missing"
  set -a
  # shellcheck disable=SC1091
  . "$DIR/.env"
  set +a
}

# ip_to_int <a.b.c.d>
ip_to_int() {
  local a b c d
  IFS=. read -r a b c d <<< "$1"
  echo $(( (10#$a << 24) | (10#$b << 16) | (10#$c << 8) | 10#$d ))
}

# valid_cidr <a.b.c.d/n>: IPv4 CIDR with octets 0-255 and prefix 8-30.
valid_cidr() {
  [[ "${1:-}" =~ ^([0-9]{1,3})\.([0-9]{1,3})\.([0-9]{1,3})\.([0-9]{1,3})/([0-9]{1,2})$ ]] || return 1
  local i
  for i in 1 2 3 4; do (( 10#${BASH_REMATCH[$i]} <= 255 )) || return 1; done
  (( 10#${BASH_REMATCH[5]} >= 8 && 10#${BASH_REMATCH[5]} <= 30 ))
}

# cidr_overlap <cidr> <cidr>: true when the two IPv4 ranges share any address.
cidr_overlap() {
  local n1=${1%/*} p1=${1#*/} n2=${2%/*} p2=${2#*/} s1 e1 s2 e2 m1 m2
  m1=$(( p1 == 0 ? 0 : (0xFFFFFFFF << (32 - p1)) & 0xFFFFFFFF ))
  m2=$(( p2 == 0 ? 0 : (0xFFFFFFFF << (32 - p2)) & 0xFFFFFFFF ))
  s1=$(( $(ip_to_int "$n1") & m1 )); e1=$(( s1 | (~m1 & 0xFFFFFFFF) ))
  s2=$(( $(ip_to_int "$n2") & m2 )); e2=$(( s2 | (~m2 & 0xFFFFFFFF) ))
  (( s1 <= e2 && s2 <= e1 ))
}

# subnet_conflicts <cidr>: prints "network subnet" for every other Docker network whose IPv4 subnet overlaps <cidr>.
subnet_conflicts() {
  local ours=$1 name subnets s
  while read -r name subnets; do
    [[ -n "$name" && "$name" != "$NETWORK" ]] || continue
    for s in $subnets; do
      [[ "$s" == *:* ]] && continue # IPv6
      valid_cidr "$s" || continue
      if cidr_overlap "$ours" "$s"; then printf '%s %s\n' "$name" "$s"; fi
    done
  done < <(docker network ls -q | xargs -r docker network inspect --format '{{.Name}} {{range .IPAM.Config}}{{.Subnet}} {{end}}')
}

# mysql_version <image>: "X Y Z" for mysql:X.Y.Z[@sha256:...]; fails for anything else.
mysql_version() {
  [[ "${1%@*}" =~ ^mysql:([0-9]+)\.([0-9]+)\.([0-9]+)$ ]] || return 1
  printf '%d %d %d' "$((10#${BASH_REMATCH[1]}))" "$((10#${BASH_REMATCH[2]}))" "$((10#${BASH_REMATCH[3]}))"
}

# valid_mysql_image <image>: the official image at an exact version, optionally pinned by digest.
valid_mysql_image() { [[ "${1:-}" =~ ^mysql:[0-9]+\.[0-9]+\.[0-9]+(@sha256:[0-9a-f]{64})?$ ]]; }

# same_mysql_version <image> <image>: true when both name the same mysql:X.Y.Z, whatever their digests. A container
# created from "mysql:8.0.44" and the pinned "mysql:8.0.44@sha256:..." run the same server on the same data directory.
same_mysql_version() {
  local a b
  a=$(mysql_version "$1") || return 1
  b=$(mysql_version "$2") || return 1
  [[ "$a" == "$b" ]]
}

# restore_mysql_image <running image>: after a refused database image change, put MYSQL_IMAGE in .env back to the image
# the db container runs. The deploy job had already written the refused value; left there, a later "dc up -d db" (a
# runbook step) would recreate the database on it, and MySQL cannot start on a data directory of a newer version.
restore_mysql_image() {
  valid_mysql_image "$1" || return 0
  env_set "$DIR/.env" MYSQL_IMAGE "$1"
  log "MYSQL_IMAGE in .env set back to $1, the image the db container runs"
}

# mysql_change_ok <running image> <wanted image>: true when the wanted version is the same or newer. MySQL upgrades
# its data directory in place and cannot start on one written by a newer version, so a downgrade is never allowed.
mysql_change_ok() {
  local from to a b c x y z
  from=$(mysql_version "$1") || return 1
  to=$(mysql_version "$2") || return 1
  read -r a b c <<< "$from"
  read -r x y z <<< "$to"
  (( x > a || (x == a && (y > b || (y == b && z >= c))) ))
}

# health_of <container-id>: healthy | unhealthy | starting | <state without a health check>
health_of() {
  docker inspect --format '{{if .State.Health}}{{.State.Health.Status}}{{else}}{{.State.Status}}{{end}}' "$1" 2>/dev/null || echo missing
}

# container_image <container-id>: the image reference the container was created from.
container_image() { docker inspect --format '{{.Config.Image}}' "$1" 2>/dev/null || true; }

# wait_healthy <service> <seconds>: until the service's container reports "healthy".
wait_healthy() {
  local service=$1 timeout=$2 start=$SECONDS id status=none
  while (( SECONDS - start < timeout )); do
    id=$(compose ps -q "$service" 2>/dev/null | head -n 1 || true)
    if [[ -n "$id" ]]; then
      status=$(health_of "$id")
      [[ "$status" == healthy ]] && { log "$service healthy after $((SECONDS - start)) s"; return 0; }
      [[ "$status" == exited || "$status" == dead ]] && break
    fi
    sleep 5
  done
  log "$service not healthy after $((SECONDS - start)) s (last state: $status)"
  return 1
}

# running_tag <service>: the sha- tag of the image the service's container runs now (empty when none).
running_tag() {
  local id image
  id=$(compose ps -q "$1" 2>/dev/null | head -n 1 || true)
  [[ -n "$id" ]] || return 0
  image=$(container_image "$id")
  [[ "$image" == "$IMAGE_REPO:"* ]] && valid_tag "${image##*:}" && printf '%s' "${image##*:}"
  return 0
}

# registry_login: optional ghcr.io login from stdin (line 1 user, line 2 token) into a throwaway DOCKER_CONFIG, so
# root's own ~/.docker/config.json (used by the other projects' deploys) is never touched.
registry_login() {
  DOCKER_CONFIG=$(mktemp -d)
  export DOCKER_CONFIG
  # shellcheck disable=SC2064
  trap "rm -rf '$DOCKER_CONFIG'" EXIT
  local user="" token=""
  if [[ ! -t 0 ]]; then
    IFS= read -r user || true
    IFS= read -r token || true
  fi
  if [[ -n "$token" ]]; then
    printf '%s' "$token" | docker login ghcr.io -u "$user" --password-stdin >/dev/null
    log "logged in to ghcr.io (temporary config)"
  fi
}

# retry <n> <command...>
retry() {
  local n=$1 i; shift
  for (( i = 1; i <= n; i++ )); do
    "$@" && return 0
    log "attempt $i/$n failed: $*"
    sleep 10
  done
  return 1
}

install_cron() {
  local path=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
  # Daily consistent backup (deploy/backup.sh logs to /var/log/sideload-backup.log itself).
  printf 'SHELL=/bin/bash\nPATH=%s\n30 3 * * * root %s/backup.sh >/dev/null 2>&1\n' "$path" "$DIR" > "$CRON_DIR/sideload-backup"
  # Monthly restore test into a throwaway container (spec §15).
  printf 'SHELL=/bin/bash\nPATH=%s\n45 4 1 * * root %s/restore-drill.sh >/dev/null 2>&1\n' "$path" "$DIR" > "$CRON_DIR/sideload-restore-drill"
  # Compose marks a hung app "unhealthy" but does not restart it. Restart only this project's app service container
  # (never a one-off such as the migration run, never the database, never another project's container).
  # shellcheck disable=SC2016
  printf 'SHELL=/bin/bash\nPATH=%s\n* * * * * root docker ps -q --filter health=unhealthy --filter label=com.docker.compose.project=%s --filter label=com.docker.compose.service=%s --filter label=com.docker.compose.oneoff=False | while read -r id; do echo "$(date -u +\\%%FT\\%%TZ) restarting unhealthy sideload app $id"; docker restart "$id"; done >> /var/log/sideload-heal.log 2>&1\n' \
    "$path" "$PROJECT" "$APP_SERVICE" > "$CRON_DIR/sideload-heal"
  chmod 644 "$CRON_DIR/sideload-backup" "$CRON_DIR/sideload-restore-drill" "$CRON_DIR/sideload-heal"
  cat > "$LOGROTATE_DIR/sideload" <<'LOGROTATE'
/var/log/sideload-*.log {
  weekly
  rotate 8
  compress
  missingok
  notifempty
  copytruncate
}
LOGROTATE
  chmod 644 "$LOGROTATE_DIR/sideload"
}

# remove_old_images: keep the newest KEEP_IMAGES of ghcr.io/wacns-ai/sideload (and always the one in use); nothing else.
remove_old_images() {
  local keep_tag=$1
  docker image ls "$IMAGE_REPO" --format '{{.CreatedAt}}	{{.Tag}}' \
    | sort -r | cut -f2 | tail -n +$((KEEP_IMAGES + 1)) \
    | while read -r old; do
        [[ -n "$old" && "$old" != "<none>" && "$old" != "$keep_tag" ]] || continue
        docker image rm "$IMAGE_REPO:$old" >/dev/null 2>&1 && log "removed $IMAGE_REPO:$old" || true
      done
}

# predeploy_backup <tag>: backup.sh, tagged with the image about to be migrated (its retention keeps these apart from
# the daily dumps). Dies when no usable backup was made.
predeploy_backup() {
  local rc=0
  "$DIR/backup.sh" --predeploy "$1" || rc=$?
  case "$rc" in
    0) ;;
    3) log "backup kept locally; the off-site copy failed (see /var/log/sideload-backup.log)" ;;
    *) die "backup failed (exit $rc): not migrating. The running app is unchanged and .env still names its image (IMAGE_TAG); the deploy job's other values are already in .env." ;;
  esac
}

main() {
  local tag=${1:-} subnet conflicts prev db_existed want_db db_id="" db_image="" db_state=missing current up_ok
  valid_tag "$tag" || die "usage: setup.sh sha-<7..40 hex>  (got: ${tag:-nothing})"
  [[ "$(id -u)" -eq 0 ]] || die "run as root"
  [[ "$(uname -m)" == aarch64 ]] || die "expected an aarch64 server, got $(uname -m)"
  [[ -d "$DIR" && -f "$DIR/compose.yml" && -f "$DIR/.env" ]] || die "$DIR/compose.yml or $DIR/.env is missing"
  cd "$DIR"
  chown root:root .env
  chmod 600 .env

  registry_login # reads stdin before the log redirect below
  exec > >(tee -a "$DEPLOY_LOG") 2>&1
  log "== sideload deploy $tag"

  log "== folders"
  install -d -m 750 -o "$DATA_UID" -g "$DATA_UID" "$DIR/data"
  install -d -m 700 -o root -g root "$BACKUP_DIR"
  [[ -d "$MYSQL_DIR" ]] || install -d -m 700 "$MYSQL_DIR"

  log "== network"
  subnet=$( (load_env; printf '%s' "${SIDELOAD_SUBNET:-$DEFAULT_SUBNET}") )
  valid_cidr "$subnet" || die "SIDELOAD_SUBNET is not an IPv4 CIDR: $subnet"
  conflicts=$(subnet_conflicts "$subnet")
  [[ -z "$conflicts" ]] || die "subnet $subnet overlaps other Docker networks (set the GitHub variable SIDELOAD_SUBNET to a free /24):
$conflicts"

  # The new tag is used by this run's compose calls only (the shell value wins over --env-file). .env keeps the
  # running tag until the migrations succeeded, so a deploy that stops early leaves nothing that a later
  # "compose up" could start unmigrated.
  current=$(env_get "$DIR/.env" IMAGE_TAG)
  export IMAGE_TAG=$tag

  log "== pull $tag"
  # One image at a time: parallel pulls once raced inside the server's containerd on a shared blob.
  for svc in db "$APP_SERVICE" cloudflared; do
    retry 3 compose pull --quiet "$svc" || die "could not pull the $svc image"
  done

  prev=$(running_tag "$APP_SERVICE")
  db_existed=no
  [[ -d "$MYSQL_DIR/$DB_NAME" ]] && db_existed=yes

  log "== database image"
  want_db=$(env_get "$DIR/.env" MYSQL_IMAGE)
  want_db=${want_db:-$DEFAULT_MYSQL_IMAGE}
  valid_mysql_image "$want_db" || die "MYSQL_IMAGE must be like mysql:8.4.7 (optionally @sha256:<digest>), got: $want_db"
  db_id=$(compose ps -a -q db 2>/dev/null | head -n 1 || true)
  if [[ -n "$db_id" ]]; then
    db_image=$(container_image "$db_id")
    db_state=$(health_of "$db_id")
  fi
  if [[ -n "$db_image" && "$db_image" != "$want_db" ]]; then
    if ! mysql_change_ok "$db_image" "$want_db"; then
      restore_mysql_image "$db_image"
      die "refusing to change the database image from $db_image to $want_db: MySQL cannot go back to an older version (set the GitHub variable MYSQL_IMAGE to $db_image or newer)"
    fi
    log "database image changes: $db_image -> $want_db (after the backup)"
  fi

  log "== database"
  if [[ "$db_existed" == yes ]]; then
    # The backup comes from the db container as it runs now, before it is recreated on a new image (an upgrade
    # rewrites the data directory) and before the migrations.
    if [[ "$db_state" != healthy ]]; then
      if [[ -n "$db_image" && "$db_image" != "$want_db" ]] && ! same_mysql_version "$db_image" "$want_db"; then
        restore_mysql_image "$db_image"
        die "the db container is $db_state and its image would change ($db_image -> $want_db). Start it on its current image first (dc start db), then deploy again, so a backup is taken before the upgrade."
      fi
      [[ -n "$db_image" ]] || log "!! no db container yet for the existing data in $MYSQL_DIR: starting it on $want_db"
      compose up -d db
      wait_healthy db 300 || { compose logs --tail 60 db >&2 || true; die "database did not become healthy"; }
    fi
    log "== backup before migrations"
    predeploy_backup "$tag"
  else
    log "new database: no backup to take"
  fi
  compose up -d db
  wait_healthy db 300 || { compose logs --tail 60 db >&2 || true; die "database did not become healthy"; }

  log "== migrations"
  compose run --rm --no-deps "$MIGRATE_SERVICE" \
    || die "migrations failed. The running app is unchanged and .env still names ${current:-no image}; fix forward or restore the pre-deploy backup (docs/runbooks.md)."
  env_set "$DIR/.env" IMAGE_TAG "$tag"

  log "== start"
  up_ok=yes
  compose up -d --remove-orphans || { up_ok=no; log "!! compose up failed"; }

  if [[ "$up_ok" == no ]] || ! wait_healthy "$APP_SERVICE" "$HEALTH_TIMEOUT"; then
    compose logs --tail 80 "$APP_SERVICE" >&2 || true
    if [[ -n "$prev" && "$prev" != "$tag" ]]; then
      log "!! $tag did not start healthy: starting the previous image $prev again"
      env_set "$DIR/.env" IMAGE_TAG "$prev"
      export IMAGE_TAG=$prev
      compose up -d --no-deps "$APP_SERVICE" cloudflared || true
      wait_healthy "$APP_SERVICE" "$HEALTH_TIMEOUT" || log "!! the previous image $prev is not healthy either"
    fi
    die "deploy of $tag failed: the app did not start healthy within $HEALTH_TIMEOUT s"
  fi
  compose ps

  log "== cron jobs"
  install_cron

  log "== old sideload images (keep newest $KEEP_IMAGES)"
  remove_old_images "$tag"

  log "== the owner's live site must still be healthy"
  if ! curl -fsS --max-time 15 "$KINGSHOT_HEALTH_URL" | grep -q '"db":"ok"'; then
    printf '!! %s did not report "db":"ok" after this deploy. sideload did not touch it; not trying to fix it. Tell the owner.\n' \
      "$KINGSHOT_HEALTH_URL" >&2
    exit 2
  fi
  log "kingshot ok"
  log "== done: $tag"
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
  if [[ "${1:-}" == --install-env ]]; then
    install_env_main
  else
    main "$@"
  fi
fi
