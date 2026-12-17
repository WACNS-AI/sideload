#!/usr/bin/env bash
# Pulls and starts IPAHub on the owner's shared Oracle server. Run as root by the deploy job (.github/workflows/deploy.yml):
#   printf '%s\n%s\n' <registry-user> <registry-token> | sudo /opt/ipahub/setup.sh <sha-tag>
# The registry login on stdin is optional (a public image needs none). By hand: sudo /opt/ipahub/setup.sh sha-<commit>
#
# Steps: check the tag and the machine -> temporary registry login -> folders -> network check -> IMAGE_TAG into .env ->
# pull -> start db -> backup (when a database already exists) -> migrations -> start everything -> wait for the app's
# health (5 min; on failure the previous image is started again) -> cron jobs -> old ipahub images -> check that the
# owner's live site (kingshot) is still healthy (exit 2 and tell the owner otherwise; never try to fix it).
#
# Scope: touches only /opt/ipahub, /var/lib/ipahub-mysql, /var/log/ipahub-*.log, /etc/cron.d/ipahub-*,
# /etc/logrotate.d/ipahub, the "ipahub" compose project and images named ghcr.io/wacns-ai/ipahub. It never runs
# docker system/image/volume/network prune, never touches the other projects on this server (kingshot, ipabot) or
# their folders, and never runs compose without "-p ipahub".
#
# This file is also the shared function library of backup.sh, restore-drill.sh and rollback.sh (they source it);
# main() runs only when it is executed directly.
set -euo pipefail

DIR=/opt/ipahub
PROJECT=ipahub
IMAGE_REPO=ghcr.io/wacns-ai/ipahub
KEEP_IMAGES=3
HEALTH_TIMEOUT=300
KINGSHOT_HEALTH_URL=https://kingshot.wacns.com/healthz
# APP_UID of the non-root "app" user in mcr.microsoft.com/dotnet/aspnet (8.0 and later): the app writes /data as it.
DATA_UID=1654
MYSQL_DIR=/var/lib/ipahub-mysql
BACKUP_DIR=$DIR/backups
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

# load_env: export every value of /opt/ipahub/.env into this shell (root-only file written by the deploy job).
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
    [[ -n "$name" && "$name" != "${PROJECT}_ipahub" ]] || continue
    for s in $subnets; do
      [[ "$s" == *:* ]] && continue # IPv6
      valid_cidr "$s" || continue
      if cidr_overlap "$ours" "$s"; then printf '%s %s\n' "$name" "$s"; fi
    done
  done < <(docker network ls -q | xargs -r docker network inspect --format '{{.Name}} {{range .IPAM.Config}}{{.Subnet}} {{end}}')
}

# health_of <container-id>: healthy | unhealthy | starting | <state without a health check>
health_of() {
  docker inspect --format '{{if .State.Health}}{{.State.Health.Status}}{{else}}{{.State.Status}}{{end}}' "$1" 2>/dev/null || echo missing
}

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
  image=$(docker inspect --format '{{.Config.Image}}' "$id" 2>/dev/null || true)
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
  # Daily consistent backup (deploy/backup.sh logs to /var/log/ipahub-backup.log itself).
  printf 'SHELL=/bin/bash\nPATH=%s\n30 3 * * * root %s/backup.sh >/dev/null 2>&1\n' "$path" "$DIR" > /etc/cron.d/ipahub-backup
  # Monthly restore test into a throwaway container (spec §15).
  printf 'SHELL=/bin/bash\nPATH=%s\n45 4 1 * * root %s/restore-drill.sh >/dev/null 2>&1\n' "$path" "$DIR" > /etc/cron.d/ipahub-restore-drill
  # Compose marks a hung app "unhealthy" but does not restart it. Restart only this project's app service container
  # (never a one-off such as the migration run, never the database, never another project's container).
  # shellcheck disable=SC2016
  printf 'SHELL=/bin/bash\nPATH=%s\n* * * * * root docker ps -q --filter health=unhealthy --filter label=com.docker.compose.project=%s --filter label=com.docker.compose.service=app --filter label=com.docker.compose.oneoff=False | while read -r id; do echo "$(date -u +\\%%FT\\%%TZ) restarting unhealthy ipahub app $id"; docker restart "$id"; done >> /var/log/ipahub-heal.log 2>&1\n' \
    "$path" "$PROJECT" > /etc/cron.d/ipahub-heal
  chmod 644 /etc/cron.d/ipahub-backup /etc/cron.d/ipahub-restore-drill /etc/cron.d/ipahub-heal
  cat > /etc/logrotate.d/ipahub <<'EOF'
/var/log/ipahub-*.log {
  weekly
  rotate 8
  compress
  missingok
  notifempty
  copytruncate
}
EOF
  chmod 644 /etc/logrotate.d/ipahub
}

# remove_old_images: keep the newest KEEP_IMAGES of ghcr.io/wacns-ai/ipahub (and always the one in use); nothing else.
remove_old_images() {
  local keep_tag=$1
  docker image ls "$IMAGE_REPO" --format '{{.CreatedAt}}	{{.Tag}}' \
    | sort -r | cut -f2 | tail -n +$((KEEP_IMAGES + 1)) \
    | while read -r old; do
        [[ -n "$old" && "$old" != "<none>" && "$old" != "$keep_tag" ]] || continue
        docker image rm "$IMAGE_REPO:$old" >/dev/null 2>&1 && log "removed $IMAGE_REPO:$old" || true
      done
}

main() {
  local tag=${1:-} subnet conflicts prev db_existed rc
  valid_tag "$tag" || die "usage: setup.sh sha-<7..40 hex>  (got: ${tag:-nothing})"
  [[ "$(id -u)" -eq 0 ]] || die "run as root"
  [[ "$(uname -m)" == aarch64 ]] || die "expected an aarch64 server, got $(uname -m)"
  [[ -d "$DIR" && -f "$DIR/compose.yml" && -f "$DIR/.env" ]] || die "$DIR/compose.yml or $DIR/.env is missing"
  cd "$DIR"
  chown root:root .env
  chmod 600 .env

  registry_login # reads stdin before the log redirect below
  exec > >(tee -a /var/log/ipahub-deploy.log) 2>&1
  log "== ipahub deploy $tag"

  log "== folders"
  install -d -m 750 -o "$DATA_UID" -g "$DATA_UID" "$DIR/data"
  install -d -m 700 -o root -g root "$BACKUP_DIR"
  [[ -d "$MYSQL_DIR" ]] || install -d -m 700 "$MYSQL_DIR"

  log "== network"
  subnet=$( (load_env; printf '%s' "${IPAHUB_SUBNET:-$DEFAULT_SUBNET}") )
  valid_cidr "$subnet" || die "IPAHUB_SUBNET is not an IPv4 CIDR: $subnet"
  conflicts=$(subnet_conflicts "$subnet")
  [[ -z "$conflicts" ]] || die "subnet $subnet overlaps other Docker networks (set the GitHub variable IPAHUB_SUBNET to a free /24):
$conflicts"

  log "== pull $tag"
  env_set "$DIR/.env" IMAGE_TAG "$tag"
  # One image at a time: parallel pulls once raced inside the server's containerd on a shared blob.
  for svc in db app cloudflared; do
    retry 3 compose pull --quiet "$svc" || die "could not pull the $svc image"
  done

  prev=$(running_tag app)
  db_existed=no
  [[ -d "$MYSQL_DIR/ipahub" ]] && db_existed=yes

  log "== database"
  compose up -d db
  wait_healthy db 300 || { compose logs --tail 60 db >&2 || true; die "database did not become healthy"; }

  if [[ "$db_existed" == yes ]]; then
    log "== backup before migrations"
    rc=0
    "$DIR/backup.sh" || rc=$?
    case "$rc" in
      0) ;;
      3) log "backup kept locally; the off-site copy failed (see /var/log/ipahub-backup.log)" ;;
      *) die "backup failed (exit $rc): not migrating. The running app is unchanged." ;;
    esac
  else
    log "new database: no backup to take"
  fi

  log "== migrations"
  compose run --rm --no-deps app --migrate || die "migrations failed. The running app is unchanged; fix forward or restore the pre-deploy backup (docs/runbooks.md)."

  log "== start"
  compose up -d --remove-orphans

  if ! wait_healthy app "$HEALTH_TIMEOUT"; then
    compose logs --tail 80 app >&2 || true
    if [[ -n "$prev" && "$prev" != "$tag" ]]; then
      log "!! $tag is not healthy: starting the previous image $prev again"
      env_set "$DIR/.env" IMAGE_TAG "$prev"
      compose up -d --no-deps app || true
      wait_healthy app "$HEALTH_TIMEOUT" || log "!! the previous image $prev is not healthy either"
    fi
    die "deploy of $tag failed: the app did not become healthy within $HEALTH_TIMEOUT s"
  fi
  compose ps

  log "== cron jobs"
  install_cron

  log "== old ipahub images (keep newest $KEEP_IMAGES)"
  remove_old_images "$tag"

  log "== the owner's live site must still be healthy"
  if ! curl -fsS --max-time 15 "$KINGSHOT_HEALTH_URL" | grep -q '"db":"ok"'; then
    printf '!! %s did not report "db":"ok" after this deploy. ipahub did not touch it; not trying to fix it. Tell the owner.\n' \
      "$KINGSHOT_HEALTH_URL" >&2
    exit 2
  fi
  log "kingshot ok"
  log "== done: $tag"
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
  main "$@"
fi
