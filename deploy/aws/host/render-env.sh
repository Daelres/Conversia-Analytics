#!/usr/bin/env bash
# Prints every deployment value as shell assignments (KEY='value') on stdout, read from Parameter Store with the
# instance role. Nothing is written to disk: callers `source` the output. Run as root on the host.
# Only the names listed in allowed-values.txt are exported: a parameter such as DOCKER_HOST, PATH or LD_PRELOAD that
# someone adds under the prefix is ignored (and reported by name on stderr), never exported into a root process.
set -euo pipefail
export PATH="/snap/bin:/usr/local/bin:/usr/bin:/bin"
# shellcheck disable=SC1091
. /etc/conversia/host.env

allowed_file="${CONVERSIA_ALLOWED_FILE:-/opt/conversia/current/allowed-values.txt}"
[ -f "$allowed_file" ] || { echo "render-env: $allowed_file is missing" >&2; exit 1; }
allowed_json="$(grep -v -E '^(#|host:|[[:space:]]*$)' "$allowed_file" | jq -R . | jq -s .)"
host_only_json="$(grep -E '^host:' "$allowed_file" | sed 's/^host://' | jq -R . | jq -s .)"

required=(APP_DOMAIN API_DOMAIN ACME_EMAIL POSTGRES_DB POSTGRES_USER POSTGRES_PASSWORD JWT_SIGNING_KEY PRIVACY_HASH_KEY
  CREDENTIAL_ENCRYPTION_KEY MEDIA_ENCRYPTION_KEY WEB_CLIENT_ADDRESS_KEY ERROR_REPORT_KEY)

json="$(aws ssm get-parameters-by-path --path "$CONVERSIA_SECRETS_PREFIX" --with-decryption \
  --query 'Parameters[].[Name,Value]' --output json)"

ignored="$(jq -r --arg prefix "$CONVERSIA_SECRETS_PREFIX/" --argjson allowed "$allowed_json" --argjson hostonly "$host_only_json" '
  .[] | .[0] | ltrimstr($prefix) | select(. as $n | ($allowed | index($n)) == null and ($hostonly | index($n)) == null)' <<<"$json")"
[ -z "$ignored" ] || printf 'render-env: ignoring parameters that are not in allowed-values.txt: %s\n' "$(tr '\n' ' ' <<<"$ignored")" >&2

# @sh quotes every value for the shell.
assignments="$(jq -r --arg prefix "$CONVERSIA_SECRETS_PREFIX/" --argjson allowed "$allowed_json" '
  .[] | select(.[0] | startswith($prefix))
      | (.[0] | ltrimstr($prefix)) as $name
      | select($allowed | index($name))
      | "\($name)=\(.[1] | @sh)"' <<<"$json")"

for name in "${required[@]}"; do
  grep -q "^${name}=" <<<"$assignments" || { echo "render-env: required value ${name} is missing under ${CONVERSIA_SECRETS_PREFIX}" >&2; exit 1; }
done

printf '%s\n' "$assignments"
# Derived, so the public address lives in one place.
app_domain="$(sed -n "s/^APP_DOMAIN='\(.*\)'$/\1/p" <<<"$assignments")"
printf "REPORTS_WEB_BASE_URL='https://%s'\n" "$app_domain"
