#!/usr/bin/env bash
# Restore drill (spec §15: test restores to an isolated instance). Run as root: monthly by cron
# (/etc/cron.d/ipahub-restore-drill) and by hand before risky changes.
#   sudo /opt/ipahub/restore-drill.sh                       newest backup in /opt/ipahub/backups
#   sudo /opt/ipahub/restore-drill.sh ipahub-20261217-033000.sql.gz[.enc]
#
# Verifies the file's sha256, starts a throwaway MySQL container (same image as the live db) on its own internal
# Docker network with no published port and a random root password, loads the dump into it, runs sanity queries
# (expected tables present, SchemaMigrations not empty, row counts), records RestoreTestedAt/RestoreStatus on the
# backup's BackupHistory row in the live database, and removes the container (with its anonymous volume) and the
# network. Never writes to the live database except that one UPDATE. Log: /var/log/ipahub-restore-drill.log.
set -euo pipefail
# shellcheck source=deploy/backup.sh
. "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")/backup.sh"

DRILL_NAME=ipahub-restore-drill
DRILL_DB=ipahub_drill
DRILL_LOG=/var/log/ipahub-restore-drill.log
REQUIRED_TABLES=(SchemaMigrations Sources Applications Variants Versions Publications BackupHistory)

drill_cleanup() {
  docker rm -fv "$DRILL_NAME" >/dev/null 2>&1 || true
  docker network rm "$DRILL_NAME" >/dev/null 2>&1 || true
}

# drill_sql <sql>: one statement as root in the throwaway container; bare values out.
drill_sql() {
  docker exec "$DRILL_NAME" sh -c 'export MYSQL_PWD="$MYSQL_ROOT_PASSWORD"; exec mysql -uroot -h127.0.0.1 -N -B -e "$0"' "$1"
}

record_restore() { # record_restore <file name> <Passed|Failed>
  local name=$1 status=$2
  [[ "$name" =~ $BACKUP_NAME_RE && ( "$status" == Passed || "$status" == Failed ) ]] || return 1
  printf "UPDATE BackupHistory SET RestoreTestedAt = UTC_TIMESTAMP(6), RestoreStatus = '%s' WHERE StorageKey = '%s';\n" "$status" "$name" \
    | db_sql >/dev/null || log "!! could not record the drill result in BackupHistory"
}

drill_main() {
  [[ "$(id -u)" -eq 0 ]] || die "run as root"
  exec > >(tee -a "$DRILL_LOG") 2>&1
  log "== ipahub restore drill"
  load_env

  # Globals, not locals: the EXIT trap (finish) reads them after drill_main has returned.
  name=${1:-} counts="" status=Failed
  local file image password started t present n migrations
  if [[ -z "$name" ]]; then
    name=$(find "$BACKUP_DIR" -maxdepth 1 -type f -printf '%f\n' | grep -E "$BACKUP_NAME_RE" | LC_ALL=C sort | tail -n 1 || true)
  fi
  [[ -n "$name" ]] || die "no backups in $BACKUP_DIR"
  [[ "$name" =~ $BACKUP_NAME_RE ]] || die "not a backup file name: $name"
  file="$BACKUP_DIR/$name"
  [[ -f "$file" && -f "$file.sha256" ]] || die "$file or its .sha256 is missing"

  finish() {
    local code=$?
    drill_cleanup
    [[ "$code" -eq 0 ]] || status=Failed
    record_restore "$name" "$status" || true
    log "backup: $name"
    log "row counts:${counts:- none}"
    log "result: $status"
  }
  trap finish EXIT

  (cd "$BACKUP_DIR" && sha256sum -c --status "$name.sha256") || die "sha256 mismatch for $name"
  log "sha256 ok: $name"

  image=${MYSQL_IMAGE:-mysql:8.0.44}
  password=$(head -c 32 /dev/urandom | od -An -tx1 | tr -d ' \n')
  drill_cleanup # leftovers of an interrupted earlier drill
  docker network create --internal "$DRILL_NAME" >/dev/null
  MYSQL_ROOT_PASSWORD="$password" docker run -d --name "$DRILL_NAME" --network "$DRILL_NAME" \
    --memory 1g --memory-swap 1g --cpu-shares 256 --pids-limit 512 \
    -e MYSQL_ROOT_PASSWORD -e MYSQL_DATABASE="$DRILL_DB" \
    "$image" --innodb-buffer-pool-size=256M --performance-schema=OFF --skip-name-resolve \
    --character-set-server=utf8mb4 --collation-server=utf8mb4_0900_ai_ci >/dev/null
  unset password

  started=$SECONDS
  until drill_sql "SELECT 1" >/dev/null 2>&1; do
    (( SECONDS - started < 240 )) || die "the throwaway MySQL did not start within 240 s"
    sleep 3
  done
  log "throwaway MySQL ready after $((SECONDS - started)) s"

  started=$SECONDS
  plain_dump "$file" | docker exec -i "$DRILL_NAME" sh -c \
    'export MYSQL_PWD="$MYSQL_ROOT_PASSWORD"; exec mysql -uroot -h127.0.0.1 --default-character-set=utf8mb4 "$0"' "$DRILL_DB" \
    || die "loading the dump failed"
  log "loaded in $((SECONDS - started)) s"

  for t in "${REQUIRED_TABLES[@]}"; do
    present=$(drill_sql "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema='$DRILL_DB' AND table_name='$t'")
    [[ "$present" == 1 ]] || die "table $t is missing from the restored database"
    n=$(drill_sql "SELECT COUNT(*) FROM \`$DRILL_DB\`.\`$t\`")
    counts+=" $t=$n"
  done
  migrations=$(drill_sql "SELECT COUNT(*) FROM \`$DRILL_DB\`.SchemaMigrations")
  [[ "$migrations" =~ ^[0-9]+$ && "$migrations" -ge 1 ]] || die "the restored database has no applied migrations"
  status=Passed
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
  drill_main "$@"
fi
