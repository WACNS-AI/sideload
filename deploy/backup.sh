#!/usr/bin/env bash
# Consistent backup of the Sideload database and its Data Protection key ring. Run as root: daily by cron
# (/etc/cron.d/sideload-backup, 03:30 UTC) and by setup.sh before every migration (--predeploy <tag>).
#   sudo /opt/sideload/backup.sh
#   sudo /opt/sideload/backup.sh --predeploy sha-<commit>
#
#   mysqldump --single-transaction (through "docker compose -p sideload exec -T db"; the root password from .env) | gzip
#     [| openssl enc -aes-256-cbc -pbkdf2 -iter 200000 -md sha256, when BACKUP_PASSPHRASE is set in .env]
#   -> /opt/sideload/backups/sideload-YYYYMMDD-HHMMSS.sql.gz[.enc]                       (daily / by hand)
#      /opt/sideload/backups/sideload-YYYYMMDD-HHMMSS-predeploy-sha-<commit>.sql.gz[.enc] (before a migration)
#      plus <name>.sha256 (sha256sum format)
#   -> the key ring (/opt/sideload/data/keys) as <same stem>.keys.tar.gz[.enc] plus its own .sha256: the TOTP secrets in
#      the database are encrypted with it, so a database restored without it locks every MFA user out
#   -> optional off-site copy with rclone when RCLONE_REMOTE is set in .env (off by default); the key archive is copied
#      off-site only when it is encrypted
#   -> retention (each dump together with its key archive):
#        daily dumps: the newest of each of the 7 most recent days that have one, and the newest of each of the 4 most
#        recent ISO weeks that have one (they overlap for the current week);
#        pre-deploy dumps, counted apart so several deploys a day never evict the dailies or each other: the newest 10,
#        and every one younger than 48 hours;
#        everything else is deleted
#   -> one BackupHistory row (State Succeeded|Failed, StartedAt, FinishedAt, StorageKey, SizeBytes, Sha256, Note)
# Log: /var/log/sideload-backup.log.
# Exit: 0 ok; 3 local backup ok but the off-site copy failed; anything else = no usable backup was made.
#
# Restoring a backup older than the last BACKUP_PASSPHRASE rotation: BACKUP_PASSPHRASE_PREVIOUS in .env is tried after
# BACKUP_PASSPHRASE (passphrase_for).
# Decrypt by hand:  openssl enc -d -aes-256-cbc -pbkdf2 -iter 200000 -md sha256 -pass env:BACKUP_PASSPHRASE \
#                     -in sideload-....sql.gz.enc | gunzip > dump.sql
set -euo pipefail
# shellcheck source=deploy/setup.sh
. "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")/setup.sh"

BACKUP_LOG=/var/log/sideload-backup.log
# Group 1: date, group 2: time, group 3: "-predeploy-sha-..." for a pre-deploy dump.
BACKUP_NAME_RE='^sideload-([0-9]{8})-([0-9]{6})(-predeploy-sha-[0-9a-f]{7,40})?\.sql\.gz(\.enc)?$'
KEEP_DAILY=7
KEEP_WEEKLY=4
KEEP_PREDEPLOY=10
PREDEPLOY_MIN_AGE_HOURS=48
PBKDF2_ITER=200000
MIN_FREE_KB=1048576 # 1 GiB
# The ASP.NET Core Data Protection key ring ({Storage:Root}/keys): it encrypts the TOTP secrets stored in the database,
# so it is saved next to every dump. restore_keys gives it back to the app's user.
KEYS_DIR=$DIR/data/keys
DATA_OWNER="$DATA_UID:$DATA_UID"

# keys_name_for <dump name>: the key ring archive saved with that dump.
keys_name_for() {
  local stem=${1%%.sql.gz*} enc=""
  [[ "$1" == *.enc ]] && enc=.enc
  printf '%s.keys.tar.gz%s' "$stem" "$enc"
}

# retention_victims [daily] [weekly] [predeploy] [now, epoch seconds]: stdin = backup file names (any order, other
# names ignored); stdout = the dump names to delete (their .sha256 and key archives go with them).
retention_victims() {
  local keep_daily=${1:-$KEEP_DAILY} keep_weekly=${2:-$KEEP_WEEKLY} keep_predeploy=${3:-$KEEP_PREDEPLOY}
  local now=${4:-}
  [[ -n "$now" ]] || now=$(date -u +%s)
  local -A day_seen=() week_seen=()
  local days=0 weeks=0 predeploys=0 name d t w keep at
  while IFS= read -r name; do
    [[ "$name" =~ $BACKUP_NAME_RE ]] || continue
    d=${BASH_REMATCH[1]} t=${BASH_REMATCH[2]}
    keep=0
    if [[ -n "${BASH_REMATCH[3]}" ]]; then
      (( predeploys < keep_predeploy )) && keep=1
      predeploys=$((predeploys + 1))
      at=$(date -u -d "${d:0:4}-${d:4:2}-${d:6:2} ${t:0:2}:${t:2:2}:${t:4:2}" +%s)
      (( now - at < PREDEPLOY_MIN_AGE_HOURS * 3600 )) && keep=1
    else
      w=$(date -u -d "${d:0:4}-${d:4:2}-${d:6:2}" +%G-%V)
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
    fi
    (( keep )) || printf '%s\n' "$name"
  done < <(LC_ALL=C sort -r) # every name starts with sideload-YYYYMMDD-HHMMSS: newest first
}

# db_root <program> [args...]: runs the mysql client program (mysql or mysqldump) as root inside the db container, with
# stdin passed through. The root password is MYSQL_ROOT_PASSWORD of this shell (load_env: the value in .env), not the
# db container's own environment: the container keeps the value it was created with, so after a root password
# rotation (ALTER USER, new secret, redeploy) it would still hold the old one until the container is recreated
# (docs/runbooks.md, "Credential leak"). The password goes in as the first line of stdin, read by the container's shell
# (byte by byte, so the rest of stdin stays for the program) into MYSQL_PWD: never on a command line, where "ps" on
# the shared server would show it.
db_root() {
  [[ -n "${MYSQL_ROOT_PASSWORD:-}" ]] || die "MYSQL_ROOT_PASSWORD is not set (load_env reads it from $DIR/.env)"
  local program=$1; shift
  [[ "$program" == mysql || "$program" == mysqldump ]] || die "db_root: not a mysql client program: $program"
  # shellcheck disable=SC2016 # expanded inside the container
  { printf '%s\n' "$MYSQL_ROOT_PASSWORD"; cat; } \
    | compose exec -T db sh -c 'IFS= read -r MYSQL_PWD || exit 1; export MYSQL_PWD; exec "$0" -uroot "$@"' "$program" "$@"
}

# db_sql: SQL on stdin, run as root in the application database inside the db container; bare tab-separated values out.
db_sql() { db_root mysql -N -B --default-character-set=utf8mb4 "$DB_NAME"; }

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
  present=$(printf "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=DATABASE() AND table_name='BackupHistory';\n" | db_sql) || present=0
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

# maybe_encrypt: encrypt_stream when BACKUP_PASSPHRASE is set, otherwise a plain copy.
maybe_encrypt() { if [[ -n "${BACKUP_PASSPHRASE:-}" ]]; then encrypt_stream; else cat; fi; }

# passphrase_for <file>: the passphrase that decrypts an .enc backup file. Candidates: BACKUP_PASSPHRASE (the current
# one, used for every new backup), then BACKUP_PASSPHRASE_PREVIOUS (the one before the last rotation, kept in .env so
# backups made before it stay restorable until they age out; docs/runbooks.md, "Credential leak"). With one candidate
# it is used as is; with two, each is tried on the whole file (decrypts and decompresses) and the first that works wins.
passphrase_for() {
  local file=$1 p
  local -a candidates=()
  [[ -n "${BACKUP_PASSPHRASE:-}" ]] && candidates+=("$BACKUP_PASSPHRASE")
  [[ -n "${BACKUP_PASSPHRASE_PREVIOUS:-}" && "${BACKUP_PASSPHRASE_PREVIOUS}" != "${BACKUP_PASSPHRASE:-}" ]] \
    && candidates+=("$BACKUP_PASSPHRASE_PREVIOUS")
  (( ${#candidates[@]} > 0 )) || die "$file is encrypted but BACKUP_PASSPHRASE is not set"
  if (( ${#candidates[@]} == 1 )); then printf '%s' "${candidates[0]}"; return 0; fi
  for p in "${candidates[@]}"; do
    if BACKUP_PASSPHRASE=$p decrypt_stream < "$file" 2>/dev/null | gzip -t 2>/dev/null; then printf '%s' "$p"; return 0; fi
  done
  die "$file does not decrypt with BACKUP_PASSPHRASE or BACKUP_PASSPHRASE_PREVIOUS"
}

# decrypted <file>: the gzip bytes of a backup file (decrypted when it ends in .enc).
decrypted() {
  local file=$1 p
  if [[ "$file" == *.enc ]]; then
    p=$(passphrase_for "$file") || return 1
    BACKUP_PASSPHRASE=$p decrypt_stream < "$file"
  else
    cat "$file"
  fi
}

# dump_to <file>: the database, gzipped (and encrypted when BACKUP_PASSPHRASE is set), written to <file>.
dump_to() {
  db_root mysqldump --single-transaction --quick --routines --triggers --events --no-tablespaces --hex-blob \
    --set-gtid-purged=OFF --default-character-set=utf8mb4 "$DB_NAME" < /dev/null | gzip -6 | maybe_encrypt > "$1"
}

# plain_dump <file>: the SQL text of a backup file (decrypted when it ends in .enc).
plain_dump() { decrypted "$1" | gzip -dc; }

# dump_complete <file>: whether a backup file decrypts (with a passphrase passphrase_for accepts), decompresses and ends
# like a complete mysqldump ("-- Dump completed"). A restore checks it before it drops anything (docs/runbooks.md).
dump_complete() { [[ "$(plain_dump "$1" | tail -c 512)" == *"-- Dump completed"* ]]; }

# archive_keys <file>: the key ring folder as a tar.gz (encrypted when BACKUP_PASSPHRASE is set), written to <file>.
archive_keys() {
  tar -C "$(dirname "$KEYS_DIR")" -czf - "$(basename "$KEYS_DIR")" | maybe_encrypt > "$1"
}

# keys_listing <file>: the paths inside a key archive (fails when it does not decrypt or decompress).
keys_listing() { decrypted "$1" | tar -tzf -; }

# restore_keys <dump name>: puts the key ring saved with that backup back into KEYS_DIR, owned by the app's user. The
# current folder, if any, is moved aside (never deleted). Run it while the app is stopped (docs/runbooks.md).
restore_keys() {
  local name=$1 kname kfile aside
  [[ "$name" =~ $BACKUP_NAME_RE ]] || die "not a backup file name: $name"
  kname=$(keys_name_for "$name")
  kfile="$BACKUP_DIR/$kname"
  [[ -f "$kfile" && -f "$kfile.sha256" ]] || die "no key archive $kname (or its .sha256) in $BACKUP_DIR"
  (cd "$BACKUP_DIR" && sha256sum -c --status "$kname.sha256") || die "sha256 mismatch for $kname"
  keys_listing "$kfile" | grep -x "$(basename "$KEYS_DIR")/" >/dev/null || die "$kname does not contain $(basename "$KEYS_DIR")/"
  if [[ -e "$KEYS_DIR" ]]; then
    aside="$KEYS_DIR.before-restore-$(date -u +%Y%m%d-%H%M%S)"
    mv "$KEYS_DIR" "$aside"
    log "moved the current key ring aside: $aside"
  fi
  decrypted "$kfile" | tar -C "$(dirname "$KEYS_DIR")" -xzf - --no-same-owner
  chown -R "$DATA_OWNER" "$KEYS_DIR" || die "could not give $KEYS_DIR to $DATA_OWNER"
  chmod 700 "$KEYS_DIR"
  log "restored the key ring from $kname"
}

# remove_backup <dump name>: the dump, its key archive and both .sha256 files, here (and off-site when <remote> is set).
remove_backup() {
  local victim=$1 remote=${2:-} k f
  k=$(keys_name_for "$victim")
  for f in "$victim" "$victim.sha256" "$k" "$k.sha256"; do
    rm -f -- "${BACKUP_DIR:?}/${f:?}"
    if [[ -n "$remote" ]]; then rclone deletefile "$remote/$f" 2>/dev/null || true; fi
  done
}

backup_main() {
  [[ "$(id -u)" -eq 0 ]] || die "run as root"
  local deploy_tag=""
  case "${1:-}" in
    "") ;;
    --predeploy) valid_tag "${2:-}" || die "usage: backup.sh [--predeploy sha-<commit>]"; deploy_tag=$2 ;;
    *) die "usage: backup.sh [--predeploy sha-<commit>]" ;;
  esac
  exec > >(tee -a "$BACKUP_LOG") 2>&1
  log "== sideload backup${deploy_tag:+ before deploying $deploy_tag}"
  load_env
  umask 077
  install -d -m 700 -o root -g root "$BACKUP_DIR"

  local started stamp name tmp file sha size note offsite=off rc=0 avail kname ktmp kfile ksha keys=none
  started=$(date -u '+%F %T.%6N')
  stamp=$(date -u +%Y%m%d-%H%M%S)
  name="sideload-$stamp${deploy_tag:+-predeploy-$deploy_tag}.sql.gz"
  [[ -n "${BACKUP_PASSPHRASE:-}" ]] && name+=".enc"
  file="$BACKUP_DIR/$name"
  tmp="$BACKUP_DIR/.partial-$name" # same suffix as the final name (plain_dump decides by it)
  kname=$(keys_name_for "$name")
  kfile="$BACKUP_DIR/$kname"
  ktmp="$BACKUP_DIR/.partial-$kname"

  # shellcheck disable=SC2064
  trap "rm -f -- '$tmp' '$ktmp'" EXIT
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
  dump_complete "$tmp" || fail "the dump is incomplete or unreadable" "verify failed"

  if [[ -d "$KEYS_DIR" && -n "$(ls -A "$KEYS_DIR")" ]]; then
    archive_keys "$ktmp" || fail "archiving the key ring failed" "keys failed"
    keys_listing "$ktmp" | grep -x "$(basename "$KEYS_DIR")/" >/dev/null || fail "the key archive is unreadable" "keys verify failed"
    keys=yes
  else
    log "no Data Protection key ring in $KEYS_DIR yet (the app creates it on its first start): none saved"
  fi

  mv -f "$tmp" "$file"
  sha=$(sha256sum "$file" | cut -d' ' -f1)
  size=$(stat -c %s "$file")
  printf '%s  %s\n' "$sha" "$name" > "$file.sha256"
  log "wrote $name ($size bytes, sha256 $sha)"
  if [[ "$keys" == yes ]]; then
    mv -f "$ktmp" "$kfile"
    ksha=$(sha256sum "$kfile" | cut -d' ' -f1)
    printf '%s  %s\n' "$ksha" "$kname" > "$kfile.sha256"
    log "wrote $kname (sha256 $ksha)"
  fi

  local remote=${RCLONE_REMOTE:-}
  if [[ -n "$remote" ]]; then
    if command -v rclone >/dev/null && rclone copyto "$file" "$remote/$name" && rclone copyto "$file.sha256" "$remote/$name.sha256"; then
      offsite=uploaded
      log "copied off-site with rclone"
      if [[ "$keys" == yes && "$kname" == *.enc ]]; then
        if rclone copyto "$kfile" "$remote/$kname" && rclone copyto "$kfile.sha256" "$remote/$kname.sha256"; then
          log "copied the key archive off-site"
        else
          offsite=failed
          rc=3
          log "!! off-site copy of the key archive failed"
        fi
      elif [[ "$keys" == yes ]]; then
        log "!! the key archive is not encrypted (no BACKUP_PASSPHRASE): kept on this server only, not copied off-site"
      fi
    else
      offsite=failed
      rc=3
      log "!! off-site copy failed (is rclone installed and configured for root?)"
    fi
  fi

  local victim
  while IFS= read -r victim; do
    if [[ "$offsite" == uploaded ]]; then remove_backup "$victim" "$remote"; else remove_backup "$victim"; fi
    log "retention: removed $victim"
  done < <(find "$BACKUP_DIR" -maxdepth 1 -type f -printf '%f\n' | retention_victims "$KEEP_DAILY" "$KEEP_WEEKLY" "$KEEP_PREDEPLOY")

  note="encrypted=$([[ "$name" == *.enc ]] && echo yes || echo no), offsite=$offsite, keys=$keys"
  [[ -n "$deploy_tag" ]] && note+=", kind=predeploy"
  record_history Succeeded "$started" "$name" "$size" "$sha" "$note"
  log "== backup done: $name"
  exit "$rc"
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
  backup_main "$@"
fi
