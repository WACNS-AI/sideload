#!/usr/bin/env bash
# Starts a previous Sideload image again, keeping all data (database, /opt/sideload/data, backups). Run as root:
#   sudo /opt/sideload/rollback.sh sha-<commit>
#   printf '%s\n%s\n' <registry-user> <registry-token> | sudo /opt/sideload/rollback.sh sha-<commit>   (image not local)
# Lists the images on the server when run without a tag. The newest 3 deploys stay on the server (setup.sh), so a
# recent rollback needs no registry access.
#
# It runs no migrations (the app never migrates on start; only setup.sh does, after a backup): use it to go back, and
# the deploy workflow to go forward. Database migrations are forward-only: this does not undo a schema change. Older
# code keeps working on a newer schema only while migrations stay backward compatible (docs/runbooks.md, "Bad deploy").
# If a migration broke data, restore the backup that setup.sh took before it (docs/runbooks.md, "Database failure /
# restore").
set -euo pipefail
# shellcheck source=deploy/setup.sh
. "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")/setup.sh"

rollback_main() {
  local tag=${1:-} prev up_ok
  [[ "$(id -u)" -eq 0 ]] || die "run as root"
  if [[ -z "$tag" ]]; then
    echo "usage: rollback.sh sha-<commit>. Images on this server:"
    docker image ls "$IMAGE_REPO" --format '  {{.Tag}}  created {{.CreatedAt}}'
    echo "running now: $(running_tag "$APP_SERVICE")"
    exit 1
  fi
  valid_tag "$tag" || die "not an image tag: $tag (expected sha-<7..40 hex>)"
  [[ "$(uname -m)" == aarch64 ]] || die "expected an aarch64 server"
  [[ -f "$DIR/compose.yml" && -f "$DIR/.env" ]] || die "$DIR is not set up (run a deploy first)"
  cd "$DIR"

  registry_login
  exec > >(tee -a "$DEPLOY_LOG") 2>&1
  log "== sideload rollback to $tag"

  if ! docker image inspect "$IMAGE_REPO:$tag" >/dev/null 2>&1; then
    log "image not on the server: pulling $IMAGE_REPO:$tag"
    retry 3 docker pull --quiet "$IMAGE_REPO:$tag" || die "could not pull $IMAGE_REPO:$tag"
  fi

  prev=$(running_tag "$APP_SERVICE")
  env_set "$DIR/.env" IMAGE_TAG "$tag"
  export IMAGE_TAG=$tag
  up_ok=yes
  compose up -d --no-deps "$APP_SERVICE" || { up_ok=no; log "!! compose up failed"; }
  if [[ "$up_ok" == no ]] || ! wait_healthy "$APP_SERVICE" "$HEALTH_TIMEOUT"; then
    compose logs --tail 80 "$APP_SERVICE" >&2 || true
    if [[ -n "$prev" && "$prev" != "$tag" ]]; then
      log "!! $tag is not healthy: starting $prev again"
      env_set "$DIR/.env" IMAGE_TAG "$prev"
      export IMAGE_TAG=$prev
      compose up -d --no-deps "$APP_SERVICE" || true
    fi
    die "rollback to $tag failed"
  fi
  log "== rollback done: running $tag (was ${prev:-none}). The next push to main deploys its own image again."
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
  rollback_main "$@"
fi
