#!/usr/bin/env bash
# Creates the deployment values in AWS Systems Manager Parameter Store as encrypted SecureString parameters.
# Every value that depends on the environment (domains included) lives there and nowhere else (docs/AWS.md).
#
#   scripts/aws/put-secrets.sh --region us-east-1 [--prefix /conversia/prod]     create what is missing
#   scripts/aws/put-secrets.sh --region us-east-1 --list                         names only, never values
#   scripts/aws/put-secrets.sh --region us-east-1 --set APP_DOMAIN               change one value (prompts)
#   scripts/aws/put-secrets.sh --region us-east-1 --unset PLATFORM_ADMIN_PASSWORD
#
# Existing values are never overwritten by the default run. Values the application cannot lose (the encryption and
# hashing keys, the database password) refuse --set: changing them destroys data. Back them up (docs/AWS.md).
# Run it from your machine with your own AWS credentials; the server never sees this script.
set -euo pipefail

prefix="/conversia/prod"
region="${AWS_REGION:-${AWS_DEFAULT_REGION:-}}"
mode="create"
target=""

usage() { sed -n '2,13p' "$0" | sed 's/^# \{0,1\}//'; }
die() { echo "put-secrets: $*" >&2; exit 1; }

while [ $# -gt 0 ]; do
  case "$1" in
    --prefix) prefix="${2:?--prefix needs a value}"; shift 2 ;;
    --region) region="${2:?--region needs a value}"; shift 2 ;;
    --list) mode="list"; shift ;;
    --set) mode="set"; target="${2:?--set needs a name}"; shift 2 ;;
    --unset) mode="unset"; target="${2:?--unset needs a name}"; shift 2 ;;
    -h|--help) usage; exit 0 ;;
    *) usage >&2; die "unknown argument: $1" ;;
  esac
done

[ -n "$region" ] || die "pass --region (or set AWS_REGION)"
[[ "$prefix" =~ ^/[A-Za-z0-9_.-]+(/[A-Za-z0-9_.-]+)*$ ]] || die "invalid --prefix (it must start with / and have no trailing /)"
for tool in aws openssl jq; do command -v "$tool" >/dev/null || die "$tool is required"; done
export AWS_DEFAULT_REGION="$region"

# Values that, once data exists, can never change without losing it.
protected=(POSTGRES_PASSWORD PRIVACY_HASH_KEY CREDENTIAL_ENCRYPTION_KEY MEDIA_ENCRYPTION_KEY)
is_protected() { local n; for n in "${protected[@]}"; do [ "$n" = "$1" ] && return 0; done; return 1; }

# The names the stack accepts (the same file the host uses to decide what to export).
allowed_file="$(cd "$(dirname "$0")" && pwd)/../../deploy/aws/allowed-values.txt"
[ -f "$allowed_file" ] || die "cannot find $allowed_file"
is_allowed() { grep -v -E '^(#|[[:space:]]*$)' "$allowed_file" | sed 's/^host://' | grep -q -x -F "$1"; }

scratch="$(mktemp -d)"
chmod 700 "$scratch"
trap 'rm -rf "$scratch"' EXIT

exists() { aws ssm get-parameter --name "$prefix/$1" >/dev/null 2>&1; }

put() { # put NAME VALUE OVERWRITE(true|false)
  local name="$1" value="$2" overwrite="$3" flag=()
  [ "$overwrite" = true ] && flag=(--overwrite)
  printf '%s' "$value" > "$scratch/value"        # the value never appears in the process list
  aws ssm put-parameter --name "$prefix/$name" --type SecureString --tier Standard \
    --value "file://$scratch/value" ${flag[@]+"${flag[@]}"} >/dev/null
  rm -f "$scratch/value"
}

valid_domain() { [[ "$1" =~ ^([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,}$ ]]; }
valid_email() { [[ "$1" =~ ^[^@[:space:]]+@[^@[:space:]]+\.[^@[:space:]]+$ ]]; }

ask() { # ask NAME "label" [secret]
  local name="$1" label="$2" secret="${3:-}" value
  if [ "$secret" = secret ]; then read -r -s -p "$label: " value; echo >&2; else read -r -p "$label: " value; fi
  printf '%s' "$value"
}

validate() { # validate NAME VALUE
  case "$1" in
    APP_DOMAIN|API_DOMAIN) valid_domain "$2" || die "$1 must be a bare host name such as app.example.com (no scheme, no path)" ;;
    ACME_EMAIL|PLATFORM_ADMIN_EMAIL|EMAIL_FROM_ADDRESS) valid_email "$2" || die "$1 is not an e-mail address" ;;
    PLATFORM_ADMIN_PASSWORD) [ "${#2}" -ge 12 ] || die "PLATFORM_ADMIN_PASSWORD needs at least 12 characters" ;;
  esac
  case "$2" in *$'\n'*) die "$1 must be a single line" ;; esac
  [ -n "$2" ] || die "$1 is empty"
}

case "$mode" in
  list)
    aws ssm get-parameters-by-path --path "$prefix" --query 'Parameters[].Name' --output text | tr '\t' '\n' | sort
    exit 0 ;;
  unset)
    [[ "$target" =~ ^[A-Z][A-Z0-9_]*$ ]] || die "invalid name"
    is_protected "$target" && die "$target cannot be removed: the data depends on it"
    aws ssm delete-parameter --name "$prefix/$target" >/dev/null
    echo "removed $target. Redeploy (scripts/aws/release.sh --redeploy) for the stack to stop using it."
    exit 0 ;;
  set)
    [[ "$target" =~ ^[A-Z][A-Z0-9_]*$ ]] || die "invalid name"
    is_allowed "$target" || die "$target is not in deploy/aws/allowed-values.txt (add it there and to docker-compose.yml first)"
    is_protected "$target" && die "$target cannot be changed: it would make stored data unreadable"
    secret=""; case "$target" in *PASSWORD*|*KEY*|*PASSPHRASE*|*SECRET*) secret=secret ;; esac
    value="$(ask "$target" "New value for $target" "$secret")"
    validate "$target" "$value"
    put "$target" "$value" true
    echo "updated $target. Redeploy (scripts/aws/release.sh --redeploy) to apply it."
    exit 0 ;;
esac

# ---- create what is missing
created=()
skipped=()

gen() { # gen NAME hex_bytes | base64_bytes
  local name="$1" kind="$2" size="$3"
  if exists "$name"; then skipped+=("$name"); return; fi
  case "$kind" in
    hex) put "$name" "$(openssl rand -hex "$size")" false ;;
    base64) put "$name" "$(openssl rand -base64 "$size" | tr -d '\n')" false ;;
  esac
  created+=("$name")
}

fixed() { # fixed NAME VALUE
  if exists "$1"; then skipped+=("$1"); return; fi
  put "$1" "$2" false; created+=("$1")
}

prompted() { # prompted NAME "label" [secret] ; empty answer is an error
  local name="$1"
  if exists "$name"; then skipped+=("$name"); return; fi
  local value; value="$(ask "$name" "$2" "${3:-}")"
  validate "$name" "$value"
  put "$name" "$value" false; created+=("$name")
}

optional() { # optional NAME "label" [secret] ; empty answer skips it
  local name="$1"
  if exists "$name"; then skipped+=("$name"); return; fi
  local value; value="$(ask "$name" "$2 (Enter to skip)" "${3:-}")"
  [ -n "$value" ] || return 0
  validate "$name" "$value"
  put "$name" "$value" false; created+=("$name")
}

echo "Creating missing values under $prefix in $region (existing ones are kept)." >&2

# Generated: 256-bit keys (base64 of 32 bytes where the application asks for it) and hex passwords.
gen POSTGRES_PASSWORD hex 24
gen JWT_SIGNING_KEY base64 48
gen PRIVACY_HASH_KEY base64 32
gen CREDENTIAL_ENCRYPTION_KEY base64 32
gen MEDIA_ENCRYPTION_KEY base64 32
gen WEB_CLIENT_ADDRESS_KEY base64 48
gen ERROR_REPORT_KEY base64 48
fixed POSTGRES_DB conversia
fixed POSTGRES_USER conversia
fixed PRIVACY_HASH_KEY_ID 1

# Backups are encrypted to a public key (age): the private half is shown once here and never stored in AWS, so a
# compromised server cannot read any backup. Without it no backup can be restored.
if exists BACKUP_AGE_RECIPIENT; then
  skipped+=(BACKUP_AGE_RECIPIENT)
else
  command -v age-keygen >/dev/null || die "age-keygen is required to create the backup key (macOS: brew install age)"
  age-keygen -o "$scratch/backup-identity.txt" >/dev/null 2>&1
  put BACKUP_AGE_RECIPIENT "$(age-keygen -y "$scratch/backup-identity.txt")" false
  created+=(BACKUP_AGE_RECIPIENT)
  {
    echo
    echo "================ BACKUP PRIVATE KEY - SHOWN ONCE ================"
    cat "$scratch/backup-identity.txt"
    echo "=================================================================="
    echo "Save these lines in a password manager NOW. They are not stored anywhere else; without them no backup can be read."
  } >&2
  confirmation=""
  until [ "$confirmation" = SAVED ]; do read -r -p "Type SAVED once the key is stored safely: " confirmation; done
  rm -f "$scratch/backup-identity.txt"
fi

# Environment-specific: asked once.
prompted APP_DOMAIN "Domain of the web application (for example app.example.com)"
prompted API_DOMAIN "Domain of the API callbacks (for example api.example.com)"
prompted ACME_EMAIL "E-mail for the TLS certificate authority notices"
prompted PLATFORM_ADMIN_EMAIL "E-mail of the first platform administrator"
prompted PLATFORM_ADMIN_PASSWORD "Password of the first platform administrator (12+ characters)" secret

# Optional.
optional SUPPORT_CONTACT_TEXT "One line of support contact shown on the pending-account page"
optional EMAIL_PROVIDER "E-mail provider for manager reports (Smtp, or skip)"
if exists EMAIL_PROVIDER && [ "$(aws ssm get-parameter --name "$prefix/EMAIL_PROVIDER" --with-decryption --query Parameter.Value --output text)" = "Smtp" ]; then
  optional EMAIL_FROM_ADDRESS "From address"
  optional EMAIL_SMTP_HOST "SMTP host"
  optional EMAIL_SMTP_USERNAME "SMTP user name"
  optional EMAIL_SMTP_PASSWORD "SMTP password" secret
fi

echo >&2
echo "Created: ${created[*]:-none}" >&2
echo "Kept (already existed): ${skipped[*]:-none}" >&2
cat >&2 <<'MSG'

IMPORTANT: back up these values somewhere outside AWS now (a password manager): PRIVACY_HASH_KEY,
CREDENTIAL_ENCRYPTION_KEY, MEDIA_ENCRYPTION_KEY and POSTGRES_PASSWORD (plus the backup private key shown above). If the
account closes you lose the AWS copies with everything else, and without them the stored files cannot be read.
Read one with: aws ssm get-parameter --name <prefix>/<NAME> --with-decryption --query Parameter.Value --output text
MSG
