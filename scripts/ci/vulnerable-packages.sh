#!/usr/bin/env bash
# vulnerable-packages.sh [solution]: lists known-vulnerable NuGet packages (direct and transitive) and fails when any
# has High or Critical severity. "dotnet list package --vulnerable" exits 0 even when it finds some, so its JSON output
# is parsed here. Needs a restored solution and jq.
set -euo pipefail

solution=${1:-IPAHub.slnx}
command -v jq >/dev/null || { echo "vulnerable-packages.sh: jq is required" >&2; exit 1; }
out=$(mktemp)
trap 'rm -f "$out"' EXIT

dotnet list "$solution" package --vulnerable --include-transitive --format json > "$out"

problems=$(jq -r '[.problems[]? | if type == "object" then "\(.level // "problem"): \(.text // tostring)" else tostring end] | unique | .[]' "$out")
[[ -z "$problems" ]] || printf 'dotnet list reported:\n%s\n' "$problems"

findings=$(jq -r '
  [ .projects[]? | .frameworks[]? | (.topLevelPackages[]?, .transitivePackages[]?) | . as $p
    | .vulnerabilities[]? | "\(.severity)\t\($p.id) \($p.resolvedVersion)\t\(.advisoryurl)" ]
  | unique | .[]' "$out")

if [[ -z "$findings" ]]; then
  echo "no known-vulnerable packages"
  exit 0
fi
printf 'known-vulnerable packages (severity, package, advisory):\n%s\n' "$findings"
if grep -qiE '^(high|critical)[[:blank:]]' <<< "$findings"; then
  echo "FAIL: High or Critical vulnerabilities above. Update the package in Directory.Packages.props." >&2
  exit 1
fi
echo "only Low/Moderate findings: not failing"
