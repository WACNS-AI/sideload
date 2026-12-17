#!/usr/bin/env bash
# Local check before a pull request: build, all tests, and the deploy scripts' tests and lint.
#   bash scripts/check.sh
# MySQL integration tests run only when IPAHUB_TEST_MYSQL holds a server-level connection string, e.g.
#   IPAHUB_TEST_MYSQL='Server=127.0.0.1;Port=3306;User ID=root;Password=...;' bash scripts/check.sh
# (optionally IPAHUB_TEST_DB_PREFIX for a server whose test user may only create databases with a given prefix).
# Without it they are reported as skipped, and this script says so: a green run without MySQL is a partial check.
set -uo pipefail

REPO=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO" || exit 1
export DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1

status=0
step() { printf '\n== %s\n' "$1"; }
run() { "$@" || status=1; }

step "build"
dotnet build IPAHub.slnx -c Release || { echo "check: FAILED (build)"; exit 1; }

step "tests"
if [[ -n "${IPAHUB_TEST_MYSQL:-}" ]]; then
  echo "MySQL integration tests: ON"
else
  echo "MySQL integration tests: OFF (IPAHUB_TEST_MYSQL not set; they will be skipped)"
fi
run dotnet test IPAHub.slnx -c Release --no-build

step "deploy scripts"
run bash scripts/test-deploy.sh
run bash scripts/lint-deploy.sh

echo
if (( status != 0 )); then
  echo "check: FAILED"
  exit 1
fi
if [[ -z "${IPAHUB_TEST_MYSQL:-}" ]]; then
  echo "check: PASS without MySQL (integration tests skipped)"
else
  echo "check: PASS"
fi
