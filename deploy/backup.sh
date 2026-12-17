#!/usr/bin/env bash
# Consistent backup of the ipahub database. Run as root: daily by cron (/etc/cron.d/ipahub-backup, 03:30 UTC) and by
# setup.sh before every migration.   sudo /opt/ipahub/backup.sh
#
#   mysqldump --single-transaction (through "docker compose -p ipahub exec -T db") | gzip
#     [| openssl enc -aes-256-cbc -pbkdf2 -iter 200000 -md sha256, when BACKUP_PASSPHRASE is set in .env]
#   -> /opt/ipahub/backups/ipahub-YYYYMMDD-HHMMSS.sql.gz[.enc] plus <name>.sha256 (sha256sum format)
#   -> optional off-site copy with rclone when RCLONE_REMOTE is set in .env (off by default)
#   -> retention: the newest dump of each of the 7 most recent days that have one, and the newest dump of each of the
#      4 most recent ISO weeks that have one (they overlap for the current week); everything else is deleted
#   -> one BackupHistory row (State Succeeded|Failed, StartedAt, FinishedAt, StorageKey, SizeBytes, Sha256, Note)
# Log: /var/log/ipahub-backup.log.
# Exit: 0 ok; 3 local backup ok but the off-site copy failed; anything else = no usable backup was made.
#
# Decrypt by hand:  openssl enc -d -aes-256-cbc -pbkdf2 -iter 200000 -md sha256 -pass env:BACKUP_PASSPHRASE \
#                     -in ipahub-....sql.gz.enc | gunzip > dump.sql
set -euo pipefail
# shellcheck source=deploy/setup.sh
. "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")/setup.sh"

BACKUP_LOG=/var/log/ipahub-backup.log
BACKUP_NAME_RE='^ipahub-[0-9]{8}-[0-9]{6}\.sql\.gz(\.enc)?$'
KEEP_DAILY=7
KEEP_WEEKLY=4
PBKDF2_ITER=200000
MIN_FREE_KB=1048576 # 1 GiB

# retention_victims [daily] [weekly]: stdin = backup file names (any order, other names ignored);
# stdout = the names to delete under the 7 daily + 4 weekly rule.
retention_victims() {
  local keep_daily=${1:-$KEEP_DAILY} keep_weekly=${2:-$KEEP_WEEKLY}
  local -A day_seen=() week_seen=()
  local days=0 weeks=0 name d w keep
  while IFS= read -r name; do
    [[ "$name" =~ $BACKUP_NAME_RE ]] || continue
    d=${name:7:8}
    w=$(date -u -d "${d:0:4}-${d:4:2}-${d:6:2}" +%G-%V)
    keep=0
    if [[ -z "${day_seen[$d]:-}" ]]; then
      day_seen[$d]=1
      (( days < keep_daily )) && keep=1
      days=$((days + 1))
    fi
    if [[ -z "${week_seen[$w]:-}" ]]; then
      week_seen[$w]=1
      (( weeks < keep_weekly )) && keep=1
      weeks=$((weeks + 1))
    fi
    (( keep )) || printf '%s\n' "$name"
  done < <(LC_ALL=C sort -r)
}

# db_sql: SQL on stdin, run as root in the ipahub database inside the db container; bare tab-separated values out.
# The root password never leaves the container (it is read there from the container's own environment).
db_sql() {
  compose exec -T db sh -c 'export MYSQL_PWD="$MYSQL_ROOT_PASSWORD"; exec mysql -uroot -N -B --default-character-set=utf8mb4 ipahub'
}

# Only script-generated values that match these patterns are ever written into SQL text (the mysql client has no
# parameter binding); record_history refuses anything else before it builds the statement.
STARTED_RE='^[0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{6}$'
SHA_RE='^[0-9a-f]{64}$'
SIZE_RE='^[0-9]{1,18}$'
NOTE_RE='^[a-z0-9=,. -]{0,200}$'

# sql_literal <value>: the (already validated) value single-quoted, or NULL when empty.
sql_literal() { if [[ -z "$1" ]]; then printf 'NULL'; else printf "'%s'" "$1"; fi; }

# record_history <Succeeded|Failed> <started> <name> <size> <sha256> <note>
record_history() {
  local state=$1 started=$2 name=$3 size=$4 sha=$5 note=$6 present size_sql
  [[ "$state" == Succeeded || "$state" == Failed ]] || { log "!! bad backup state"; return 1; }
  [[ "$started" =~ $STARTED_RE ]] || { log "!! bad start time"; return 1; }
  [[ -z "$name" || "$name" =~ $BACKUP_NAME_RE ]] || { log "!! bad file name"; return 1; }
  [[ -z "$size" || "$size" =~ $SIZE_RE ]] || { log "!! bad size"; return 1; }
  [[ -z "$sha" || "$sha" =~ $SHA_RE ]] || { log "!! bad sha256"; return 1; }
  [[ "$note" =~ $NOTE_RE ]] || { log "!! bad note"; return 1; }
  present=$(printf "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema='ipahub' AND table_name='BackupHistory';\n" | db_sql) || present=0
  if [[ "$present" != 1 ]]; then
    log "BackupHistory table not present yet (no migrations applied): not recorded"
    return 0
  fi
  size_sql=${size:-NULL}
  printf 'INSERT INTO BackupHistory (StartedAt, FinishedAt, State, StorageKey, SizeBytes, Sha256, Note) VALUES (%s, UTC_TIMESTAMP(6), %s, %s, %s, %s, %s);\n' \
    "$(sql_literal "$started")" "$(sql_literal "$state")" "$(sql_literal "$name")" "$size_sql" "$(sql_literal "$sha")" "$(sql_literal "$note")" \
    | db_sql >/dev/null
}

# encrypt_stream: stdin -> AES-256-CBC (PBKDF2, 200000 iterations, SHA-256, random salt) with BACKUP_PASSPHRASE -> stdout.
# Not authenticated encryption: integrity comes from the .sha256 file and the BackupHistory row.
encrypt_stream() {
  openssl enc -aes-256-cbc -pbkdf2 -iter "$PBKDF2_ITER" -md sha256 -salt -pass env:BACKUP_PASSPHRASE
}

# decrypt_stream: the reverse of encrypt_stream.
decrypt_stream() {
  openssl enc -d -aes-256-cbc -pbkdf2 -iter "$PBKDF2_ITER" -md sha256 -pass env:BACKUP_PASSPHRASE
}

# dump_to <file>: the database, gzipped (and encrypted when BACKUP_PASSPHRASE is set), written to <file>.
dump_to() {
  local out=$1
  # shellcheck disable=SC2016 # expanded inside the container, where MYSQL_ROOT_PASSWORD is the container's own
  local dump='export MYSQL_PWD="$MYSQL_ROOT_PASSWORD"; exec mysqldump -uroot --single-transaction --quick --routines --triggers --events --no-tablespaces --hex-blob --set-gtid-purged=OFF --default-character-set=utf8mb4 ipahub'
  if [[ -n "${BACKUP_PASSPHRASE:-}" ]]; then
    compose exec -T db sh -c "$dump" | gzip -6 | encrypt_stream > "$out"
  else
    compose exec -T db sh -c "$dump" | gzip -6 > "$out"
  fi
}

# plain_dump <file>: the SQL text of a backup file (decrypted when it ends in .enc).
plain_dump() {
  local file=$1
  if [[ "$file" == *.enc ]]; then
    [[ -n "${BACKUP_PASSPHRASE:-}" ]] || die "$file is encrypted but BACKUP_PASSPHRASE is not set"
    decrypt_stream < "$file" | gzip -dc
  else
    gzip -dc "$file"
  fi
}

backup_main() {
  [[ "$(id -u)" -eq 0 ]] || die "run as root"
  exec > >(tee -a "$BACKUP_LOG") 2>&1
  log "== ipahub backup"
  load_env
  umask 077
  install -d -m 700 -o root -g root "$BACKUP_DIR"

  local started stamp name tmp file sha size note offsite=off rc=0 avail
  started=$(date -u '+%F %T.%6N')
  stamp=$(date -u +%Y%m%d-%H%M%S)
  name="ipahub-$stamp.sql.gz"
  [[ -n "${BACKUP_PASSPHRASE:-}" ]] && name+=".enc"
  file="$BACKUP_DIR/$name"
  tmp="$BACKUP_DIR/.partial-$name" # same suffix as the final name (plain_dump decides by it)

  # shellcheck disable=SC2064
  trap "rm -f '$tmp'" EXIT
  # Partial files of an earlier run that was killed (its trap never ran).
  find "$BACKUP_DIR" -maxdepth 1 -type f -name '.partial-*' -mmin +1440 -delete
  fail() {
    log "!! backup failed: $1"
    record_history Failed "$started" "" "" "" "$2" || true
    exit 1
  }

  avail=$(df -Pk "$BACKUP_DIR" | awk 'NR == 2 { print $4 }')
  (( avail > MIN_FREE_KB )) || fail "less than 1 GiB free under $BACKUP_DIR" "low disk"

  dump_to "$tmp" || fail "mysqldump/gzip/openssl pipeline failed" "dump failed"
  # A complete mysqldump ends with "-- Dump completed"; checking it also proves the file decrypts and decompresses.
  [[ "$(plain_dump "$tmp" | tail -c 512)" == *"-- Dump completed"* ]] || fail "the dump is incomplete or unreadable" "verify failed"
  mv -f "$tmp" "$file"
  sha=$(sha256sum "$file" | cut -d' ' -f1)
  size=$(stat -c %s "$file")
  printf '%s  %s\n' "$sha" "$name" > "$file.sha256"
  log "wrote $name ($size bytes, sha256 $sha)"

  if [[ -n "${RCLONE_REMOTE:-}" ]]; then
    if command -v rclone >/dev/null && rclone copyto "$file" "$RCLONE_REMOTE/$name" && rclone copyto "$file.sha256" "$RCLONE_REMOTE/$name.sha256"; then
      offsite=uploaded
      log "copied off-site with rclone"
    else
      offsite=failed
      rc=3
      log "!! off-site copy failed (is rclone installed and configured for root?)"
    fi
  fi

  local victim
  while IFS= read -r victim; do
    rm -f "$BACKUP_DIR/$victim" "$BACKUP_DIR/$victim.sha256"
    log "retention: removed $victim"
    if [[ "$offsite" == uploaded ]]; then
      rclone deletefile "$RCLONE_REMOTE/$victim" 2>/dev/null || true
      rclone deletefile "$RCLONE_REMOTE/$victim.sha256" 2>/dev/null || true
    fi
  done < <(find "$BACKUP_DIR" -maxdepth 1 -type f -printf '%f\n' | retention_victims "$KEEP_DAILY" "$KEEP_WEEKLY")

  note="encrypted=$([[ "$name" == *.enc ]] && echo yes || echo no), offsite=$offsite"
  record_history Succeeded "$started" "$name" "$size" "$sha" "$note"
  log "== backup done: $name"
  exit "$rc"
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
  backup_main "$@"
fi
