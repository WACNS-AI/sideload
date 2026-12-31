#!/usr/bin/env bash
# Tests of the deploy scripts' logic, without Docker, a server or a database:
#   bash scripts/test-deploy.sh
# Covers: image tag validation, .env editing and --install-env, subnet overlap, MySQL image upgrades/downgrades (a
# refused change puts MYSQL_IMAGE back; the digest pin alone is not a change), the heal cron filter, backup retention
# (7 daily + 4 weekly, pre-deploy dumps apart), the BackupHistory SQL guard, backup encryption round trip and passphrase
# rotation (BACKUP_PASSPHRASE_PREVIOUS, drill --passphrase-stdin), the root password from .env on stdin (db_root), the
# key ring backup and restore, setup.sh main() end to end against a stubbed Docker (order of backup, database
# recreation, migration and .env update; every failure path), and the CI host-key helper.
# CI runs it (ci.yml, deploy.yml).
set -uo pipefail

REPO=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
tmp=$(mktemp -d)
trap '[[ -n "${KEEP_TMP:-}" ]] || rm -rf "$tmp"' EXIT
# Results go to files, not variables: many checks run inside ( ... ) subshells, whose variables die with them (a
# failure there once printed FAIL and still ended in PASS).
: > "$tmp/passed"
: > "$tmp/failed"
ok() { echo . >> "$tmp/passed"; }
bad() { echo . >> "$tmp/failed"; printf 'FAIL: %s\n' "$*"; }
check() { # check <description> <command...>: the command must succeed (in a subshell: die exits)
  local d=$1; shift
  if ( "$@" ) >/dev/null 2>&1; then ok; else bad "$d"; fi
}
refute() { # refute <description> <command...>: the command must fail
  local d=$1; shift
  if ( "$@" ) >/dev/null 2>&1; then bad "$d"; else ok; fi
}
equal() { # equal <description> <expected> <actual>
  if [[ "$2" == "$3" ]]; then ok; else bad "$1"; printf '  expected: %s\n  actual:   %s\n' "$2" "$3"; fi
}

# The deploy scripts are libraries when sourced: main() does not run.
# shellcheck source=deploy/backup.sh
. "$REPO/deploy/backup.sh"
set +e # the libraries enable errexit; the tests count failures instead

echo "== names"
equal "compose project" "sideload" "$PROJECT"
equal "server folder" "/opt/sideload" "$DIR"
equal "image" "ghcr.io/wacns-ai/sideload" "$IMAGE_REPO"
check "app service is not one kingshot's heal cron matches" bash -c "[[ '$APP_SERVICE' != app && '$APP_SERVICE' != app-staging ]]"
check "compose.yml defines the app service" grep -qx "  $APP_SERVICE:" "$REPO/deploy/compose.yml"
check "compose.yml defines the migrate service" grep -qx "  $MIGRATE_SERVICE:" "$REPO/deploy/compose.yml"
# shellcheck disable=SC2016
check "compose.yml's MySQL default is setup.sh's" grep -qF "\${MYSQL_IMAGE:-$DEFAULT_MYSQL_IMAGE}" "$REPO/deploy/compose.yml"
# shellcheck disable=SC2016
equal "APP_MEMORY_LIMIT sets the app's memory and swap caps alike, 3g by default" "2" \
  "$(grep -cE '^  mem(swap)?_limit: \$\{APP_MEMORY_LIMIT:-3g\}$' "$REPO/deploy/compose.yml")"
check "the deploy job writes APP_MEMORY_LIMIT into .env" grep -qE '^ +PUBLIC_BASE_URL .* APP_MEMORY_LIMIT; do$' "$REPO/.github/workflows/deploy.yml"

echo "== image tags"
check "short sha tag" valid_tag sha-1a2b3c4
check "12-char sha tag" valid_tag sha-1a2b3c4d5e6f
check "40-char sha tag" valid_tag "sha-$(printf 'a%.0s' {1..40})"
refute "6 hex digits" valid_tag sha-1a2b3c
refute "41 hex digits" valid_tag "sha-$(printf 'a%.0s' {1..41})"
refute "upper case" valid_tag sha-1A2B3C4
refute "latest" valid_tag latest
refute "injection" valid_tag 'sha-1a2b3c4;reboot'
refute "empty" valid_tag ""

echo "== .env editing"
env_file="$tmp/env"
printf "MYSQL_PASSWORD='abc'\nIMAGE_TAG='sha-0000000'\nOTHER='x'\n" > "$env_file"
(env_set "$env_file" IMAGE_TAG sha-1a2b3c4d5e6f) >/dev/null 2>&1
equal "IMAGE_TAG replaced once" "1" "$(grep -c '^IMAGE_TAG=' "$env_file")"
equal "IMAGE_TAG value" "IMAGE_TAG='sha-1a2b3c4d5e6f'" "$(grep '^IMAGE_TAG=' "$env_file")"
equal "other keys kept" "MYSQL_PASSWORD='abc'" "$(grep '^MYSQL_PASSWORD=' "$env_file")"
(env_set "$env_file" NEW_KEY value) >/dev/null 2>&1
equal "new key added" "NEW_KEY='value'" "$(grep '^NEW_KEY=' "$env_file")"
refute "quote in value refused" env_set "$env_file" IMAGE_TAG "a'b"
refute "lower-case key refused" env_set "$env_file" image_tag x
equal "refused edits change nothing" "IMAGE_TAG='sha-1a2b3c4d5e6f'" "$(grep '^IMAGE_TAG=' "$env_file")"
if [[ "$(uname -s)" == Linux ]]; then
  equal ".env stays mode 600" "600" "$(stat -c %a "$env_file")"
fi
# shellcheck source=/dev/null
(load_env_from() { set -a; . "$1"; set +a; printf '%s' "$IMAGE_TAG"; }; equal ".env sources in bash" "sha-1a2b3c4d5e6f" "$(load_env_from "$env_file")")
equal "env_get reads a value" "sha-1a2b3c4d5e6f" "$(env_get "$env_file" IMAGE_TAG)"
equal "env_get of a missing key is empty" "" "$(env_get "$env_file" MYSQL_IMAGE)"
equal "env_get of a missing file is empty" "" "$(env_get "$tmp/none" IMAGE_TAG)"

echo "== --install-env (the deploy job's .env keeps the running IMAGE_TAG)"
env_file="$tmp/install.env"
printf "MYSQL_PASSWORD='old'\nIMAGE_TAG='sha-aaaaaaaaaaaa'\nRCLONE_REMOTE='r2:x'\n" > "$env_file"
printf "MYSQL_PASSWORD='new-secret-value'\nPUBLIC_BASE_URL='https://sideload.wacns.com'\n" | (write_env "$env_file") >/dev/null 2>&1
equal "deploy values replace the file, IMAGE_TAG kept" \
  "MYSQL_PASSWORD='new-secret-value'|PUBLIC_BASE_URL='https://sideload.wacns.com'|IMAGE_TAG='sha-aaaaaaaaaaaa'" \
  "$(paste -sd'|' "$env_file")"
before=$(cat "$env_file")
out=$(printf "MYSQL_PASSWORD='p'\nIMAGE_TAG='sha-bbbbbbbbbbbb'\n" | (write_env "$env_file") 2>&1)
check "IMAGE_TAG from the deploy job refused" test -n "$out"
equal "refused input changes nothing" "$before" "$(cat "$env_file")"
out=$(printf "MYSQL_PASSWORD=unquoted-secret-1234\n" | (write_env "$env_file") 2>&1)
equal "a malformed line is refused" "1" "$(grep -c 'line 1 is not' <<< "$out")"
refute "the refusal never prints the value" grep -q 'unquoted-secret-1234' <<< "$out"
refute "a duplicate key is refused" bash -c ". '$REPO/deploy/setup.sh'; printf \"A='1'\nA='2'\n\" | write_env '$env_file'"
equal "refused input leaves no temp files" "1" "$(find "$tmp" -maxdepth 1 -name 'install.env*' | wc -l | tr -d ' ')"
rm -f "$tmp/first.env"
printf "MYSQL_PASSWORD='p'\n" | (write_env "$tmp/first.env") >/dev/null 2>&1
equal "first deploy: no IMAGE_TAG until setup.sh writes one" "MYSQL_PASSWORD='p'" "$(cat "$tmp/first.env")"

echo "== subnets"
check "default subnet valid" valid_cidr 172.31.250.0/24
refute "octet > 255" valid_cidr 172.31.256.0/24
refute "prefix 31" valid_cidr 172.31.250.0/31
refute "IPv6" valid_cidr fd00::/64
refute "kingshot's network does not overlap" cidr_overlap 172.31.250.0/24 172.30.0.0/24
check "a /16 that contains it overlaps" cidr_overlap 172.31.250.0/24 172.31.0.0/16
check "a /25 inside it overlaps" cidr_overlap 172.31.250.0/24 172.31.250.128/25
check "identical overlaps" cidr_overlap 172.31.250.0/24 172.31.250.0/24
refute "neighbour /24 does not overlap" cidr_overlap 172.31.250.0/24 172.31.251.0/24
refute "10/8 does not overlap" cidr_overlap 172.31.250.0/24 10.0.0.0/8
check "host bits ignored" cidr_overlap 172.31.250.77/24 172.31.250.200/32
(
  # A fake docker executable (subnet_conflicts runs it through xargs): our own network, kingshot's, and an overlap.
  mkdir -p "$tmp/bin"
  printf '#!/usr/bin/env bash\nif [[ "$1 $2" == "network ls" ]]; then printf "n1\\nn2\\nn3\\n"; else printf "sideload 172.31.250.0/24 \\nkingshot_default 172.30.0.0/24 \\nother 172.31.250.0/25 \\n"; fi\n' > "$tmp/bin/docker"
  chmod +x "$tmp/bin/docker"
  PATH="$tmp/bin:$PATH"
  equal "own network ignored, overlapping other reported" "other 172.31.250.0/25" "$(subnet_conflicts 172.31.250.0/24)"
)

echo "== MySQL image changes"
check "exact version" valid_mysql_image mysql:8.0.44
check "version with digest" valid_mysql_image "mysql:8.4.7@sha256:$(printf '%064d' 0)"
refute "latest refused" valid_mysql_image mysql:latest
refute "major only refused" valid_mysql_image mysql:8
refute "other image refused" valid_mysql_image mariadb:11.4.2
check "same version" mysql_change_ok mysql:8.0.44 mysql:8.0.44
check "patch upgrade" mysql_change_ok mysql:8.0.44 mysql:8.0.45
check "8.0 -> 8.4" mysql_change_ok mysql:8.0.44 mysql:8.4.3
check "numeric, not text, order" mysql_change_ok mysql:8.0.9 mysql:8.0.10
check "same version pinned by digest" mysql_change_ok mysql:8.0.44 "mysql:8.0.44@sha256:$(printf '%064d' 0)"
refute "8.4 -> 8.0 refused" mysql_change_ok mysql:8.4.3 mysql:8.0.44
refute "patch downgrade refused" mysql_change_ok mysql:8.0.44 mysql:8.0.43
refute "unknown running version refused" mysql_change_ok mysql:latest mysql:8.4.3

echo "== heal cron (never kingshot's service label, never a one-off)"
(
  CRON_DIR="$tmp/cron" LOGROTATE_DIR="$tmp/logrotate"
  mkdir -p "$CRON_DIR" "$LOGROTATE_DIR"
  install_cron
  heal=$(cat "$CRON_DIR/sideload-heal")
  check "filters this project" grep -q -- '--filter label=com.docker.compose.project=sideload ' <<< "$heal"
  check "filters the sideload-app service" grep -q -- '--filter label=com.docker.compose.service=sideload-app ' <<< "$heal"
  check "skips one-off containers" grep -q -- '--filter label=com.docker.compose.oneoff=False' <<< "$heal"
  refute "never the service label app" grep -q -- 'compose.service=app ' <<< "$heal"
  check "logs to /var/log/sideload-heal.log" grep -q '>> /var/log/sideload-heal.log' <<< "$heal"
  check "daily backup at 03:30" grep -q '^30 3 \* \* \* root /opt/sideload/backup.sh' "$CRON_DIR/sideload-backup"
  check "logrotate covers sideload logs" grep -q '^/var/log/sideload-\*.log {' "$LOGROTATE_DIR/sideload"
)

echo "== backup retention (7 daily + 4 weekly; pre-deploy dumps apart)"
now=$(date -u -d "2026-12-17 12:00:00" +%s)
names="$tmp/names"
: > "$names"
for i in $(seq 0 46); do # one nightly dump per day, 2026-11-01 .. 2026-12-17
  d=$(date -u -d "2026-11-01 + $i days" +%Y%m%d)
  echo "sideload-$d-033000.sql.gz" >> "$names"
done
for i in $(seq 1 12); do # old pre-deploy dumps, 2026-11-01 .. 2026-11-12
  printf 'sideload-202611%02d-120000-predeploy-sha-%012d.sql.gz\n' "$i" "$i" >> "$names"
done
{
  # Several deploys in the last two days (the review's case: they must not evict the nightly dumps or each other).
  echo "sideload-20261217-110000-predeploy-sha-bbbbbbbbbbbb.sql.gz.enc"
  echo "sideload-20261217-100000-predeploy-sha-aaaaaaaaaaaa.sql.gz"
  echo "sideload-20261216-090000-predeploy-sha-cccccccccccc.sql.gz"
  echo "sideload-20261215-130000-predeploy-sha-dddddddddddd.sql.gz" # 47 h old
  echo "sideload-20261215-110000-predeploy-sha-eeeeeeeeeeee.sql.gz" # 49 h old
  echo "unrelated.txt"
  echo ".partial-sideload-20261217-040000.sql.gz"
  echo "sideload-20261217-033000.sql.gz.sha256"
  echo "sideload-20261101-033000.keys.tar.gz"
  echo "ipahub-20261101-033000.sql.gz"
} >> "$names"
victims=$(retention_victims 7 4 10 "$now" < "$names" | LC_ALL=C sort)
kept=$(grep -vxF -f <(printf '%s\n' "$victims") "$names" | grep -E "$BACKUP_NAME_RE" | LC_ALL=C sort)
expected_kept=$(printf '%s\n' \
  sideload-20261108-120000-predeploy-sha-000000000008.sql.gz \
  sideload-20261109-120000-predeploy-sha-000000000009.sql.gz \
  sideload-20261110-120000-predeploy-sha-000000000010.sql.gz \
  sideload-20261111-120000-predeploy-sha-000000000011.sql.gz \
  sideload-20261112-120000-predeploy-sha-000000000012.sql.gz \
  sideload-20261129-033000.sql.gz \
  sideload-20261206-033000.sql.gz \
  sideload-20261211-033000.sql.gz \
  sideload-20261212-033000.sql.gz \
  sideload-20261213-033000.sql.gz \
  sideload-20261214-033000.sql.gz \
  sideload-20261215-033000.sql.gz \
  sideload-20261215-110000-predeploy-sha-eeeeeeeeeeee.sql.gz \
  sideload-20261215-130000-predeploy-sha-dddddddddddd.sql.gz \
  sideload-20261216-033000.sql.gz \
  sideload-20261216-090000-predeploy-sha-cccccccccccc.sql.gz \
  sideload-20261217-033000.sql.gz \
  sideload-20261217-100000-predeploy-sha-aaaaaaaaaaaa.sql.gz \
  sideload-20261217-110000-predeploy-sha-bbbbbbbbbbbb.sql.gz.enc | LC_ALL=C sort)
equal "kept: dailies by day and ISO week, the newest 10 pre-deploy dumps" "$expected_kept" "$kept"
check "the nightly dump of a day with deploys is kept" bash -c "! grep -qx sideload-20261217-033000.sql.gz <<< '$victims'"
check "the first deploy's backup of the day survives a second deploy" bash -c "! grep -qx sideload-20261217-100000-predeploy-sha-aaaaaaaaaaaa.sql.gz <<< '$victims'"
check "old pre-deploy dumps beyond 10 deleted" grep -qx sideload-20261101-120000-predeploy-sha-000000000001.sql.gz <<< "$victims"
refute "non-backup names never deleted" grep -qE 'unrelated|partial|sha256$|keys|^ipahub' <<< "$victims"
equal "nothing kept twice, nothing lost" "$(grep -cE "$BACKUP_NAME_RE" "$names")" "$(( $(wc -l <<< "$victims") + $(wc -l <<< "$kept") ))"
few=$(retention_victims 7 4 2 "$now" < "$names" | grep predeploy | LC_ALL=C sort)
check "48 h rule: a 47 h old pre-deploy dump is kept beyond the newest 2" bash -c "! grep -q dddddddddddd <<< '$few'"
check "48 h rule: a 49 h old one is not" grep -q eeeeeeeeeeee <<< "$few"
check "48 h rule: the newest 2 are kept" bash -c "! grep -qE 'aaaaaaaaaaaa|bbbbbbbbbbbb|cccccccccccc' <<< '$few'"
equal "empty input deletes nothing" "" "$(retention_victims 7 4 10 "$now" < /dev/null)"
equal "a single dump is kept" "" "$(echo sideload-20261217-033000.sql.gz | retention_victims 7 4 10 "$now")"
equal "key archive of a dump" "sideload-20261217-033000.keys.tar.gz" "$(keys_name_for sideload-20261217-033000.sql.gz)"
equal "key archive of an encrypted pre-deploy dump" "sideload-20261217-100000-predeploy-sha-aaaaaaaaaaaa.keys.tar.gz.enc" \
  "$(keys_name_for sideload-20261217-100000-predeploy-sha-aaaaaaaaaaaa.sql.gz.enc)"
(
  BACKUP_DIR="$tmp/rm"
  mkdir -p "$BACKUP_DIR"
  for f in sideload-20261101-033000.sql.gz sideload-20261101-033000.sql.gz.sha256 sideload-20261101-033000.keys.tar.gz \
           sideload-20261101-033000.keys.tar.gz.sha256 sideload-20261102-033000.sql.gz sideload-20261102-033000.keys.tar.gz; do
    : > "$BACKUP_DIR/$f"
  done
  remove_backup sideload-20261101-033000.sql.gz
  equal "a removed dump takes its checksum and key archive along, nothing else" \
    "sideload-20261102-033000.keys.tar.gz sideload-20261102-033000.sql.gz" "$(ls "$BACKUP_DIR" | LC_ALL=C sort | paste -sd' ')"
)

echo "== BackupHistory SQL guard"
capture="$tmp/sql"
: > "$capture"
db_sql() { local sql; sql=$(cat); printf '%s\n' "$sql" >> "$capture"; [[ "$sql" == SELECT* ]] && echo 1; return 0; }
started='2026-12-17 03:30:00.123456'
sha=$(printf '%064d' 0 | tr 0 a)
check "valid row recorded" record_history Succeeded "$started" sideload-20261217-033000.sql.gz 12345 "$sha" "encrypted=no, offsite=off, keys=yes"
check "INSERT issued" grep -q "^INSERT INTO BackupHistory .*'Succeeded', 'sideload-20261217-033000.sql.gz', 12345, '$sha', 'encrypted=no, offsite=off, keys=yes');$" "$capture"
check "pre-deploy row recorded" record_history Succeeded "$started" sideload-20261217-033000-predeploy-sha-1a2b3c4d5e6f.sql.gz.enc 1 "$sha" "encrypted=yes, offsite=off, keys=none, kind=predeploy"
check "failed row with NULLs" record_history Failed "$started" "" "" "" "dump failed"
check "NULLs written as NULL" grep -q "'Failed', NULL, NULL, NULL, 'dump failed');$" "$capture"
: > "$capture"
refute "quote in name refused" record_history Succeeded "$started" "sideload-x'; DROP TABLE Users; --" 1 "$sha" ok
refute "bad state refused" record_history "Succeeded'" "$started" sideload-20261217-033000.sql.gz 1 "$sha" ok
refute "bad size refused" record_history Succeeded "$started" sideload-20261217-033000.sql.gz "1 OR 1" "$sha" ok
refute "bad sha refused" record_history Succeeded "$started" sideload-20261217-033000.sql.gz 1 "zz" ok
refute "bad note refused" record_history Succeeded "$started" sideload-20261217-033000.sql.gz 1 "$sha" "it's"
refute "bad time refused" record_history Succeeded "now()" sideload-20261217-033000.sql.gz 1 "$sha" ok
refute "bad pre-deploy tag refused" record_history Succeeded "$started" "sideload-20261217-033000-predeploy-sha-x';.sql.gz" 1 "$sha" ok
equal "nothing reached the database for refused rows" "" "$(cat "$capture")"
db_sql() { cat >/dev/null; echo 0; }
check "missing table is skipped, not an error" record_history Succeeded "$started" sideload-20261217-033000.sql.gz 1 "$sha" ok

echo "== backup encryption round trip"
if command -v openssl >/dev/null; then
  printf -- '-- MySQL dump\nINSERT INTO t VALUES (1);\n-- Dump completed on 2026-12-17\n' | gzip > "$tmp/plain.sql.gz"
  export BACKUP_PASSPHRASE='test-passphrase-0123456789'
  gzip -dc "$tmp/plain.sql.gz" | gzip | encrypt_stream > "$tmp/x.sql.gz.enc"
  equal "decrypts to the dump" "$(gzip -dc "$tmp/plain.sql.gz")" "$(plain_dump "$tmp/x.sql.gz.enc")"
  check "encrypted file is not gzip" bash -c "! gzip -t '$tmp/x.sql.gz.enc' 2>/dev/null"
  equal "wrong passphrase yields no dump" "" \
    "$(BACKUP_PASSPHRASE='wrong-passphrase-0123456789' plain_dump "$tmp/x.sql.gz.enc" 2>/dev/null | tail -c 100 | grep -o 'Dump completed')"
  unset BACKUP_PASSPHRASE
  refute "encrypted file without passphrase refused" bash -c ". '$REPO/deploy/backup.sh'; plain_dump '$tmp/x.sql.gz.enc'"
  equal "plain file read as is" "$(gzip -dc "$tmp/plain.sql.gz")" "$(plain_dump "$tmp/plain.sql.gz")"
else
  echo "   skipped: openssl not installed"
fi

echo "== db_root: the root password from .env, on stdin, never on a command line"
(
  # "compose exec -T db sh -c <script> <program> <args>" runs the script for real in a local sh; a fake mysql prints
  # the password it got and the stdin left for it.
  mkdir -p "$tmp/fakebin"
  printf '#!/bin/sh\necho "pwd=$MYSQL_PWD args=$*"\ncat\n' > "$tmp/fakebin/mysql"
  chmod +x "$tmp/fakebin/mysql"
  PATH="$tmp/fakebin:$PATH"
  # The real db_sql (an earlier section replaced it with a stub).
  # shellcheck source=deploy/backup.sh
  . "$REPO/deploy/backup.sh"
  set +e
  compose() { [[ "$1 $2 $3" == "exec -T db" ]] || return 9; shift 3; printf '%s\n' "$*" >> "$tmp/dbroot-args"; "$@"; }
  export MYSQL_ROOT_PASSWORD='fromDotEnv0123456789'
  out=$(printf 'SELECT 1;\nSELECT 2;\n' | db_sql)
  equal "the program gets the password and the rest of stdin" \
    "pwd=fromDotEnv0123456789 args=-uroot -N -B --default-character-set=utf8mb4 ipahub|SELECT 1;|SELECT 2;" "$(paste -sd'|' <<< "$out")"
  refute "the password is not in the compose arguments" grep -q fromDotEnv0123456789 "$tmp/dbroot-args"
  refute "only mysql and mysqldump" db_root sh -c 'echo x'
  unset MYSQL_ROOT_PASSWORD
  refute "no password from .env: refused, nothing run" bash -c ". '$REPO/deploy/backup.sh'; compose() { echo ran; }; echo 'SELECT 1;' | db_sql"
)

echo "== BACKUP_PASSPHRASE rotation: older backups stay restorable"
if command -v openssl >/dev/null; then
  printf -- '-- MySQL dump\nINSERT INTO t VALUES (1);\n-- Dump completed on 2026-12-17\n' | gzip > "$tmp/rot.sql.gz"
  (export BACKUP_PASSPHRASE='old-passphrase-0123456789'; encrypt_stream < "$tmp/rot.sql.gz" > "$tmp/old.sql.gz.enc")
  (export BACKUP_PASSPHRASE='new-passphrase-0123456789'; encrypt_stream < "$tmp/rot.sql.gz" > "$tmp/new.sql.gz.enc")
  want=$(gzip -dc "$tmp/rot.sql.gz")
  equal "old backup, previous passphrase kept: restorable" "$want" \
    "$(BACKUP_PASSPHRASE='new-passphrase-0123456789' BACKUP_PASSPHRASE_PREVIOUS='old-passphrase-0123456789' plain_dump "$tmp/old.sql.gz.enc")"
  equal "new backup with both set: the current passphrase" "$want" \
    "$(BACKUP_PASSPHRASE='new-passphrase-0123456789' BACKUP_PASSPHRASE_PREVIOUS='old-passphrase-0123456789' plain_dump "$tmp/new.sql.gz.enc")"
  refute "old backup without the previous passphrase: not restorable" bash -c \
    ". '$REPO/deploy/backup.sh'; BACKUP_PASSPHRASE='new-passphrase-0123456789' plain_dump '$tmp/old.sql.gz.enc' | grep -q 'Dump completed'"
  refute "neither passphrase fits: refused" bash -c \
    ". '$REPO/deploy/backup.sh'; export BACKUP_PASSPHRASE='x-passphrase-0123456789' BACKUP_PASSPHRASE_PREVIOUS='y-passphrase-0123456789'; plain_dump '$tmp/old.sql.gz.enc' >/dev/null"
  equal "the passphrase is chosen, not printed elsewhere" "old-passphrase-0123456789" \
    "$(BACKUP_PASSPHRASE='new-passphrase-0123456789' BACKUP_PASSPHRASE_PREVIOUS='old-passphrase-0123456789' passphrase_for "$tmp/old.sql.gz.enc")"
  # Encryption turned off (no current passphrase), PREVIOUS kept: the older encrypted backups still restore
  # (.github/workflows/deploy.yml accepts PREVIOUS alone).
  equal "previous passphrase alone restores an old backup" "$want" \
    "$(unset BACKUP_PASSPHRASE; BACKUP_PASSPHRASE_PREVIOUS='old-passphrase-0123456789' plain_dump "$tmp/old.sql.gz.enc")"
  check "previous passphrase alone: dump_complete" bash -c \
    ". '$REPO/deploy/backup.sh'; unset BACKUP_PASSPHRASE; export BACKUP_PASSPHRASE_PREVIOUS='old-passphrase-0123456789'; dump_complete '$tmp/old.sql.gz.enc'"

  # dump_complete is the restore runbook's gate before DROP DATABASE: a passphrase typed wrong, a wrong file or a
  # truncated dump must fail it, even where passphrase_for hands back its only candidate untested.
  check "dump_complete: current passphrase, complete dump" bash -c \
    ". '$REPO/deploy/backup.sh'; export BACKUP_PASSPHRASE='new-passphrase-0123456789'; dump_complete '$tmp/new.sql.gz.enc'"
  check "dump_complete: old backup, typed previous passphrase right" bash -c \
    ". '$REPO/deploy/backup.sh'; export BACKUP_PASSPHRASE='new-passphrase-0123456789' BACKUP_PASSPHRASE_PREVIOUS='old-passphrase-0123456789'; dump_complete '$tmp/old.sql.gz.enc'"
  refute "dump_complete: old backup, typed previous passphrase mistyped" bash -c \
    ". '$REPO/deploy/backup.sh'; export BACKUP_PASSPHRASE='new-passphrase-0123456789' BACKUP_PASSPHRASE_PREVIOUS='old-passphrase-012345678x'; dump_complete '$tmp/old.sql.gz.enc'"
  refute "dump_complete: the only candidate is wrong" bash -c \
    ". '$REPO/deploy/backup.sh'; unset BACKUP_PASSPHRASE; export BACKUP_PASSPHRASE_PREVIOUS='old-passphrase-012345678x'; dump_complete '$tmp/old.sql.gz.enc'"
  refute "dump_complete: encrypted file, no passphrase at all" bash -c \
    ". '$REPO/deploy/backup.sh'; unset BACKUP_PASSPHRASE BACKUP_PASSPHRASE_PREVIOUS; dump_complete '$tmp/old.sql.gz.enc'"
  printf -- '-- MySQL dump\nINSERT INTO t VALUES (1);\n' | gzip > "$tmp/truncated.sql.gz"
  refute "dump_complete: plain dump without its last line" bash -c \
    ". '$REPO/deploy/backup.sh'; dump_complete '$tmp/truncated.sql.gz'"
  head -c 20 "$tmp/rot.sql.gz" > "$tmp/cut.sql.gz"
  refute "dump_complete: plain dump cut short" bash -c ". '$REPO/deploy/backup.sh'; dump_complete '$tmp/cut.sql.gz'"
  check "dump_complete: plain complete dump" bash -c ". '$REPO/deploy/backup.sh'; dump_complete '$tmp/rot.sql.gz'"
else
  echo "   skipped: openssl not installed"
fi

echo "== backup, key ring and restore drill, end to end with Docker stubbed"
# Runs backup_main, restore_keys and drill_main for real (traps, files, checksums, encryption, retention, history rows)
# against a fake "docker compose exec" / "docker" that print a small dump and answer the sanity queries.
sim="$tmp/sim"
mkdir -p "$sim/backups" "$sim/data/keys"
printf '<key id="1"/>\n' > "$sim/data/keys/key-1.xml"
(
  # shellcheck source=deploy/restore-drill.sh
  . "$REPO/deploy/restore-drill.sh"
  set +e
  id() { echo 0; }
  load_env() { :; }
  BACKUP_DIR="$sim/backups" BACKUP_LOG="$sim/backup.log" DRILL_LOG="$sim/drill.log" KEYS_DIR="$sim/data/keys"
  DATA_OWNER="$(command id -u):$(command id -g)"
  export BACKUP_PASSPHRASE='sim-passphrase-0123456789'
  # The root password as load_env reads it from .env (the db container's own environment may hold an older one).
  export MYSQL_ROOT_PASSWORD='simRootPassword0123'
  : > "$sim/history"
  compose() { # the only Docker access backup.sh has: mysqldump prints a dump, mysql reads SQL
    local pw
    IFS= read -r pw || pw=""
    printf '%s\n' "$pw" >> "$sim/root-pw-lines"
    printf '%s\n' "$*" >> "$sim/compose-args"
    if [[ "$*" == *mysqldump* ]]; then cat >/dev/null; printf -- '-- MySQL dump\nCREATE TABLE t (i INT);\n-- Dump completed on now\n'
    else cat >/dev/null; fi
  }
  db_sql() { local sql; sql=$(cat); printf '%s\n' "$sql" >> "$sim/history"; [[ "$sql" == SELECT* ]] && echo 1; return 0; }
  for d in 20261201 20261202; do : > "$sim/backups/sideload-$d-033000.sql.gz"; done # old dumps for retention
  ( backup_main ) > /dev/null 2>&1
  echo "backup_exit=$?" > "$sim/result"
  ( backup_main --predeploy sha-1a2b3c4d5e6f ) > /dev/null 2>&1
  echo "predeploy_exit=$?" >> "$sim/result"
  ( backup_main --predeploy 'sha-x;reboot' ) > /dev/null 2>&1
  echo "bad_predeploy_exit=$?" >> "$sim/result"
  made=$(find "$sim/backups" -maxdepth 1 -name 'sideload-*.sql.gz.enc' ! -name '*predeploy*' -printf '%f\n')
  # The key ring is lost (new server): restore it from the backup.
  rm -rf "$sim/data/keys"
  ( restore_keys "$made" ) > "$sim/restore-keys.out" 2>&1
  echo "restore_keys_exit=$?" >> "$sim/result"
  printf '<key id="2"/>\n' > "$sim/data/keys/key-2.xml"
  ( restore_keys "$made" ) >> "$sim/restore-keys.out" 2>&1
  echo "restore_keys_again_exit=$?" >> "$sim/result"
  docker() { [[ "$1" == exec && "$*" == *" -i "* ]] && cat > "$sim/loaded.sql"; return 0; }
  drill_sql() { case "$1" in *information_schema*) echo 1 ;; "SELECT 1") echo 1 ;; *) echo 3 ;; esac; }
  ( drill_main "$made" ) > /dev/null 2>&1
  echo "drill_exit=$?" >> "$sim/result"
  ( drill_main ) > /dev/null 2>&1 # newest backup: the pre-deploy one
  echo "drill_newest_exit=$?" >> "$sim/result"
  # The passphrase was rotated twice since this backup: .env (load_env runs inside drill_main and wins over anything set
  # before) holds neither; --passphrase-stdin supplies it.
  load_env() { BACKUP_PASSPHRASE='rotated-passphrase-0123456789'; BACKUP_PASSPHRASE_PREVIOUS='between-passphrase-0123456789'; export BACKUP_PASSPHRASE BACKUP_PASSPHRASE_PREVIOUS; }
  ( drill_main "$made" ) < /dev/null > /dev/null 2>&1
  echo "drill_rotated_exit=$?" >> "$sim/result"
  ( printf 'sim-passphrase-0123456789\n' | drill_main --passphrase-stdin "$made" ) > /dev/null 2>&1
  echo "drill_rotated_stdin_exit=$?" >> "$sim/result"
  load_env() { :; }
  drill_sql() { case "$1" in *table_name=\'Publications\'*) echo 0 ;; *information_schema*) echo 1 ;; *) echo 3 ;; esac; }
  ( drill_main "$made" ) > /dev/null 2>&1
  echo "drill_missing_table_exit=$?" >> "$sim/result"
  k="$sim/backups/${made%.sql.gz.enc}.keys.tar.gz.enc"
  cp "$k" "$sim/pristine-keys"
  printf 'garbage' >> "$k"
  drill_sql() { case "$1" in *information_schema*) echo 1 ;; "SELECT 1") echo 1 ;; *) echo 3 ;; esac; }
  ( drill_main "$made" ) > /dev/null 2>&1
  echo "drill_bad_keys_exit=$?" >> "$sim/result"
  mv -f "$sim/pristine-keys" "$k"
)
made=$(find "$sim/backups" -maxdepth 1 -name 'sideload-*.sql.gz.enc' ! -name '*predeploy*' -printf '%f\n')
predeploy=$(find "$sim/backups" -maxdepth 1 -name 'sideload-*-predeploy-sha-1a2b3c4d5e6f.sql.gz.enc' -printf '%f\n')
keys="${made%.sql.gz.enc}.keys.tar.gz.enc"
equal "backup exit code" "backup_exit=0" "$(grep '^backup_exit' "$sim/result")"
equal "root password from .env reaches the container on stdin, every call" "simRootPassword0123" "$(sort -u "$sim/root-pw-lines")"
refute "root password never in a command line" grep -q 'simRootPassword0123' "$sim/compose-args"
check "mysqldump runs through db_root" grep -q '^exec -T db sh -c .*read -r MYSQL_PWD.* mysqldump .*--single-transaction.* ipahub$' "$sim/compose-args"
check "one encrypted dump written" test -n "$made"
check "checksum file verifies" bash -c "cd '$sim/backups' && sha256sum -c --status '$made.sha256'"
refute "no partial file left" bash -c "ls -A '$sim/backups' | grep -q partial"
check "the dump decrypts" bash -c "BACKUP_PASSPHRASE='sim-passphrase-0123456789'; export BACKUP_PASSPHRASE; . '$REPO/deploy/backup.sh'; plain_dump '$sim/backups/$made' | grep -q 'Dump completed'"
check "retention kept the two old dumps (within 7 days with dumps)" test -f "$sim/backups/sideload-20261201-033000.sql.gz"
check "history row Succeeded" grep -q "'Succeeded', '$made', [0-9]*, '[0-9a-f]\{64\}', 'encrypted=yes, offsite=off, keys=yes');" "$sim/history"
check "key ring archived next to the dump" test -f "$sim/backups/$keys"
check "key archive checksum verifies" bash -c "cd '$sim/backups' && sha256sum -c --status '$keys.sha256'"
check "key archive is encrypted" bash -c "! gzip -t '$sim/backups/$keys' 2>/dev/null"
check "key archive holds the key" bash -c "BACKUP_PASSPHRASE='sim-passphrase-0123456789'; export BACKUP_PASSPHRASE; . '$REPO/deploy/backup.sh'; keys_listing '$sim/backups/$keys' | grep -qx 'keys/key-1.xml'"
equal "pre-deploy backup exit code" "predeploy_exit=0" "$(grep '^predeploy_exit' "$sim/result")"
check "pre-deploy dump named after the image" test -n "$predeploy"
check "pre-deploy history row" grep -q "'Succeeded', '$predeploy', .*'encrypted=yes, offsite=off, keys=yes, kind=predeploy');" "$sim/history"
refute "bad pre-deploy tag refused" grep -q '^bad_predeploy_exit=0' "$sim/result"
equal "key ring restored" "restore_keys_exit=0" "$(grep '^restore_keys_exit' "$sim/result")"
equal "restored key content" '<key id="1"/>' "$(cat "$sim/data/keys/key-1.xml" 2>/dev/null)"
equal "a second restore moves the current ring aside" "restore_keys_again_exit=0" "$(grep '^restore_keys_again_exit' "$sim/result")"
check "the ring moved aside is kept" bash -c "ls -d '$sim/data/keys.before-restore-'*/key-2.xml"
refute "the moved-aside key is not in the restored ring" test -f "$sim/data/keys/key-2.xml"
equal "drill exit code" "drill_exit=0" "$(grep '^drill_exit' "$sim/result")"
check "drill loaded the dump" grep -q 'Dump completed' "$sim/loaded.sql"
check "drill recorded Passed" grep -q "RestoreStatus = 'Passed' WHERE StorageKey = '$made'" "$sim/history"
check "drill log has the result" grep -q 'result: Passed' "$sim/drill.log"
check "drill log has row counts" grep -q 'Sources=3' "$sim/drill.log"
check "drill checked the key archive" grep -q "key ring archive ok: $keys" "$sim/drill.log"
equal "drill of the newest backup" "drill_newest_exit=0" "$(grep '^drill_newest_exit' "$sim/result")"
equal "drill of a backup older than two passphrase rotations fails without the old passphrase" "drill_rotated_exit=1" "$(grep '^drill_rotated_exit' "$sim/result")"
equal "drill with --passphrase-stdin restores it" "drill_rotated_stdin_exit=0" "$(grep '^drill_rotated_stdin_exit' "$sim/result")"
check "the newest backup is the pre-deploy one" grep -q "RestoreStatus = 'Passed' WHERE StorageKey = '$predeploy'" "$sim/history"
equal "missing table fails the drill" "drill_missing_table_exit=1" "$(grep missing_table "$sim/result")"
check "failed drill recorded Failed" grep -q "RestoreStatus = 'Failed' WHERE StorageKey = '$made'" "$sim/history"
equal "a damaged key archive fails the drill" "drill_bad_keys_exit=1" "$(grep bad_keys "$sim/result")"

echo "== setup.sh main(), end to end with Docker stubbed"
# deploy_sim <name>: runs setup.sh main sha-bbbbbbbbbbbb in a fresh folder against stubs and prints its exit code.
# Inputs: SIM_ENV (initial .env lines), SIM_DB_EXISTS (yes|no), SIM_DB_IMAGE / SIM_DB_STATE (the db container),
# SIM_PREV (the running app tag), SIM_BACKUP_RC, SIM_FAIL (a compose argument pattern that fails), SIM_UNHEALTHY
# ("<service> tag=<tag>" that never turns healthy). Every compose call is logged with the IMAGE_TAG it saw and the
# IMAGE_TAG in .env at that moment, so the tests can check order and .env state.
NEW=sha-bbbbbbbbbbbb OLD=sha-aaaaaaaaaaaa
deploy_sim() {
  local d="$tmp/deploy-$1"
  mkdir -p "$d"
  printf '%s' "${SIM_ENV:-}" > "$d/.env"
  : > "$d/compose.yml"
  : > "$d/calls"
  [[ "${SIM_DB_EXISTS:-yes}" == yes ]] && mkdir -p "$d/mysql/ipahub"
  printf '#!/usr/bin/env bash\necho "backup $*" >> "$(dirname "$0")/calls"\nexit "${SIM_BACKUP_RC:-0}"\n' > "$d/backup.sh"
  chmod +x "$d/backup.sh"
  (
    # shellcheck source=deploy/setup.sh
    . "$REPO/deploy/setup.sh" # errexit stays on, as on the server
    DIR=$d MYSQL_DIR=$d/mysql BACKUP_DIR=$d/backups DEPLOY_LOG=$d/deploy.log
    id() { echo 0; }
    uname() { echo aarch64; }
    chown() { :; }
    install() { mkdir -p "${!#}"; }
    sleep() { :; }
    registry_login() { :; }
    subnet_conflicts() { :; }
    install_cron() { echo "install_cron" >> "$DIR/calls"; }
    remove_old_images() { :; }
    curl() { echo '{"db":"ok"}'; }
    running_tag() { printf '%s' "${SIM_PREV:-}"; }
    container_image() { printf '%s' "${SIM_DB_IMAGE:-}"; }
    health_of() { printf '%s' "${SIM_DB_STATE:-healthy}"; }
    wait_healthy() { echo "wait_healthy $1 tag=$IMAGE_TAG" >> "$DIR/calls"; [[ "$1 tag=$IMAGE_TAG" != "${SIM_UNHEALTHY:-none}" ]]; }
    compose() {
      case "$*" in
        "ps -a -q db") if [[ -n "${SIM_DB_IMAGE:-}" ]]; then echo dbid; fi; return 0 ;;
        ps*|logs*) return 0 ;;
      esac
      echo "compose $* tag=$IMAGE_TAG env=$(env_get "$DIR/.env" IMAGE_TAG)" >> "$DIR/calls"
      # shellcheck disable=SC2053 # SIM_FAIL is a glob pattern on purpose
      [[ -z "${SIM_FAIL:-}" || "$*" != $SIM_FAIL ]]
    }
    main "$NEW"
  ) > "$d/out" 2>&1
  echo $?
}
line_of() { grep -n -m1 -F -- "$2" "$tmp/deploy-$1/calls" | cut -d: -f1; } # line_of <sim> <text>: first line number
before() { # before <sim> <text a> <text b>: a appears, and before b
  local a b
  a=$(line_of "$1" "$2"); b=$(line_of "$1" "$3")
  [[ -n "$a" && -n "$b" && "$a" -lt "$b" ]]
}
has() { grep -qF -- "$2" "$tmp/deploy-$1/calls"; }
env_tag() { env_get "$tmp/deploy-$1/.env" IMAGE_TAG; }
export SIM_BACKUP_RC=0
base_env="MYSQL_PASSWORD='p'
IMAGE_TAG='$OLD'
"

rc=$(SIM_ENV=$base_env SIM_PREV=$OLD SIM_DB_IMAGE=mysql:8.0.44 deploy_sim ok)
equal "deploy: exit 0" "0" "$rc"
check "deploy: backup before the db container is touched" before ok "backup --predeploy $NEW" "compose up -d db"
check "deploy: backup before migrations" before ok "backup --predeploy $NEW" "compose run --rm --no-deps migrate"
check "deploy: migrations run the new image while .env still names the old one" has ok "compose run --rm --no-deps migrate tag=$NEW env=$OLD"
check "deploy: .env names the new image only once its migrations succeeded" has ok "compose up -d --remove-orphans tag=$NEW env=$NEW"
check "deploy: the app service is sideload-app" has ok "wait_healthy sideload-app tag=$NEW"
check "deploy: cron installed" has ok "install_cron"
equal "deploy: final .env tag" "$NEW" "$(env_tag ok)"
refute "deploy: the app is never migrated by an app one-off" has ok "run --rm --no-deps sideload-app"

rc=$(SIM_ENV=$base_env SIM_PREV=$OLD SIM_DB_IMAGE=mysql:8.0.44 SIM_BACKUP_RC=1 deploy_sim nobackup)
equal "failed backup: exit 1" "1" "$rc"
refute "failed backup: no migration" has nobackup "compose run"
refute "failed backup: db container untouched" has nobackup "compose up -d db"
refute "failed backup: nothing started" has nobackup "--remove-orphans"
equal "failed backup: .env keeps the running tag" "$OLD" "$(env_tag nobackup)"
rc=$(SIM_ENV=$base_env SIM_PREV=$OLD SIM_DB_IMAGE=mysql:8.0.44 SIM_BACKUP_RC=3 deploy_sim offsite)
equal "off-site copy failed but local backup ok: deploy goes on" "0" "$rc"

rc=$(SIM_ENV=$base_env SIM_PREV=$OLD SIM_DB_IMAGE=mysql:8.0.44 SIM_FAIL="run --rm --no-deps migrate" deploy_sim nomigrate)
equal "failed migration: exit 1" "1" "$rc"
equal "failed migration: .env keeps the running tag" "$OLD" "$(env_tag nomigrate)"
refute "failed migration: nothing started" has nomigrate "--remove-orphans"

rc=$(SIM_ENV=$base_env SIM_PREV=$OLD SIM_DB_IMAGE=mysql:8.0.44 SIM_FAIL="up -d --remove-orphans" deploy_sim noup)
equal "failed compose up: exit 1" "1" "$rc"
check "failed compose up: the previous image is started again" has noup "compose up -d --no-deps sideload-app cloudflared tag=$OLD env=$OLD"
equal "failed compose up: .env back on the previous tag" "$OLD" "$(env_tag noup)"

rc=$(SIM_ENV=$base_env SIM_PREV=$OLD SIM_DB_IMAGE=mysql:8.0.44 SIM_UNHEALTHY="sideload-app tag=$NEW" deploy_sim unhealthy)
equal "unhealthy app: exit 1" "1" "$rc"
check "unhealthy app: the previous image is started again" has unhealthy "compose up -d --no-deps sideload-app cloudflared tag=$OLD env=$OLD"
check "unhealthy app: and waited for" has unhealthy "wait_healthy sideload-app tag=$OLD"
equal "unhealthy app: .env back on the previous tag" "$OLD" "$(env_tag unhealthy)"

rc=$(SIM_ENV=$base_env SIM_PREV=$OLD SIM_DB_IMAGE=mysql:8.4.3 deploy_sim downgrade)
equal "MYSQL_IMAGE dropped from .env after an 8.4 upgrade: refused" "1" "$rc"
refute "downgrade: no backup, db untouched, no migration" grep -qE 'backup|up -d db|compose run' "$tmp/deploy-downgrade/calls"
check "downgrade: says why" grep -q 'refusing to change the database image from mysql:8.4.3 to mysql:8.0.44' "$tmp/deploy-downgrade/out"
equal "downgrade: .env keeps the running tag" "$OLD" "$(env_tag downgrade)"
equal "downgrade: MYSQL_IMAGE in .env set back to the running image (a later dc up -d db cannot downgrade)" "mysql:8.4.3" \
  "$(env_get "$tmp/deploy-downgrade/.env" MYSQL_IMAGE)"
rc=$(SIM_ENV="${base_env}MYSQL_IMAGE='mysql:8.0.44'
" SIM_PREV=$OLD SIM_DB_IMAGE=mysql:8.4.3 deploy_sim lowered)
equal "MYSQL_IMAGE lowered by mistake: refused" "1" "$rc"
equal "lowered: MYSQL_IMAGE back to the running image" "mysql:8.4.3" "$(env_get "$tmp/deploy-lowered/.env" MYSQL_IMAGE)"
equal "lowered: one MYSQL_IMAGE line" "1" "$(grep -c '^MYSQL_IMAGE=' "$tmp/deploy-lowered/.env")"
check "lowered: the other values stay" grep -qx "MYSQL_PASSWORD='p'" "$tmp/deploy-lowered/.env"
rc=$(SIM_ENV=$base_env SIM_PREV=$OLD SIM_DB_IMAGE=mysql:8.0.44 deploy_sim pinned)
equal "an unpinned 8.0.44 container and the pinned default: a normal deploy" "0" "$rc"
equal "pinned: MYSQL_IMAGE not written" "" "$(env_get "$tmp/deploy-pinned/.env" MYSQL_IMAGE)"
rc=$(SIM_ENV=$base_env SIM_PREV=$OLD SIM_DB_IMAGE=mysql:8.0.44 SIM_DB_STATE=exited deploy_sim pinned-stopped)
equal "stopped db, same version, only the digest pin differs: started, then backed up" "0" "$rc"
check "pinned-stopped: started before the backup" before pinned-stopped "compose up -d db" "backup --predeploy $NEW"
check "same_mysql_version ignores the digest" same_mysql_version mysql:8.0.44 "$DEFAULT_MYSQL_IMAGE"
refute "same_mysql_version compares versions" same_mysql_version mysql:8.0.44 mysql:8.0.45

rc=$(SIM_ENV="${base_env}MYSQL_IMAGE='mysql:8.4.3'
" SIM_PREV=$OLD SIM_DB_IMAGE=mysql:8.0.44 deploy_sim upgrade)
equal "MySQL upgrade through MYSQL_IMAGE: exit 0" "0" "$rc"
check "MySQL upgrade: backup taken from the old container before it is recreated" before upgrade "backup --predeploy $NEW" "compose up -d db"
rc=$(SIM_ENV="${base_env}MYSQL_IMAGE='mysql:8.4.3'
" SIM_PREV=$OLD SIM_DB_IMAGE=mysql:8.0.44 SIM_DB_STATE=exited deploy_sim upgrade-stopped)
equal "MySQL upgrade with the db container stopped: refused (no backup possible first)" "1" "$rc"
refute "MySQL upgrade with the db stopped: db untouched" has upgrade-stopped "compose up -d db"
equal "MySQL upgrade with the db stopped: MYSQL_IMAGE back to the running image" "mysql:8.0.44" \
  "$(env_get "$tmp/deploy-upgrade-stopped/.env" MYSQL_IMAGE)"
rc=$(SIM_ENV="${base_env}MYSQL_IMAGE='mysql:latest'
" SIM_PREV=$OLD SIM_DB_IMAGE=mysql:8.0.44 deploy_sim badimage)
equal "MYSQL_IMAGE without an exact version: refused" "1" "$rc"

rc=$(SIM_ENV=$base_env SIM_PREV=$OLD SIM_DB_IMAGE=mysql:8.0.44 SIM_DB_STATE=exited deploy_sim dbstopped)
equal "db container stopped, same image: started, then backed up" "0" "$rc"
check "db stopped: started before the backup (the dump needs it)" before dbstopped "compose up -d db" "backup --predeploy $NEW"

rc=$(SIM_ENV="MYSQL_PASSWORD='p'
" SIM_DB_EXISTS=no deploy_sim first)
equal "first deploy: exit 0" "0" "$rc"
refute "first deploy: no backup of a database that does not exist" has first "backup"
check "first deploy: migrations before .env has a tag" grep -qxF "compose run --rm --no-deps migrate tag=$NEW env=" "$tmp/deploy-first/calls"
equal "first deploy: .env gets the tag" "$NEW" "$(env_tag first)"

echo "== CI host-key helper"
kh="$REPO/scripts/ci/known-hosts.sh"
key='ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl'
equal "bare key bound to the host" "server.example.com $key" "$(printf '%s\n' "$key" | bash "$kh" server.example.com)"
equal "known_hosts line kept" "other.example.com $key" "$(printf 'other.example.com %s\n' "$key" | bash "$kh" server.example.com)"
equal "CRLF and blank lines tolerated" "server.example.com $key" "$(printf '\r\n%s\r\n\r\n' "$key" | bash "$kh" server.example.com)"
equal "several keys" "2" "$(printf '%s\nserver.example.com ecdsa-sha2-nistp256 AAAAE2VjZHNh=\n' "$key" | bash "$kh" server.example.com | wc -l | tr -d ' ')"
refute "garbage refused" bash -c "printf 'not a key\n' | bash '$kh' server.example.com"
refute "empty refused" bash -c "printf '' | bash '$kh' server.example.com"
refute "bad host refused" bash -c "printf '%s\n' '$key' | bash '$kh' 'evil host'"

echo
# A daily and a pre-deploy dump written in the same second: the later file is the newest (not the name's '.' vs '-').
tie=$(mktemp -d)
touch -d '2026-12-17 03:30:00' "$tie/sideload-20261217-033000.sql.gz.enc"
touch -d '2026-12-17 03:30:00.5' "$tie/sideload-20261217-033000-predeploy-sha-1a2b3c4d5e6f.sql.gz.enc"
equal "same-second tie: newest is the later file" "sideload-20261217-033000-predeploy-sha-1a2b3c4d5e6f.sql.gz.enc" \
  "$(BACKUP_DIR=$tie bash -c ". '$REPO/deploy/restore-drill.sh'; BACKUP_DIR='$tie'; newest_backup")"
touch -d '2026-12-17 03:30:01' "$tie/sideload-20261217-033000.sql.gz.enc"
equal "same-second tie: the daily wins when it is written later" "sideload-20261217-033000.sql.gz.enc" \
  "$(bash -c ". '$REPO/deploy/restore-drill.sh'; BACKUP_DIR='$tie'; newest_backup")"
rm -rf "$tie"

pass=$(wc -l < "$tmp/passed" | tr -d ' ')
fail=$(wc -l < "$tmp/failed" | tr -d ' ')
if (( fail > 0 )); then
  echo "test-deploy: FAILED ($fail failed, $pass passed)"
  exit 1
fi
echo "test-deploy: PASS ($pass checks)"
