#!/usr/bin/env bash
# Runs `docker compose` for the installed release with the values of Parameter Store in its environment.
#   /opt/conversia/bin/compose.sh ps | logs -f api | up -d ...
# `config` and `convert` are refused: it prints every secret into the session (and into Run Command output, which AWS keeps).
set -euo pipefail
export PATH="/snap/bin:/usr/local/bin:/usr/bin:/bin"
for argument in "$@"; do
  case "$argument" in
    config|convert) echo "compose.sh: '$argument' would print the secrets; it is disabled" >&2; exit 2 ;;
  esac
done
release=/opt/conversia/current
[ -f "$release/TAG" ] || { echo "compose.sh: no release installed yet" >&2; exit 1; }
CONVERSIA_TAG="$(cat "$release/TAG")"
export CONVERSIA_TAG
# Assigned first so that a failure of render-env.sh stops the script (a failing process substitution would not).
rendered="$(/opt/conversia/bin/render-env.sh)"
set -a
# shellcheck disable=SC1091
source /dev/stdin <<<"$rendered"
set +a
unset rendered
exec docker compose --project-name conversia --file "$release/docker-compose.yml" "$@"
