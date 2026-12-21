#!/usr/bin/env bash
# Installs one release on the host. Run as root from the extracted bundle:
#   /opt/conversia/releases/<tag>/host/install.sh <tag>
# release.sh has already verified the bundle's SHA-256 against the value computed on the build machine. Running it
# again for an older tag is the rollback: it reloads that release's images.
set -euo pipefail
export PATH="/snap/bin:/usr/local/bin:/usr/bin:/bin"

tag="${1:?usage: install.sh <tag>}"
[[ "$tag" =~ ^[A-Za-z0-9][A-Za-z0-9_.-]{0,62}$ ]] || { echo "install: invalid tag" >&2; exit 2; }
root="/opt/conversia/releases/$tag"
[ -d "$root" ] && [ "$(cat "$root/TAG")" = "$tag" ] || { echo "install: $root is not an extracted release" >&2; exit 2; }
[ "$(id -u)" -eq 0 ] || { echo "install: run as root" >&2; exit 2; }

# One installation at a time (a repeated release.sh must not race a running one).
exec 9>/run/conversia-install.lock
flock -n 9 || { echo "install: another installation is running" >&2; exit 3; }

# The bundle's own manifest must match the files (a second check inside the already verified archive).
(cd "$root" && sha256sum --check --quiet SHA256SUMS)

gzip -dc "$root/images.tar.gz" | docker load

install -m 0755 -o root -g root "$root"/host/render-env.sh "$root"/host/compose.sh "$root"/host/backup.sh \
  "$root"/host/alert.sh /opt/conversia/bin/
install -m 0644 -o root -g root "$root"/host/conversia.service "$root"/host/conversia-backup.service \
  "$root"/host/conversia-backup.timer "$root"/host/conversia-alert@.service /etc/systemd/system/
systemctl daemon-reload

previous="$(readlink -f /opt/conversia/current 2>/dev/null || true)"
ln -sfn "$root" /opt/conversia/current
systemctl enable conversia.service conversia-backup.timer
systemctl restart conversia.service
systemctl start conversia-backup.timer

# Keep this release and the previous one; remove older directories (never the one just installed) and the images of
# releases that are gone. Rolling back is `install.sh <old tag>`, which reloads that release's images.
keep="$root/"$'\n'"${previous:+${previous%/}/}"
# shellcheck disable=SC2012  # release directory names are validated tags (letters, digits, dot, dash, underscore)
{ ls -1dt /opt/conversia/releases/*/ | tail -n +3 | grep -v -x -F "$keep" || true; } | xargs -r rm -rf
keep_tags="$(for d in /opt/conversia/releases/*/; do cat "$d/TAG"; echo; done)"
docker image ls --format '{{.Repository}}:{{.Tag}}' | grep -E '^conversia-(api|web|migrator):' \
  | while read -r image; do grep -q -x -F "${image##*:}" <<<"$keep_tags" || docker image rm "$image" >/dev/null || true; done
docker image prune --force >/dev/null

echo "install: release $tag is running"
/opt/conversia/bin/compose.sh ps
