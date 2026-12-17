#!/usr/bin/env bash
# known-hosts.sh <host>: turns the DEPLOY_SSH_HOST_KEY secret (on stdin) into known_hosts lines (on stdout).
# The secret may hold known_hosts lines ("<host> ssh-ed25519 AAAA...") or bare keys ("ssh-ed25519 AAAA..."), one per
# line; bare keys are bound to <host>. Anything else is rejected, so a malformed secret fails the deploy instead of
# silently disabling host-key checking. Prints nothing secret (host keys are public, but they are not echoed either).
set -euo pipefail

host=${1:-}
[[ "$host" =~ ^[A-Za-z0-9.-]+$ ]] || { echo "known-hosts.sh: DEPLOY_HOST must be a host name or IPv4 address" >&2; exit 1; }

key_type='(ssh-(ed25519|rsa|dss)|ecdsa-sha2-nistp(256|384|521)|sk-(ssh-ed25519|ecdsa-sha2-nistp256)@openssh\.com)'
bare_re="^${key_type}[[:blank:]]+[A-Za-z0-9+/]+=*([[:blank:]].*)?$"
line_re="^[^[:blank:]#]+[[:blank:]]+${key_type}[[:blank:]]+[A-Za-z0-9+/]+=*([[:blank:]].*)?$"

count=0
while IFS= read -r line || [[ -n "$line" ]]; do
  line=${line%$'\r'}
  [[ -z "${line//[[:space:]]/}" || "$line" == \#* ]] && continue
  if [[ "$line" =~ $bare_re ]]; then
    printf '%s %s\n' "$host" "$line"
  elif [[ "$line" =~ $line_re ]]; then
    printf '%s\n' "$line"
  else
    echo "known-hosts.sh: line $((count + 1)) of DEPLOY_SSH_HOST_KEY is neither a known_hosts line nor a public key" >&2
    exit 1
  fi
  count=$((count + 1))
done
(( count > 0 )) || { echo "known-hosts.sh: DEPLOY_SSH_HOST_KEY is empty" >&2; exit 1; }
