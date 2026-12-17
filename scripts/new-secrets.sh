#!/usr/bin/env bash
# Sets the GitHub Actions secrets (and two variables) that .github/workflows/deploy.yml needs, on WACNS-AI/sideload.
# Run on your own PC with the GitHub CLI signed in (gh auth login). Values never appear on screen or on disk here:
# generated ones go straight from openssl into "gh secret set"; typed ones are read with echo off. Only the names
# of what was set or kept are printed.
#
#   bash scripts/new-secrets.sh                      database passwords; prompts for the owner password and the
#                                                    Cloudflare tunnel token (Enter skips a prompt)
#   bash scripts/new-secrets.sh --backup-passphrase  also BACKUP_PASSPHRASE (typed by you; keep a copy in your
#                                                    password manager: without it the encrypted backups are useless)
#   bash scripts/new-secrets.sh --public-url https://sideload.wacns.com    sets the PUBLIC_BASE_URL variable
#   bash scripts/new-secrets.sh --deploy-key ~/.ssh/<key> --host <server>  copies the SSH deploy key (the same one the
#                                                    owner's other projects deploy with), the server address and the
#                                                    host key your PC already trusts (~/.ssh/known_hosts) into
#                                                    DEPLOY_SSH_KEY, DEPLOY_HOST and DEPLOY_SSH_HOST_KEY
#   --repo OWNER/NAME                                another repository (default WACNS-AI/sideload)
#
# Existing secrets are never overwritten. That matters for MYSQL_ROOT_PASSWORD and MYSQL_PASSWORD: MySQL applies them
# only when its data directory is first created, so a new value would lock the app out of the existing database.
# Rotate them with docs/runbooks.md ("Credential leak").
set -euo pipefail

REPO="WACNS-AI/sideload"
WANT_PASSPHRASE=no
PUBLIC_URL=""
KEY_FILE=""
HOST=""
while (( $# )); do
  case "$1" in
    --repo) REPO=${2:?--repo needs OWNER/NAME}; shift 2 ;;
    --backup-passphrase) WANT_PASSPHRASE=yes; shift ;;
    --public-url) PUBLIC_URL=${2:?--public-url needs a URL}; shift 2 ;;
    --deploy-key) KEY_FILE=${2:?--deploy-key needs a file}; shift 2 ;;
    --host) HOST=${2:?--host needs a host name or address}; shift 2 ;;
    -h|--help) sed -n '2,24p' "$0"; exit 0 ;;
    *) echo "unknown option: $1 (see --help)" >&2; exit 1 ;;
  esac
done

command -v gh >/dev/null || { echo "GitHub CLI (gh) is not installed: https://cli.github.com" >&2; exit 1; }
command -v openssl >/dev/null || { echo "openssl is required" >&2; exit 1; }
gh auth status >/dev/null 2>&1 || { echo "gh is not signed in: run  gh auth login" >&2; exit 1; }
gh repo view "$REPO" --json name >/dev/null 2>&1 || { echo "cannot open $REPO with your gh login" >&2; exit 1; }

existing=$(gh secret list --repo "$REPO" --json name --jq '.[].name')
has_secret() { grep -qx "$1" <<< "$existing"; }
SET=() KEPT=() SKIPPED=()

# gen_password: 32 random letters and digits, no newline (safe inside a MySQL connection string).
gen_password() {
  local p=""
  while (( ${#p} < 32 )); do p+=$(openssl rand -base64 48 | tr -dc 'A-Za-z0-9'); done
  printf '%s' "${p:0:32}"
}

# put <name>: the value on stdin becomes the secret <name>. Feed it with "< <(...)", not a pipe, so SET is updated
# in this shell.
put() {
  gh secret set "$1" --repo "$REPO" >/dev/null
  SET+=("$1")
}

generated() { # generated <name>
  if has_secret "$1"; then KEPT+=("$1"); return; fi
  put "$1" < <(gen_password)
}

typed() { # typed <name> <prompt> <min length>: hidden input, twice; Enter on the first prompt skips
  local name=$1 prompt=$2 min=$3 a b
  if has_secret "$name"; then KEPT+=("$name"); return; fi
  if [[ ! -t 0 ]]; then SKIPPED+=("$name (no terminal to type it)"); return; fi
  while true; do
    read -rsp "$prompt (hidden, Enter skips): " a; echo
    if [[ -z "$a" ]]; then SKIPPED+=("$name"); return; fi
    if (( ${#a} < min )); then echo "  at least $min characters"; continue; fi
    if [[ "$a" == *"'"* ]]; then echo "  no single quotes"; continue; fi
    read -rsp "again: " b; echo
    [[ "$a" == "$b" ]] && break
    echo "  the two entries differ"
  done
  put "$name" < <(printf '%s' "$a")
  unset a b
}

generated MYSQL_ROOT_PASSWORD
generated MYSQL_PASSWORD
typed ADMIN_INITIAL_PASSWORD "Owner account password for the first start (you sign in with it)" 12
typed TUNNEL_TOKEN "Cloudflare tunnel token (docs/deploy.md, step 1)" 20
if [[ "$WANT_PASSPHRASE" == yes ]]; then
  typed BACKUP_PASSPHRASE "Backup passphrase (store it in your password manager first)" 16
fi

if [[ -n "$KEY_FILE$HOST" ]]; then
  [[ -n "$KEY_FILE" && -n "$HOST" ]] || { echo "--deploy-key and --host go together" >&2; exit 1; }
  [[ "$HOST" =~ ^[A-Za-z0-9.-]+$ ]] || { echo "--host must be a host name or IPv4 address" >&2; exit 1; }
  [[ -f "$KEY_FILE" ]] && grep -q 'PRIVATE KEY' "$KEY_FILE" || { echo "$KEY_FILE is not a private key file" >&2; exit 1; }
  if has_secret DEPLOY_SSH_KEY; then KEPT+=(DEPLOY_SSH_KEY); else put DEPLOY_SSH_KEY < "$KEY_FILE"; fi
  if has_secret DEPLOY_HOST; then KEPT+=(DEPLOY_HOST); else put DEPLOY_HOST < <(printf '%s' "$HOST"); fi
  if has_secret DEPLOY_SSH_HOST_KEY; then
    KEPT+=(DEPLOY_SSH_HOST_KEY)
  else
    # Only the host key this PC already trusts (no network scan): connect once by hand first if there is none.
    hostkeys=$(ssh-keygen -F "$HOST" 2>/dev/null | grep -v '^#' | grep -E 'ssh-ed25519|ecdsa-sha2|ssh-rsa' || true)
    if [[ -n "$hostkeys" ]]; then
      put DEPLOY_SSH_HOST_KEY < <(printf '%s\n' "$hostkeys")
    else
      SKIPPED+=("DEPLOY_SSH_HOST_KEY (no entry for the host in ~/.ssh/known_hosts: ssh to it once, verify the fingerprint, run again)")
    fi
  fi
fi

if [[ -n "$PUBLIC_URL" ]]; then
  [[ "$PUBLIC_URL" =~ ^https://[A-Za-z0-9.-]+(:[0-9]{1,5})?$ ]] || { echo "--public-url must be like https://sideload.wacns.com" >&2; exit 1; }
  gh variable set PUBLIC_BASE_URL --repo "$REPO" --body "$PUBLIC_URL" >/dev/null
  SET+=("PUBLIC_BASE_URL (variable)")
fi

echo "repository: $REPO"
(( ${#SET[@]} )) && echo "set:     ${SET[*]}"
(( ${#KEPT[@]} )) && echo "kept (already set, not changed): ${KEPT[*]}"
if (( ${#SKIPPED[@]} )); then
  echo "not set:"
  printf '  %s\n' "${SKIPPED[@]}"
fi
missing=()
for name in MYSQL_ROOT_PASSWORD MYSQL_PASSWORD ADMIN_INITIAL_PASSWORD TUNNEL_TOKEN DEPLOY_SSH_KEY DEPLOY_HOST DEPLOY_SSH_HOST_KEY; do
  has_secret "$name" || [[ " ${SET[*]} " == *" $name "* ]] || missing+=("$name")
done
if (( ${#missing[@]} )); then
  echo "still missing before a deploy can run: ${missing[*]}"
fi
exit 0
