# Deploying on AWS (single host)

One encrypted EC2 instance runs the whole stack (PostgreSQL, migrator, API, Web and Caddy) with Docker Compose. It is sized
for the MVP and the AWS Free plan (6 months, USD 200 of credits). Everything that depends on the environment, the domains
included, lives in **one place: AWS Systems Manager Parameter Store**, as encrypted `SecureString` values. Nothing
environment-specific is in the repository or in an image, and no `.env` file exists on the server.

```
Internet ── 443/80 ──► Caddy (TLS, edge network)
                         ├─ app.<domain> ──► Web ──► API ──► PostgreSQL     (back and data networks: no internet)
                         └─ api.<domain> ──► only POST /api/webhooks/360dialog/* and POST /api/billing/wompi/events
                                             (everything else answers 404)
API ── egress network ──► 360dialog, Wompi, SMTP, the AI provider
Host ── instance role ──► Parameter Store (this prefix only), S3 bucket (releases: read, backups: write only), alerts (SNS)
You ── Session Manager / Run Command (IAM) ──► the host. There is no SSH.
Root disk (disposable, 12 GiB)   Data disk (separate, encrypted, 20 GiB): Docker data = database, media, certificates
```

| File | Purpose |
|---|---|
| `deploy/aws/cloudformation.yml` | The infrastructure: instance, data volume, role, security group, Elastic IP, private bucket, alerts, recovery alarm |
| `deploy/aws/stack-policy.json` | Forbids replacing or deleting the instance, the data volume and the bucket through a stack update |
| `deploy/aws/docker-compose.yml` | The hardened production stack (standalone: it does not extend the development compose file) |
| `deploy/aws/Caddyfile` | TLS and routing; domains come from the environment |
| `deploy/aws/allowed-values.txt` | The only Parameter Store names that reach the stack |
| `deploy/aws/host/` | Scripts and systemd units installed on the host (`render-env.sh`, `compose.sh`, `backup.sh`, `alert.sh`, `install.sh`) |
| `scripts/aws/put-secrets.sh` | Creates the values in Parameter Store (run from your machine) |
| `scripts/aws/release.sh` | Builds the arm64 images, uploads a verified bundle and installs it |

## Cost and the hard limit

The Free plan never charges: when the 6 months end, or the credits run out, **the account is suspended** (AWS keeps the data
for 90 days, and you can upgrade to the paid plan in that window). Because of that:

- **Do not upgrade the account or join AWS Organizations** unless you mean to start paying (joining Organizations upgrades the
  account and expires the credits).
- **Upgrade before day 180.** Put the date in a calendar (month 5 is a good deadline). A suspended account is an outage.
- Check **Billing > Credits** weekly during the first month. The estimate for this stack is about USD 20 per month
  (t4g.small, public IPv4, 32 GiB of gp3, S3); it is an estimate, confirm it with the AWS Pricing Calculator.
- Credits that remain after the upgrade apply to the first paid bills (they keep their own expiry date).

## Security model

| Threat | Control |
|---|---|
| Remote login | No SSH: the port is closed, the service is masked and no key pair is attached. Shell access is Session Manager (IAM). |
| Exposed ports | The security group allows only 80 and 443 in. PostgreSQL, the API and the Web publish no port; only Caddy does. |
| Exposed API surface | The API domain accepts only `POST /api/webhooks/360dialog/*` and `POST /api/billing/wompi/events`; everything else is a 404 (admin, auth, OpenAPI). The Web reaches the API over the private network. |
| Stolen instance credentials | IMDSv2 only with a hop limit of 1: a container cannot reach the metadata service, so an application bug (SSRF) cannot steal the role credentials. The role has an explicit deny on every Parameter Store path except this deployment's, can read only release objects and can write (not read or delete) backups. |
| A parameter that takes over the host | The host exports only the names in `allowed-values.txt`; anything else under the prefix (`DOCKER_HOST`, `PATH`, `LD_PRELOAD`...) is ignored and reported by name. Writing parameters still needs IAM rights you should keep to yourself. |
| Lateral movement | Three isolated networks. PostgreSQL and the migrator are on an internal network with no internet; the Web has no outbound access; only the API can call out. |
| Container breakout | Every container drops all capabilities (PostgreSQL and Caddy get only what they need), `no-new-privileges`, a read-only root filesystem, memory and process limits, non-root users (API, Web, migrator). |
| Secrets | No `.env` file: values are read from Parameter Store into the environment of `docker compose` at start. Docker keeps each container's environment in its own root-only metadata on the encrypted data disk (visible to `docker inspect` for anyone with a root shell on the host, which only IAM-authorized people can open). Nothing secret is on a command line. |
| Data at rest | Both EBS volumes encrypted; S3 encrypted and private (public access blocked, TLS required, versioned); database backups are encrypted with `age` to a key that is not on the server; media files are encrypted by the application. |
| Tampered release | `release.sh` computes the bundle's SHA-256 on your machine and the host verifies it before extracting; the bundle carries its own file manifest. The host never pulls an image from the internet. |
| Unpatched host | Unattended security upgrades with an automatic reboot at 03:00 (America/Bogota). The AWS CLI snap is held (it updates with a release). The container images (PostgreSQL, Caddy, .NET) are patched only when you ship a release: **ship one at least monthly**. |
| Silent failure | The service restarts itself after a failed start (for example Parameter Store not yet reachable after a reboot); a failed service, a failed backup or a failed host check e-mails `AlertEmail`. Also add an external uptime monitor on `https://app.<domain>/health` (a free one is enough). |
| Data disk not mounted at boot | Docker requires the mount (`RequiresMountsFor`), so it cannot start on an empty root disk and create a blank database. |
| Failed hardware | A CloudWatch alarm recovers the instance (the data disk and the Elastic IP are kept). |
| Losing the data by a stack update | The Ubuntu image id is pinned (a new image id would replace the instance), the instance is termination-protected, a stack policy denies replacing or deleting the instance, the data volume and the bucket, and the data lives on its own volume that keeps a final snapshot if the stack is deleted. |

Residual risks you accept with one host:

- **No high availability**: a failure is an outage until recovery, and up to 3 hours of data can be lost (backup interval).
- **The application's database role is the PostgreSQL superuser** (the stock image's `POSTGRES_USER`). An SQL injection would be
  more serious than with a restricted role. EF Core parameterizes queries; moving to Amazon RDS (see "Moving to the paid plan")
  removes this, because RDS does not grant a real superuser.
- **Image tags are not digests.** The digests of the third-party images at build time are written to the bundle's `IMAGES` file.
- **A compromised host can still upload junk backups** (it has write access). Backups are versioned and old versions cannot be
  deleted by the host; restore by date (see "Backups and restore"), never blindly the latest.
- **Backup retention and deletion requests**: a deleted contact's data remains in backups for up to about 70 days (35 days of
  current versions plus 35 of old versions). State this in your data-treatment policy (habeas data).
- **Session Manager is not recorded by default.** CloudTrail shows that a session started, not what was typed. Turn on session
  logging in Session Manager preferences (S3 or CloudWatch Logs) if you need that audit trail. The Session Manager user is root.

## First deployment

Prerequisites: an AWS account on the Free plan, the AWS CLI configured with your own user (not the root user; enable MFA),
Docker on your machine, `jq`, `openssl` and `age` (macOS: `brew install age`), and a domain whose DNS you control.

1. **Create the infrastructure** (pick your default VPC and one of its public subnets, and look up the image id once):

   ```bash
   AMI=$(aws ssm get-parameter --region us-east-1 --query Parameter.Value --output text \
     --name /aws/service/canonical/ubuntu/server/24.04/stable/current/arm64/hvm/ebs-gp3/ami-id)
   aws cloudformation deploy --region us-east-1 --stack-name conversia \
     --template-file deploy/aws/cloudformation.yml --capabilities CAPABILITY_IAM \
     --parameter-overrides VpcId=vpc-xxxx SubnetId=subnet-xxxx UbuntuAmiId=$AMI AlertEmail=you@example.com
   aws cloudformation set-stack-policy --region us-east-1 --stack-name conversia --stack-policy-body file://deploy/aws/stack-policy.json
   aws cloudformation describe-stacks --region us-east-1 --stack-name conversia --query 'Stacks[0].Outputs'
   ```

   Confirm the e-mail subscription AWS sends to `AlertEmail`, or no alert reaches you.

2. **Point the DNS** of both domains (two `A` records) at the `ElasticIp` output. Both must resolve before the first start,
   or Caddy cannot obtain its certificates.
3. **Create the values** (generates every key, asks for the domains, the administrator and the optional e-mail settings):

   ```bash
   scripts/aws/put-secrets.sh --region us-east-1
   ```

   The script shows **the backups' private key once**: save it in a password manager before typing `SAVED`. It is stored
   nowhere else, and without it no backup can be restored. Also save a copy of `PRIVACY_HASH_KEY`,
   `CREDENTIAL_ENCRYPTION_KEY`, `MEDIA_ENCRYPTION_KEY` and `POSTGRES_PASSWORD` (read them with `aws ssm get-parameter
   --with-decryption`): the stored files and the contact suppressions cannot be recovered without them. The script refuses to
   change those four later (it would destroy data).

4. **Release** (builds for arm64, uploads, installs; the first run takes several minutes):

   ```bash
   scripts/aws/release.sh --stack conversia --region us-east-1
   ```

5. **Check**: open `https://app.<your domain>`, sign in at `/admin` with the administrator you set, and register the 360dialog
   webhook URL shown in the organization page (`https://api.<your domain>/api/webhooks/360dialog/<channel key>`).
6. **Remove the bootstrap password** once the administrator exists, then redeploy:

   ```bash
   scripts/aws/put-secrets.sh --region us-east-1 --unset PLATFORM_ADMIN_PASSWORD
   scripts/aws/release.sh --stack conversia --region us-east-1 --redeploy
   ```

## Values in Parameter Store

Listed with `put-secrets.sh --list` (names only). All are `SecureString` under `/conversia/prod/`, and only the names in
`deploy/aws/allowed-values.txt` are accepted.

| Name | Generated | Notes |
|---|---|---|
| `APP_DOMAIN`, `API_DOMAIN`, `ACME_EMAIL` | asked | Change with `--set`, then redeploy and update the provider callbacks (360dialog webhook, Wompi events URL). |
| `POSTGRES_DB`, `POSTGRES_USER`, `POSTGRES_PASSWORD` | yes | `POSTGRES_PASSWORD` is protected. |
| `JWT_SIGNING_KEY`, `WEB_CLIENT_ADDRESS_KEY`, `ERROR_REPORT_KEY` | yes | Rotating `JWT_SIGNING_KEY` signs everyone out. |
| `PRIVACY_HASH_KEY`, `PRIVACY_HASH_KEY_ID` | yes | `PRIVACY_HASH_KEY` is protected (docs/USERS_TENANTS_PERMISSIONS.md, "Contact suppression"). |
| `CREDENTIAL_ENCRYPTION_KEY` | yes | Protected: it encrypts every channel's 360dialog API key (docs/MESSAGING.md). |
| `MEDIA_ENCRYPTION_KEY` | yes | Protected: it encrypts the stored files. |
| `BACKUP_AGE_RECIPIENT` | yes | The public key backups are encrypted to. Not secret; its private half is never in AWS. |
| `PLATFORM_ADMIN_EMAIL`, `PLATFORM_ADMIN_PASSWORD` | asked | Remove the password after the first start (step 6). |
| `SUPPORT_CONTACT_TEXT`, `EMAIL_PROVIDER`, `EMAIL_FROM_ADDRESS`, `EMAIL_SMTP_HOST`, `EMAIL_SMTP_USERNAME`, `EMAIL_SMTP_PASSWORD` | optional | See docs/REPORTS.md. The security group allows SMTP only on 587 and 465. |
| `WOMPI_ENVIRONMENT`, `WOMPI_PUBLIC_KEY`, `WOMPI_PRIVATE_KEY`, `WOMPI_EVENTS_SECRET`, `WOMPI_INTEGRITY_SECRET` | optional | Billing (docs/BILLING.md). Unset: no gateway and `POST /api/billing/wompi/events` answers 404 even though Caddy lets it through. Add with `--set`, then redeploy. |
| `D360_API_KEY`, `MEDIA_RETENTION_DAYS`, `EMAIL_SMTP_PORT`, `EMAIL_SMTP_SECURITY`, `EMAIL_FROM_NAME` | optional | Add with `--set`; defaults are in the compose file. |

A new setting needs a line in `deploy/aws/allowed-values.txt` and one in `deploy/aws/docker-compose.yml`; nothing else changes.

## Operating it

```bash
aws ssm start-session --region us-east-1 --target <InstanceId>      # a shell, no SSH
sudo /opt/conversia/bin/compose.sh ps                                 # on the host (`config` and `convert` are disabled: they print secrets)
sudo /opt/conversia/bin/compose.sh logs --tail 100 api
sudo systemctl status conversia.service conversia-backup.timer
sudo journalctl -u conversia-backup.service -n 50
```

- **Update the application**: `scripts/aws/release.sh --stack conversia --region us-east-1`. Migrations run before the new API
  starts; take a backup first if a migration is destructive: `sudo systemctl start conversia-backup.service`.
- **Roll back**: on the host run `sudo /opt/conversia/releases/<old tag>/host/install.sh <old tag>`. It reloads that release's
  images (the host keeps the current and the previous release). Database migrations are not undone: restore a backup if the
  newer release changed the schema destructively.
- **Change a value**: `put-secrets.sh --set NAME`, then `release.sh --redeploy`.
- **Update the stack** (`aws cloudformation deploy`): always pass the same `UbuntuAmiId`, and review a change set first. The
  stack policy refuses replacing or deleting the instance, the data volume and the bucket. Deleting the stack needs you to
  disable the instance's termination protection first, and leaves a snapshot of the data volume and the bucket.
  If the instance must be replaced on purpose, take a snapshot of the data volume first and expect to re-attach it by hand.
- **Logs** rotate (10 MiB x 3 per container). Application errors are also reported to the platform's monitoring (docs/PLATFORM_ADMIN.md).
- **Alerts** come from SNS to `AlertEmail`. A failing start repeats about every two minutes until fixed, so expect several e-mails.

## Backups and restore

Every 3 hours the host writes a dump, checks that it can be listed, encrypts it with `age` to `BACKUP_AGE_RECIPIENT` and uploads
it with a `<stamp>.ok` file (SHA-256 and size) that marks it complete; media files are synced to the same bucket (35-day
retention). The instance role cannot read or delete them, and no decryption key is on the server.

Restore on any machine that has PostgreSQL 17 client tools and `age`, with your own AWS credentials and the private key you saved:

```bash
aws s3 ls s3://<bucket>/backups/db/                    # use only a <stamp>.dump.age that has a matching <stamp>.ok
aws s3 cp s3://<bucket>/backups/db/<stamp>.ok - ; aws s3 cp s3://<bucket>/backups/db/<stamp>.dump.age restore.dump.age
sha256sum restore.dump.age                             # must equal the digest in the .ok file
age -d -i backup-identity.txt restore.dump.age > restore.dump
createdb restorecheck && pg_restore --no-owner --dbname restorecheck restore.dump   # look at it before touching production
```

If you suspect the host was compromised, restore by date: list the object versions (`aws s3api list-object-versions`) and pick
a backup older than the suspected incident. Practise a restore once before relying on it. Because the Free plan ends with the
account, copy a recent dump, the media and the saved keys outside AWS regularly (the first month, then weekly) until you move to
the paid plan.

## Moving to the paid plan

1. Upgrade the account from **Billing > Free plan > Upgrade plan** before day 180. The instance, disks, bucket and values stay.
2. Create a **budget alert** in AWS Budgets (50% and 80% of the amount you accept) the same day: from then on nothing stops spending.
3. When real customers arrive, move PostgreSQL to **Amazon RDS** (automated backups, point-in-time restore, no superuser): create
   the instance, restore a dump into it, point the API and migrator connection strings in the compose file at it and remove the
   `postgres` service. The application code does not change.
4. When one instance is not enough, the same images run on ECS Fargate; media then needs an object store implementation
   (`IMediaStore` has only local and Azure today).

## Verified and not verified

Verified on a local machine (Docker, arm64) with the same images and compose file:

- `cfn-lint` and `shellcheck` pass; `put-secrets.sh` was exercised under bash 3.2 (macOS) against a simulated `aws`, and
  `render-env.sh` against hostile values (quotes, `$`, backticks, newlines round-trip and nothing is executed; names outside the
  allow-list such as `DOCKER_HOST`, `PATH` and `LD_PRELOAD` are not exported).
- The stack starts healthy with read-only filesystems, no capabilities, `no-new-privileges` and a non-root user; the migrator
  completes with its connection string only in the environment, and `--wait` accepts it.
- Through Caddy: `app` serves the Web; `api` answers 404 to everything except the two callbacks (the 360dialog callback reaches
  the API and answers 401 without its secret); a 6 MB body is refused with 413; HTTP redirects to HTTPS; an unknown host gets no
  certificate.
- Network isolation: the Web cannot reach PostgreSQL or the internet, PostgreSQL has no internet, only the API can call out, and
  no application port is published on the host.
- A database dump is read back with `pg_restore --list`, and a restore into a scratch database recreated all 46 tables; an `age`
  round trip works and a truncated file is rejected.

Not verified, because it needs a real AWS account: the stack creation itself, package availability on the Ubuntu image
(`docker-compose-v2`, `age`, `snap install aws-cli`), device detection of the data volume, Systems Manager and Parameter Store
access on the Free plan, the certificate issuance for your domains, the S3 upload and Run Command paths, the SNS alerts, the
cost figures and the recovery alarm. Run the first deployment and, if something is missing, read `/var/log/conversia-bootstrap.log`
on the host.
