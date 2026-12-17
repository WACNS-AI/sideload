#!/usr/bin/env bash
# Static checks of the deploy files and the rules of the shared server (AGENTS.md, docs/deploy.md):
#   bash scripts/lint-deploy.sh
# - every shell script parses (bash -n); shellcheck runs too when it is installed
# - compose.yml and the workflows parse as YAML (when python3 with PyYAML is available)
# - no server-wide prune, no other project's folder, no compose call without "-p ipahub", no published port
# - workflows never echo a secret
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
if c.get("name") != "ipahub": errors.append("top-level name must be ipahub")
if set(c.get("services", {})) != {"db", "app", "cloudflared"}: errors.append("services must be db, app, cloudflared")
for name, s in c.get("services", {}).items():
    if "ports" in s: errors.append(f"{name} publishes a port")
    if "network_mode" in s: errors.append(f"{name} uses network_mode")
    if "mem_limit" not in s: errors.append(f"{name} has no mem_limit")
    if s.get("logging", {}).get("options", {}).get("max-size") != "10m": errors.append(f"{name} logging not capped")
app = c["services"]["app"]
for key, want in (("read_only", True), ("cap_drop", ["ALL"]), ("pids_limit", 512)):
    if app.get(key) != want: errors.append(f"app {key} must be {want}")
if "no-new-privileges:true" not in app.get("security_opt", []): errors.append("app needs no-new-privileges")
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
if code_lines deploy/*.sh "${workflows[@]}" | grep -E 'docker[[:blank:]]+compose' | grep -vE -- '-p[[:blank:]]+("\$PROJECT"|ipahub)'; then
  problem "a docker compose call without -p ipahub (use the compose() wrapper in deploy/setup.sh)"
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
