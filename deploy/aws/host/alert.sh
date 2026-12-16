#!/usr/bin/env bash
# Sends an alert e-mail through SNS when a unit fails. Invoked by conversia-alert@.service with the failed unit's name.
set -euo pipefail
export PATH="/snap/bin:/usr/local/bin:/usr/bin:/bin"
# shellcheck disable=SC1091
. /etc/conversia/host.env
unit="${1:?usage: alert.sh <unit>}"
# As ExecStopPost systemd sets SERVICE_RESULT: a clean stop sends nothing. Started by OnFailure it is unset: always send.
[ "${SERVICE_RESULT:-failed}" != success ] || exit 0
[[ "$unit" =~ ^[A-Za-z0-9@._-]+$ ]] || { echo "alert: invalid unit name" >&2; exit 2; }
aws sns publish --topic-arn "$CONVERSIA_ALERT_TOPIC" --subject "Conversia: $unit failed" \
  --message "The unit $unit failed on $(hostname) at $(date -u +%FT%TZ). Open a Session Manager shell and run: journalctl -u $unit -n 80" >/dev/null
