#!/usr/bin/env bash
# Restore drill (spec §15: test restores to an isolated instance). Run as root: monthly by cron
# (/etc/cron.d/sideload-restore-drill) and by hand before risky changes.
#   sudo /opt/sideload/restore-drill.sh                       newest backup in /opt/sideload/backups
#   sudo /opt/sideload/restore-drill.sh sideload-20261217-033000.sql.gz[.enc]
#   sudo /opt/sideload/restore-drill.sh --passphrase-stdin sideload-....sql.gz.enc
#       a backup encrypted with a passphrase older than BACKUP_PASSPHRASE_PREVIOUS: the first line of stdin (a hidden
#       prompt on a terminal) is tried in place of BACKUP_PASSPHRASE_PREVIOUS (.env is read first and would overwrite a
#       value set beforehand)
#
# Verifies the file's sha256, checks that the key ring archive saved with it (if any) verifies and decrypts, starts a
# throwaway MySQL container (same image as the live db) on its own internal Docker network with no published port and a
# random root password, loads the dump into it, runs sanity queries (expected tables present, SchemaMigrations not
# empty, row counts), records RestoreTestedAt/RestoreStatus on the backup's BackupHistory row in the live database,
# and removes the container (with its anonymous volume) and the network. Never writes to the live database except that
# one UPDATE. Log: /var/log/sideload-restore-drill.log.
set -euo pipefail
# shellcheck source=deploy/backup.sh
. "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")/backup.sh"

DRILL_NAME=sideload-restore-drill
DRILL_DB=sideload_drill
DRILL_LOG=/var/log/sideload-restore-drill.log
REQUIRED_TABLES=(SchemaMigrations Sources Applications Variants Versions Publications BackupHistory)

drill_cleanup() {
  docker rm -fv "$DRILL_NAME" >/dev/null 2>&1 || true
  docker network rm "$DRILL_NAME" >/dev/null 2>&1 || true
}

# drill_sql <sql>: one statement as root in the throwaway container; bare values out.
drill_sql() {
  # shellcheck disable=SC2016 # expanded inside the container
  docker exec "$DRILL_NAME" sh -c 'export MYSQL_PWD="$MYSQL_ROOT_PASSWORD"; exec mysql -uroot -h127.0.0.1 -N -B -e "$0"' "$1"
}

record_restore() { # record_restore <file name> <Passed|Failed>
  local name=$1 status=$2
  [[ "$name" =~ $BACKUP_NAME_RE && ( "$status" == Passed || "$status" == Failed ) ]] || return 1
  printf "UPDATE BackupHistory SET RestoreTestedAt = UTC_TIMESTAMP(6), RestoreStatus = '%s' WHERE StorageKey = '%s';\n" "$status" "$name" \
    | db_sql >/dev/null || log "!! could not record the drill result in BackupHistory"
}

# newest_backup: the newest dump in BACKUP_DIR (names start with sideload-YYYYMMDD-HHMMSS, so name order is time order).
newest_backup() {
  # Two dumps can share a second (a daily and a pre-deploy one): the name's timestamp decides first, then the file's
  # modification time. Name order alone would put "...-HHMMSS.sql.gz" after "...-HHMMSS-predeploy-..." ('.' > '-').
  find "$BACKUP_DIR" -maxdepth 1 -type f -printf '%f %T@\n' \
    | while read -r name mtime; do
        [[ "$name" =~ $BACKUP_NAME_RE ]] && printf '%s %s %s\n' "${name:0:24}" "$mtime" "$name"
      done \
    | LC_ALL=C sort -k1,1 -k2,2n | tail -n 1 | cut -d' ' -f3 || true
}

drill_main() {
  [[ "$(id -u)" -eq 0 ]] || die "run as root"
  exec > >(tee -a "$DRILL_LOG") 2>&1
  log "== sideload restore drill"
  local ask_passphrase=no
  if [[ "${1:-}" == --passphrase-stdin ]]; then ask_passphrase=yes; shift; fi
  load_env
  if [[ "$ask_passphrase" == yes ]]; then
    if [[ -t 0 ]]; then
      IFS= read -r -s -p "passphrase of the backup (hidden): " BACKUP_PASSPHRASE_PREVIOUS || die "no passphrase given"
      echo >&2
    else
      IFS= read -r BACKUP_PASSPHRASE_PREVIOUS || die "no passphrase on stdin"
    fi
    [[ -n "$BACKUP_PASSPHRASE_PREVIOUS" ]] || die "empty passphrase"
    export BACKUP_PASSPHRASE_PREVIOUS
  fi

  # Globals, not locals: the EXIT trap (finish) reads them after drill_main has returned.
  name=${1:-} counts="" status=Failed
  local file image password started t present n migrations kname
  [[ -n "$name" ]] || name=$(newest_backup)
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

  kname=$(keys_name_for "$name")
  if [[ -f "$BACKUP_DIR/$kname" ]]; then
    [[ -f "$BACKUP_DIR/$kname.sha256" ]] || die "$kname.sha256 is missing"
    (cd "$BACKUP_DIR" && sha256sum -c --status "$kname.sha256") || die "sha256 mismatch for $kname"
    keys_listing "$BACKUP_DIR/$kname" | grep -x "$(basename "$KEYS_DIR")/" >/dev/null || die "$kname does not decrypt to the key ring"
    log "key ring archive ok: $kname"
  else
    log "!! no key ring archive with this backup: MFA users could not sign in after a restore onto a new server"
  fi

  image=${MYSQL_IMAGE:-$DEFAULT_MYSQL_IMAGE}
  password=$(head -c 32 /dev/urandom | od -An -tx1 | tr -d ' \n')
  drill_cleanup # leftovers of an interrupted earlier drill
  docker network create --internal "$DRILL_NAME" >/dev/null
  MYSQL_ROOT_PASSWORD="$password" docker run -d --name "$DRILL_NAME" --network "$DRILL_NAME" \
    --memory 1g --memory-swap 1g --cpu-shares 256 --pids-limit 512 \
    -e MYSQL_ROOT_PASSWORD -e MYSQL_DATABASE="$DRILL_DB" \
    "$image" --innodb-buffer-pool-size=256M --performance-schema=OFF --skip-name-resolve --skip-log-bin \
    --character-set-server=utf8mb4 --collation-server=utf8mb4_0900_ai_ci >/dev/null
  unset password

  started=$SECONDS
  until drill_sql "SELECT 1" >/dev/null 2>&1; do
    (( SECONDS - started < 240 )) || die "the throwaway MySQL did not start within 240 s"
    sleep 3
  done
  log "throwaway MySQL ready after $((SECONDS - started)) s"

  started=$SECONDS
  # shellcheck disable=SC2016 # expanded inside the container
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
