#!/usr/bin/env bash
# Tests of the deploy scripts' pure logic, without Docker, a server or a database:
#   bash scripts/test-deploy.sh
# Covers: image tag validation, .env editing, subnet overlap, backup retention (7 daily + 4 weekly), the BackupHistory
# SQL guard, backup encryption round trip, and the CI host-key helper. CI runs it (ci.yml, deploy.yml).
set -uo pipefail

REPO=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
pass=0
fail=0
ok() { pass=$((pass + 1)); }
bad() { fail=$((fail + 1)); printf 'FAIL: %s\n' "$*"; }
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

tmp=$(mktemp -d)
trap '[[ -n "${KEEP_TMP:-}" ]] || rm -rf "$tmp"' EXIT

# The deploy scripts are libraries when sourced: main() does not run.
# shellcheck source=deploy/backup.sh
. "$REPO/deploy/backup.sh"
set +e # the libraries enable errexit; the tests count failures instead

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

echo "== backup retention (7 daily + 4 weekly)"
names="$tmp/names"
: > "$names"
for i in $(seq 0 46); do # one nightly dump per day, 2026-11-01 .. 2026-12-17
  d=$(date -u -d "2026-11-01 + $i days" +%Y%m%d)
  echo "ipahub-$d-033000.sql.gz" >> "$names"
done
{
  echo "ipahub-20261217-101500.sql.gz" # deploy-time dumps (setup.sh): several per day must not evict the dailies
  echo "ipahub-20261216-120000.sql.gz"
  echo "ipahub-20261216-120001.sql.gz.enc"
  echo "unrelated.txt"
  echo ".partial-ipahub-20261217-040000.sql.gz"
  echo "ipahub-20261217-033000.sql.gz.sha256"
} >> "$names"
victims=$(retention_victims 7 4 < "$names" | LC_ALL=C sort)
kept=$(grep -vxF -f <(printf '%s\n' "$victims") "$names" | grep -E "$BACKUP_NAME_RE" | LC_ALL=C sort)
expected_kept=$(printf '%s\n' \
  ipahub-20261129-033000.sql.gz \
  ipahub-20261206-033000.sql.gz \
  ipahub-20261211-033000.sql.gz \
  ipahub-20261212-033000.sql.gz \
  ipahub-20261213-033000.sql.gz \
  ipahub-20261214-033000.sql.gz \
  ipahub-20261215-033000.sql.gz \
  ipahub-20261216-120001.sql.gz.enc \
  ipahub-20261217-101500.sql.gz | LC_ALL=C sort)
equal "kept: newest per day for 7 days + newest per ISO week for 4 weeks" "$expected_kept" "$kept"
check "older same-day dump deleted" grep -qx ipahub-20261217-033000.sql.gz <<< "$victims"
refute "non-backup names never deleted" grep -qE 'unrelated|partial|sha256$' <<< "$victims"
equal "nothing kept twice, nothing lost" "$(grep -cE "$BACKUP_NAME_RE" "$names")" "$(( $(wc -l <<< "$victims") + $(wc -l <<< "$kept") ))"
equal "empty input deletes nothing" "" "$(retention_victims 7 4 < /dev/null)"
equal "a single dump is kept" "" "$(echo ipahub-20261217-033000.sql.gz | retention_victims 7 4)"

echo "== BackupHistory SQL guard"
capture="$tmp/sql"
: > "$capture"
db_sql() { local sql; sql=$(cat); printf '%s\n' "$sql" >> "$capture"; [[ "$sql" == SELECT* ]] && echo 1; return 0; }
started='2026-12-17 03:30:00.123456'
sha=$(printf '%064d' 0 | tr 0 a)
check "valid row recorded" record_history Succeeded "$started" ipahub-20261217-033000.sql.gz 12345 "$sha" "encrypted=no, offsite=off"
check "INSERT issued" grep -q "^INSERT INTO BackupHistory .*'Succeeded', 'ipahub-20261217-033000.sql.gz', 12345, '$sha', 'encrypted=no, offsite=off');$" "$capture"
check "failed row with NULLs" record_history Failed "$started" "" "" "" "dump failed"
check "NULLs written as NULL" grep -q "'Failed', NULL, NULL, NULL, 'dump failed');$" "$capture"
: > "$capture"
refute "quote in name refused" record_history Succeeded "$started" "ipahub-x'; DROP TABLE Users; --" 1 "$sha" ok
refute "bad state refused" record_history "Succeeded'" "$started" ipahub-20261217-033000.sql.gz 1 "$sha" ok
refute "bad size refused" record_history Succeeded "$started" ipahub-20261217-033000.sql.gz "1 OR 1" "$sha" ok
refute "bad sha refused" record_history Succeeded "$started" ipahub-20261217-033000.sql.gz 1 "zz" ok
refute "bad note refused" record_history Succeeded "$started" ipahub-20261217-033000.sql.gz 1 "$sha" "it's"
refute "bad time refused" record_history Succeeded "now()" ipahub-20261217-033000.sql.gz 1 "$sha" ok
equal "nothing reached the database for refused rows" "" "$(cat "$capture")"
db_sql() { cat >/dev/null; echo 0; }
check "missing table is skipped, not an error" record_history Succeeded "$started" ipahub-20261217-033000.sql.gz 1 "$sha" ok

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

echo "== backup and restore drill, end to end with Docker stubbed"
# Runs backup_main and drill_main for real (traps, files, checksums, encryption, retention, history rows) against a
# fake "docker compose exec" / "docker" that print a small dump and answer the sanity queries.
sim="$tmp/sim"
mkdir -p "$sim/backups"
(
  # shellcheck source=deploy/restore-drill.sh
  . "$REPO/deploy/restore-drill.sh"
  set +e
  id() { echo 0; }
  load_env() { :; }
  BACKUP_DIR="$sim/backups" BACKUP_LOG="$sim/backup.log" DRILL_LOG="$sim/drill.log"
  export BACKUP_PASSPHRASE='sim-passphrase-0123456789'
  : > "$sim/history"
  compose() { # the only Docker access backup.sh has: mysqldump prints a dump, mysql reads SQL
    if [[ "$*" == *mysqldump* ]]; then printf -- '-- MySQL dump\nCREATE TABLE t (i INT);\n-- Dump completed on now\n'
    else cat >/dev/null; fi
  }
  db_sql() { local sql; sql=$(cat); printf '%s\n' "$sql" >> "$sim/history"; [[ "$sql" == SELECT* ]] && echo 1; return 0; }
  for d in 20261201 20261202; do : > "$sim/backups/ipahub-$d-033000.sql.gz"; done # old dumps for retention
  ( backup_main ) > /dev/null 2>&1
  echo "backup_exit=$?" > "$sim/result"
  docker() { [[ "$1" == exec && "$*" == *" -i "* ]] && cat > "$sim/loaded.sql"; return 0; }
  drill_sql() { case "$1" in *information_schema*) echo 1 ;; "SELECT 1") echo 1 ;; *) echo 3 ;; esac; }
  ( drill_main ) > /dev/null 2>&1
  echo "drill_exit=$?" >> "$sim/result"
  drill_sql() { case "$1" in *table_name=\'Publications\'*) echo 0 ;; *information_schema*) echo 1 ;; *) echo 3 ;; esac; }
  ( drill_main ) > /dev/null 2>&1
  echo "drill_missing_table_exit=$?" >> "$sim/result"
)
made=$(find "$sim/backups" -maxdepth 1 -name 'ipahub-*.sql.gz.enc' -printf '%f\n')
equal "backup exit code" "backup_exit=0" "$(grep backup_exit "$sim/result")"
check "one encrypted dump written" test -n "$made"
check "checksum file verifies" bash -c "cd '$sim/backups' && sha256sum -c --status '$made.sha256'"
refute "no partial file left" bash -c "ls -A '$sim/backups' | grep -q partial"
check "the dump decrypts" bash -c "BACKUP_PASSPHRASE='sim-passphrase-0123456789'; export BACKUP_PASSPHRASE; . '$REPO/deploy/backup.sh'; plain_dump '$sim/backups/$made' | grep -q 'Dump completed'"
check "retention kept the two old dumps (within 7 days with dumps)" test -f "$sim/backups/ipahub-20261201-033000.sql.gz"
check "history row Succeeded" grep -q "'Succeeded', '$made', [0-9]*, '[0-9a-f]\{64\}', 'encrypted=yes, offsite=off');" "$sim/history"
equal "drill exit code" "drill_exit=0" "$(grep '^drill_exit' "$sim/result")"
check "drill loaded the dump" grep -q 'Dump completed' "$sim/loaded.sql"
check "drill recorded Passed" grep -q "RestoreStatus = 'Passed' WHERE StorageKey = '$made'" "$sim/history"
check "drill log has the result" grep -q 'result: Passed' "$sim/drill.log"
check "drill log has row counts" grep -q 'Sources=3' "$sim/drill.log"
equal "missing table fails the drill" "drill_missing_table_exit=1" "$(grep missing_table "$sim/result")"
check "failed drill recorded Failed" grep -q "RestoreStatus = 'Failed' WHERE StorageKey = '$made'" "$sim/history"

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
if (( fail > 0 )); then
  echo "test-deploy: FAILED ($fail failed, $pass passed)"
  exit 1
fi
echo "test-deploy: PASS ($pass checks)"
