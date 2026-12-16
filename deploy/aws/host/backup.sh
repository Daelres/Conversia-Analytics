#!/usr/bin/env bash
# Backs up the database (a verified dump, encrypted with age to a public key whose private half never reaches this host)
# and the media files to the private bucket. Run by conversia-backup.timer as root. The instance role can write
# backups but cannot read or delete them. A backup counts only when its <stamp>.ok file exists.
set -euo pipefail
export PATH="/snap/bin:/usr/local/bin:/usr/bin:/bin"
umask 077
# shellcheck disable=SC1091
. /etc/conversia/host.env

die() { echo "backup: $*" >&2; exit 1; }
recipient="$(aws ssm get-parameter --name "$CONVERSIA_SECRETS_PREFIX/BACKUP_AGE_RECIPIENT" --with-decryption --query Parameter.Value --output text)"
[[ "$recipient" =~ ^age1[0-9a-z]+$ ]] || die "BACKUP_AGE_RECIPIENT is missing or malformed"

stamp="$(date -u +%Y%m%dT%H%M%SZ)"
work="$(mktemp -d /srv/conversia/backup.XXXXXX)"
trap 'rm -rf "$work"' EXIT

docker exec conversia-postgres sh -c 'pg_isready -q -h 127.0.0.1 -U "$POSTGRES_USER" -d "$POSTGRES_DB"' || die "the database is not ready"

# The local socket requires the password (scram-sha-256); it is read from the container's own environment, so it
# never appears on the host's command line.
docker exec conversia-postgres sh -c 'PGPASSWORD="$POSTGRES_PASSWORD" pg_dump --username="$POSTGRES_USER" --dbname="$POSTGRES_DB" --format=custom --no-owner' \
  > "$work/db.dump"
[ "$(wc -c < "$work/db.dump")" -gt 4096 ] || die "the dump is implausibly small"
# Structural check: a truncated or damaged dump cannot list its contents.
docker exec -i conversia-postgres pg_restore --list < "$work/db.dump" > /dev/null || die "the dump is not readable"

age --recipient "$recipient" --output "$work/db.dump.age" "$work/db.dump"
size="$(wc -c < "$work/db.dump.age" | tr -d ' ')"
digest="$(sha256sum "$work/db.dump.age" | cut -d' ' -f1)"
aws s3 cp "$work/db.dump.age" "s3://$CONVERSIA_BUCKET/backups/db/$stamp.dump.age" --sse AES256 --only-show-errors
printf '%s  %s bytes  %s.dump.age\n' "$digest" "$size" "$stamp" > "$work/db.ok"
aws s3 cp "$work/db.ok" "s3://$CONVERSIA_BUCKET/backups/db/$stamp.ok" --sse AES256 --only-show-errors

# Media files are already encrypted at rest by the application (Media:Local:EncryptionKey). No --delete: a backup
# never removes anything.
media_dir="$(docker volume inspect conversia_api-media --format '{{ .Mountpoint }}')"
aws s3 sync "$media_dir" "s3://$CONVERSIA_BUCKET/backups/media/" --sse AES256 --size-only --only-show-errors

echo "backup: ok $stamp ($size bytes)"
