#!/usr/bin/env bash
# Static checks of the deploy files and the rules of the shared server (AGENTS.md, docs/deploy.md):
#   bash scripts/lint-deploy.sh
# - every shell script parses (bash -n); shellcheck runs too when it is installed
# - compose.yml and the workflows parse as YAML (when python3 with PyYAML is available)
# - compose.yml: project/network "sideload", the app service never named "app"/"app-staging" (kingshot's heal cron
#   restarts those in every project), no migration on app start, the migration one-off without a health check
# - no server-wide prune, no other project's folder, no compose call without "-p sideload", no published port
# - no leftover pre-rename server path or image name
# - workflows never echo a secret; every action pinned to a full commit SHA; every Dockerfile base image, the default
#   MySQL and cloudflared images of compose.yml and the workflows' service images by digest
# - MySQL runs without a binary log (--skip-log-bin, docs/deploy.md "Database settings")
# - both workflows run the vulnerable-package gate before anything is built or deployed
# - no public IPv4 address (the server's address is a secret) in deploy files, workflows or docs
set -uo pipefail

REPO=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO" || exit 1
fail=0
problem() { fail=1; printf 'FAIL: %s\n' "$*"; }
# code_lines <files...>: non-comment lines as "file:line: text" (comments and blank lines dropped).
code_lines() { grep -nH -vE '^[[:blank:]]*(#|$)' "$@" 2>/dev/null; }

scripts=(deploy/*.sh scripts/*.sh scripts/ci/*.sh)
workflows=(.github/workflows/*.yml)

echo "== bash -n"
for f in "${scripts[@]}"; do bash -n "$f" || problem "$f does not parse"; done

if command -v shellcheck >/dev/null; then
  echo "== shellcheck"
  shellcheck -x -S warning "${scripts[@]}" || problem "shellcheck warnings"
else
  echo "== shellcheck: not installed, skipped"
fi

PY=""
for candidate in python3 python; do
  if command -v "$candidate" >/dev/null && "$candidate" -c 'import yaml' 2>/dev/null; then PY=$candidate; break; fi
done
if [[ -n "$PY" ]]; then
  echo "== YAML"
  for f in deploy/compose.yml "${workflows[@]}"; do
    "$PY" -c 'import sys, yaml; yaml.safe_load(open(sys.argv[1], encoding="utf-8"))' "$f" || problem "$f is not valid YAML"
  done
  "$PY" - <<'PY' || problem "compose.yml structure"
import sys, yaml
c = yaml.safe_load(open("deploy/compose.yml", encoding="utf-8"))
errors = []
services = c.get("services", {})
if c.get("name") != "sideload": errors.append("top-level name must be sideload")
if set(services) != {"db", "sideload-app", "migrate", "cloudflared"}:
    errors.append("services must be db, sideload-app, migrate, cloudflared")
# kingshot's heal cron: docker ps --filter health=unhealthy --filter label=com.docker.compose.service=app|app-staging
for forbidden in ("app", "app-staging"):
    if forbidden in services: errors.append(f"no service may be named {forbidden} (kingshot's heal cron restarts it)")
for name, s in services.items():
    if "ports" in s: errors.append(f"{name} publishes a port")
    if "network_mode" in s: errors.append(f"{name} uses network_mode")
    if "mem_limit" not in s: errors.append(f"{name} has no mem_limit")
    if s.get("logging", {}).get("options", {}).get("max-size") != "10m": errors.append(f"{name} logging not capped")
    if name != "db" and s.get("networks") not in (["sideload"], {"sideload": {"aliases": ["app"]}}):
        errors.append(f"{name} must be on the sideload network only")
for name in ("sideload-app", "migrate"):
    s = services.get(name, {})
    for key, want in (("read_only", True), ("cap_drop", ["ALL"]), ("pids_limit", 512)):
        if s.get(key) != want: errors.append(f"{name} {key} must be {want}")
    if "no-new-privileges:true" not in s.get("security_opt", []): errors.append(f"{name} needs no-new-privileges")
    if str(s.get("environment", {}).get("Database__MigrateOnStart")).lower() != "false":
        errors.append(f"{name} must set Database__MigrateOnStart to false (only the backup-gated migrate one-off migrates)")
app = services.get("sideload-app", {})
if app.get("networks") != {"sideload": {"aliases": ["app"]}}:
    errors.append("sideload-app needs the network alias app (the tunnel's target is http://app:8080)")
migrate = services.get("migrate", {})
if migrate.get("profiles") != ["migrate"]: errors.append("migrate must be in the migrate profile (never started by up)")
if migrate.get("healthcheck") != {"disable": True}: errors.append("migrate must disable the image's health check")
if migrate.get("command") != ["--migrate"]: errors.append("migrate must run --migrate")
if migrate.get("image") != app.get("image"): errors.append("migrate must use the app's image")
if migrate.get("restart") not in (None, "no"): errors.append("migrate must not restart")
net = c.get("networks", {}).get("sideload", {})
if net.get("name") != "sideload": errors.append("the network must be named sideload")
for e in errors: print("  " + e)
sys.exit(1 if errors else 0)
PY
else
  echo "== YAML: python3 with PyYAML not available, skipped"
fi

echo "== shared-server rules"
files=(deploy/*.sh deploy/compose.yml "${workflows[@]}")
if code_lines "${files[@]}" | grep -E '(system|image|volume|network|container|builder)[[:blank:]]+prune'; then
  problem "a server-wide prune command (never allowed on the shared server)"
fi
if code_lines "${files[@]}" | grep -E '/opt/(kingshot|ipabot)'; then
  problem "a reference to another project's folder outside comments"
fi
if code_lines deploy/*.sh "${workflows[@]}" | grep -E 'docker[[:blank:]]+compose' | grep -vE -- '-p[[:blank:]]+("\$PROJECT"|sideload)'; then
  problem "a docker compose call without -p sideload (use the compose() wrapper in deploy/setup.sh)"
fi
if grep -nHE '/opt/ipahub|ipahub-mysql|wacns-ai/ipahub|WACNS-AI/ipahub|ipahub\.example\.com|IPAHUB_SUBNET|cron\.d/ipahub|log/ipahub' \
    deploy/* "${workflows[@]}" Dockerfile scripts/new-secrets.sh scripts/check.sh scripts/test-deploy.sh scripts/ci/*.sh docs/deploy.md docs/runbooks.md docs/operations.md docs/security.md; then
  problem "a pre-rename path or name (the product is Sideload: /opt/sideload, ghcr.io/wacns-ai/sideload, SIDELOAD_SUBNET)"
fi
if code_lines deploy/*.sh "${workflows[@]}" | grep -E 'compose[[:blank:]]+down'; then
  problem "compose down (removes containers; use the runbooks)"
fi
if code_lines "${workflows[@]}" | grep -E '(echo|printf)[^|]*\$\{\{[[:blank:]]*secrets\.'; then
  problem "a workflow prints a secret expression"
fi
if code_lines "${workflows[@]}" | grep -E 'run:.*\$\{\{[[:blank:]]*secrets\.'; then
  problem "a secret expanded inside a run script (pass it through env:)"
fi

echo "== supply chain pins"
if code_lines "${workflows[@]}" | grep -E 'uses:' | grep -vE 'uses:[[:blank:]]+[A-Za-z0-9_.-]+/[A-Za-z0-9_./-]+@[0-9a-f]{40}([[:blank:]]+#.*)?$'; then
  problem "an action not pinned to a full commit SHA"
fi
if grep -nE '^[[:blank:]]*FROM[[:blank:]]' Dockerfile | grep -vE '@sha256:[0-9a-f]{64}'; then
  problem "a Dockerfile base image not pinned by digest"
fi
# compose.yml: every image except the app's own (a sha- tag that setup.sh checks) carries a digest, also in its default.
if grep -nE '^[[:blank:]]*image:' deploy/compose.yml | grep -v 'ghcr.io/wacns-ai/sideload:' | grep -vE '@sha256:[0-9a-f]{64}\}?[[:blank:]]*$'; then
  problem "a compose.yml image (or its default) not pinned by digest"
fi
mysql_default=$(sed -n 's/^DEFAULT_MYSQL_IMAGE=//p' deploy/setup.sh)
[[ "$mysql_default" =~ ^mysql:[0-9]+\.[0-9]+\.[0-9]+@sha256:[0-9a-f]{64}$ ]] || problem "DEFAULT_MYSQL_IMAGE in deploy/setup.sh must be mysql:X.Y.Z@sha256:<digest>"
grep -qF -- "\${MYSQL_IMAGE:-$mysql_default}" deploy/compose.yml || problem "compose.yml's MySQL default is not DEFAULT_MYSQL_IMAGE of deploy/setup.sh"
if code_lines "${workflows[@]}" | grep -E '^[^:]+:[0-9]+:[[:blank:]]+image:[[:blank:]]*mysql' | grep -vE '@sha256:[0-9a-f]{64}'; then
  problem "a workflow service image not pinned by digest"
fi

echo "== database settings"
# MySQL 8 enables the binary log by default (30 days kept); there is no replica, so it would only fill the shared disk.
grep -qE '^[[:blank:]]+- --skip-log-bin[[:blank:]]*$' deploy/compose.yml || problem "compose.yml: the db command must include --skip-log-bin"
grep -qF -- '--skip-log-bin' deploy/restore-drill.sh || problem "restore-drill.sh: the throwaway MySQL must run with --skip-log-bin"

echo "== vulnerable-package gate"
for wf in .github/workflows/ci.yml .github/workflows/deploy.yml; do
  code_lines "$wf" | grep -E 'run:[[:blank:]]+bash scripts/ci/vulnerable-packages\.sh' >/dev/null || problem "$wf does not run scripts/ci/vulnerable-packages.sh"
done

echo "== no public IPv4 addresses"
docs=(deploy/* "${workflows[@]}" README.md docs/*.md docs/adr/*.md)
while IFS= read -r hit; do
  ip=${hit##*:}
  case "$ip" in
    10.*|127.*|0.0.0.0|169.254.*|192.168.*|192.0.2.*|198.51.100.*|203.0.113.*) continue ;;
    172.1[6-9].*|172.2[0-9].*|172.3[01].*) continue ;;
  esac
  problem "public IPv4 address in $hit"
done < <(grep -oHE '\b([0-9]{1,3}\.){3}[0-9]{1,3}\b' "${docs[@]}" 2>/dev/null)

echo
if (( fail )); then echo "lint-deploy: FAILED"; exit 1; fi
echo "lint-deploy: PASS"
