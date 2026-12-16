#!/usr/bin/env bash
# Builds a release for the AWS host (linux/arm64), uploads it to the private bucket and installs it through
# Systems Manager Run Command. There is no SSH and the host never pulls anything from the internet.
#
#   scripts/aws/release.sh --stack conversia --region us-east-1 [--tag TAG]
#   scripts/aws/release.sh --stack conversia --region us-east-1 --redeploy     re-apply the installed release (new secrets)
#   scripts/aws/release.sh --stack conversia --region us-east-1 --no-deploy    build and upload only
#
# The bundle's SHA-256 is computed here and checked on the host before anything in it is used, so a tampered or
# truncated object in the bucket is rejected. Run it from your machine with your own AWS credentials.
set -euo pipefail

stack=""
region="${AWS_REGION:-${AWS_DEFAULT_REGION:-}}"
tag=""
deploy=true
redeploy=false

usage() { sed -n '2,12p' "$0" | sed 's/^# \{0,1\}//'; }
die() { echo "release: $*" >&2; exit 1; }

while [ $# -gt 0 ]; do
  case "$1" in
    --stack) stack="${2:?--stack needs a value}"; shift 2 ;;
    --region) region="${2:?--region needs a value}"; shift 2 ;;
    --tag) tag="${2:?--tag needs a value}"; shift 2 ;;
    --no-deploy) deploy=false; shift ;;
    --redeploy) redeploy=true; shift ;;
    -h|--help) usage; exit 0 ;;
    *) usage >&2; die "unknown argument: $1" ;;
  esac
done

[ -n "$stack" ] || die "pass --stack (the CloudFormation stack name)"
# --redeploy only restarts what is installed: combining it with a build option would look successful and do something else.
if [ "$redeploy" = true ] && { [ -n "$tag" ] || [ "$deploy" = false ]; }; then
  die "--redeploy cannot be combined with --tag or --no-deploy (it restarts the installed release; to install another tag run install.sh on the host, see docs/AWS.md)"
fi
[ -n "$region" ] || die "pass --region (or set AWS_REGION)"
for tool in aws jq tar gzip; do command -v "$tool" >/dev/null || die "$tool is required"; done
sha256() { if command -v sha256sum >/dev/null; then sha256sum "$@"; else shasum -a 256 "$@"; fi; }
export AWS_DEFAULT_REGION="$region"

output() { aws cloudformation describe-stacks --stack-name "$stack" \
  --query "Stacks[0].Outputs[?OutputKey=='$1'].OutputValue" --output text; }
bucket="$(output BucketName)"; instance="$(output InstanceId)"
[ -n "$bucket" ] && [ "$bucket" != None ] || die "stack $stack has no BucketName output"
[ -n "$instance" ] && [ "$instance" != None ] || die "stack $stack has no InstanceId output"

# AWS-RunShellScript runs its lines with sh (dash on Ubuntu, which has no `pipefail`): the script is handed to bash.
run_on_host() { # run_on_host "<shell command>"
  local id status
  id="$(aws ssm send-command --instance-ids "$instance" --document-name AWS-RunShellScript \
    --comment "conversia release" --timeout-seconds 1800 \
    --parameters "$(jq -n --arg c "$1" '{commands: ["bash -euo pipefail <<'"'"'CONVERSIA_EOF'"'"'\n" + $c + "\nCONVERSIA_EOF"], executionTimeout: ["1800"]}')" \
    --query Command.CommandId --output text)"
  echo "release: Run Command $id started"
  # Poll until a final status: a first install (docker load) takes several minutes, longer than `aws ssm wait` waits.
  status=Pending
  for _ in $(seq 1 360); do
    status="$(aws ssm get-command-invocation --command-id "$id" --instance-id "$instance" --query Status --output text 2>/dev/null || echo Pending)"
    case "$status" in Pending|InProgress|Delayed) sleep 5 ;; *) break ;; esac
  done
  aws ssm get-command-invocation --command-id "$id" --instance-id "$instance" \
    --query '[StandardOutputContent,StandardErrorContent]' --output text | tail -n 60
  [ "$status" = Success ] || die "the command finished with status $status"
}

if [ "$redeploy" = true ]; then
  run_on_host "systemctl restart conversia.service && /opt/conversia/bin/compose.sh ps"
  exit 0
fi

cd "$(dirname "$0")/../.."
command -v docker >/dev/null || die "docker is required"

if [ -z "$tag" ]; then
  tag="$(git rev-parse --short HEAD 2>/dev/null || echo local)"
  git diff --quiet HEAD 2>/dev/null || tag="$tag-dirty"
  tag="$tag-$(date -u +%Y%m%d%H%M)"
fi
[[ "$tag" =~ ^[A-Za-z0-9][A-Za-z0-9_.-]{0,62}$ ]] || die "invalid tag"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
bundle_dir="$work/$tag"
mkdir -p "$bundle_dir/host"

echo "release: building the images for linux/arm64 (tag $tag)"
scripts/docker-build.sh --platform linux/arm64 --tag "$tag"

echo "release: fetching the third-party images for linux/arm64"
docker pull --platform linux/arm64 caddy:2-alpine
docker pull --platform linux/arm64 postgres:17-alpine

echo "release: saving the images"
docker save "conversia-api:$tag" "conversia-web:$tag" "conversia-migrator:$tag" caddy:2-alpine postgres:17-alpine \
  | gzip -9 > "$bundle_dir/images.tar.gz"

cp deploy/aws/docker-compose.yml deploy/aws/Caddyfile deploy/aws/allowed-values.txt "$bundle_dir/"
cp deploy/aws/host/* "$bundle_dir/host/"
printf '%s' "$tag" > "$bundle_dir/TAG"
{
  echo "# image digests at build time"
  for image in caddy:2-alpine postgres:17-alpine; do
    echo "$image $(docker image inspect "$image" --format '{{ index .RepoDigests 0 }}' 2>/dev/null || echo unknown)"
  done
} > "$bundle_dir/IMAGES"
(cd "$bundle_dir" && sha256 TAG IMAGES docker-compose.yml Caddyfile allowed-values.txt images.tar.gz host/* > SHA256SUMS)

bundle="$work/bundle.tgz"
COPYFILE_DISABLE=1 tar -C "$work" -czf "$bundle" "$tag"
digest="$(sha256 "$bundle" | cut -d' ' -f1)"
echo "release: bundle $(du -h "$bundle" | cut -f1), sha256 $digest"

aws s3 cp "$bundle" "s3://$bucket/releases/$tag/bundle.tgz" --sse AES256 --only-show-errors
echo "release: uploaded to s3://$bucket/releases/$tag/bundle.tgz"

if [ "$deploy" = false ]; then
  echo "release: not deployed (--no-deploy)"
  exit 0
fi

run_on_host "
  [ -f /var/lib/conversia-bootstrap.done ] || { echo 'the host is still bootstrapping; try again in a few minutes' >&2; exit 1; }
  export PATH=/snap/bin:\$PATH
  tmp=\$(mktemp -d); trap 'rm -rf \$tmp' EXIT
  aws s3 cp 's3://$bucket/releases/$tag/bundle.tgz' \$tmp/bundle.tgz --only-show-errors
  echo '$digest  '\$tmp/bundle.tgz | sha256sum --check --quiet
  mkdir -p /opt/conversia/releases
  tar -xzf \$tmp/bundle.tgz -C /opt/conversia/releases --no-same-owner
  chown -R root:root /opt/conversia/releases/$tag
  /opt/conversia/releases/$tag/host/install.sh '$tag'
"
echo "release: $tag is installed"
