# Container images

Conversia ships as three images built from two Dockerfiles. Every command runs from the repository root, which is the build context.

| Image | Dockerfile / target | What it is |
|---|---|---|
| `conversia-api` | `src/Conversia.API/Dockerfile` (default target `final`) | ASP.NET Core API: webhook ingestion, classification, metrics. Listens on 8080. |
| `conversia-migrator` | `src/Conversia.API/Dockerfile`, `--target migrator` | One-shot job: a self-contained EF Core migrations bundle that applies the migrations and exits. |
| `conversia-web` | `src/Conversia.Web/Dockerfile` | Blazor Web dashboard. Only talks to the API over HTTP. Listens on 8080. |

They stay three images on purpose: the migrator runs once per release with database rights and exits, the API and the Web scale and restart on their own, and the Web never needs a database connection.

## Build

```bash
scripts/docker-build.sh                                   # the three images, tag "local"
scripts/docker-build.sh --tag 1.4.0 --platform linux/amd64
```

The script fills the version labels from git (`git describe --tags --always --dirty`, `git rev-parse HEAD`; both optional) and prints each image with its size. Nothing is pushed. The equivalent single commands:

```bash
docker build -f src/Conversia.API/Dockerfile -t conversia-api .
docker build -f src/Conversia.API/Dockerfile --target migrator -t conversia-migrator .
docker build -f src/Conversia.Web/Dockerfile -t conversia-web .
```

The build context is small (about 0.5 MB of sources) because `.dockerignore` excludes tests, tools, docs, scripts, build output, markdown and every `.env*` file except `.env.example`. Keep it strict: anything not needed by a `COPY` should not be sent to the daemon.

### Versioning and labels

| Build arg | Default | Label |
|---|---|---|
| `APP_VERSION` | `0.0.0-local` | `org.opencontainers.image.version` |
| `GIT_SHA` | `unknown` | `org.opencontainers.image.revision` |
| `BUILD_DATE` | `unknown` | `org.opencontainers.image.created` |
| `SOURCE_URL` | the GitHub repository | `org.opencontainers.image.source` |

`org.opencontainers.image.title` and `description` are fixed per image. Labels are metadata only, so changing them re-runs a single cheap layer. Compose names the images `conversia-api|web|migrator:${CONVERSIA_TAG:-local}` and takes the build args from `CONVERSIA_VERSION`, `CONVERSIA_GIT_SHA` and `CONVERSIA_BUILD_DATE`. Release tag convention: tag every image of a release with the same version (`1.4.0`) and also record the commit in the revision label.

### Multi-arch

The images build for `linux/arm64` and `linux/amd64` (Azure usually runs amd64; development machines are often Apple Silicon):

```bash
scripts/docker-build.sh --platform linux/amd64 --tag amd64-test
```

`--platform` uses `docker buildx build --load`, so one architecture is built and loaded per run. The migrator bundle is self-contained, so its runtime identifier must match the image architecture: the Dockerfile maps BuildKit's `TARGETARCH` (`amd64` -> `linux-x64`, `arm64` -> `linux-arm64`) and fails on anything else. Building the other architecture on a different host runs the SDK under emulation and is several times slower. Publishing a multi-platform manifest to a registry is not configured (see Known limitations).

## Run

```bash
cp .env.example .env                 # set POSTGRES_PASSWORD and JWT_SIGNING_KEY
docker compose up -d --build         # postgres -> migrator -> api -> web
```

Start order is enforced with health: the migrator waits for `postgres` to be healthy, the API waits for the migrator to finish successfully, and the Web waits for the API to be healthy. To run an image alone:

```bash
docker run --rm -p 8080:8080 \
  -e ConnectionStrings__DefaultConnection="$CONNECTION" -e Jwt__SigningKey="$KEY" conversia-api
docker run --rm conversia-migrator --connection "$CONNECTION"
docker run --rm -p 8081:8080 -e Api__BaseUrl=http://host.docker.internal:8080/ conversia-web
```

### Environment

Nothing secret is baked into an image; everything below is supplied at run time.

| Variable | Used by | Required | Notes |
|---|---|---|---|
| `ConnectionStrings__DefaultConnection` | api | yes | Npgsql connection string. Add `GSS Encryption Mode=Disable`: the images ship no Kerberos libraries. |
| `Jwt__SigningKey` | api | yes | At least 32 bytes. The API refuses to start without it. The migrator gets a throwaway value (it boots the API host to find the `DbContext` and never signs a token). |
| `ErrorLogging__ReportKey` | api | no | At least 32 characters. Unset: the error report endpoint is off. Must equal the Web's `ErrorReporting__ApiKey`. |
| `Dialog360__ApiKey` | api | no | Passed through; the API does not use it (keys are stored per channel). |
| `Messaging__CredentialEncryptionKey` | api | no | Master key (base64 of 32 random bytes) of the stored 360dialog keys; unset, sending answers `503`; malformed, the API does not start (`docs/MESSAGING.md`). |
| `PlatformAdmin__Email`, `PlatformAdmin__Password` | api | no | Both set: the API creates this platform administrator at startup when no one has the email (never overwrites). Empty = none. Password: at least 12 characters, not a placeholder, or the API will not start. Compose passes them from `PLATFORM_ADMIN_EMAIL` / `PLATFORM_ADMIN_PASSWORD`; add those two to your `.env` (they are not in `.env.example` yet) and **remove `PLATFORM_ADMIN_PASSWORD` once the account exists**: the API forgets the password in memory after the bootstrap, but the container's environment keeps it for as long as the variable is set. `docs/PLATFORM_ADMIN.md`. |
| `PlatformAdmin__PasswordFile` | api | no | Instead of `PlatformAdmin__Password`: the path, inside the container, of a file that holds the bootstrap password (a Docker secret you mount; a trailing newline is dropped). Both set, or a file that is unreadable or empty, stop the API at startup with an error that names the key. Compose passes it from `PLATFORM_ADMIN_PASSWORD_FILE`. |
| `Media__Store` | api | no | `None` (default: received media is not downloaded, attachments cannot be sent), `Local` or `Azure`. See "Media storage" below and docs/MESSAGING.md. Compose passes `MEDIA_STORE`. |
| `Media__Local__RootPath`, `Media__Local__EncryptionKey` | api | with `Local` | The image creates `/var/lib/conversia/media` for the non-root user; compose mounts the `api-media` volume there. The key is base64 of 32 random bytes (`MEDIA_ENCRYPTION_KEY`); a malformed or missing one stops the API. |
| `Media__Azure__ServiceUri` or `Media__Azure__ConnectionString`, `Media__Azure__ManagedIdentityClientId`, `Media__Azure__Container` | api | with `Azure` | Exactly one of the service URL (`https://<account>.blob.core.windows.net`, the app's managed identity) or the connection string (a secret). Container name default `conversia-media`. |
| `Media__RetentionDays` | api | no | Platform default of the media retention (90). |
| `Media__Local__AllowOutsideDevelopment` | api | with `Local` outside Development | `true` to accept the local store in Production (one instance only: the compose stack). Compose passes `MEDIA_LOCAL_ALLOW_OUTSIDE_DEVELOPMENT` (default `false`); the smoke test sets it. |
| `Reports__WebBaseUrl` | api | no | Public address of the Web for the links of the manager reports (default `http://localhost:5112`; https required outside Development unless loopback). Compose: `REPORTS_WEB_BASE_URL`. docs/REPORTS.md. |
| `Email__Provider`, `Email__FromAddress`, `Email__FromName` | api | no | `None` (default: no email is sent, deliveries fail with `email_not_configured`), `Smtp` or `Pickup` (Development only). With a provider the From address is required and validated at startup. Compose: `EMAIL_PROVIDER`, `EMAIL_FROM_ADDRESS`, `EMAIL_FROM_NAME`. |
| `Email__Smtp__Host`, `__Port`, `__Security`, `__UserName`, `__Password` | api | with `Smtp` | TLS is mandatory: `StartTls` (587, default) or `SslOnConnect` (465). The password is a secret: only from the environment (`EMAIL_SMTP_PASSWORD`). Compose: `EMAIL_SMTP_*`. |
| `Api__BaseUrl` | web | yes | Base URL of the API as seen from the Web container. |
| `ErrorReporting__ApiKey` | web | no | See `ErrorLogging__ReportKey`. |
| `RateLimiting__WebClientAddressKey` (api), `Api__ClientAddressKey` (web) | api, web | no | The same secret (at least 32 characters, or the service will not start) on both. With it the Web tells the API the browser's address on login and registration, so the per-address login limit counts each browser rather than the Web container; unset, every sign-in through the Web shares the Web's budget. Compose passes both from the one `.env` variable `WEB_CLIENT_ADDRESS_KEY`. |
| `Auth__AllowInsecureCookies` | web | no | **Local plain-HTTP stack only.** Default `false`: outside Development the session cookies are always `Secure`. `true` lets them follow the request's scheme (`SameAsRequest`) so a session works on `http://localhost`. `docker-compose.yml` sets it to `true` for the local stack; remove it (or set `false`) wherever the Web is reached over the network behind TLS. |
| `ForwardedHeaders__KnownProxies__N`, `ForwardedHeaders__KnownNetworks__N` | api, web | no | The reverse proxy in front of each service (addresses or CIDR ranges). The Web also trusts the proxy's `X-Forwarded-Proto`, so it sends HSTS behind TLS. |
| `Support__ContactText` | web | no | One line of plain text (up to 300 characters) shown on the pending/suspended page so the person knows how to reach the team, for example `Escríbenos a soporte@empresa.co o al +57 300 000 0000`. Empty = no contact card. Too long or with control characters stops the Web at startup. Compose passes it from `SUPPORT_CONTACT_TEXT`; `.env.example` does not list it yet, add `SUPPORT_CONTACT_TEXT=` to your `.env` by hand. |
| `DataProtection__KeysPath` | web | no | Directory where the Web persists its Data Protection keys. The image sets it to `/keys`. Must exist and be writable or the Web refuses to start. Unset: the framework default (not persisted in a container). |
| `ASPNETCORE_ENVIRONMENT` | api, web | no | Defaults to Production. |
| `ASPNETCORE_HTTP_PORTS` | api, web | no | Defaults to 8080 in the images. |
| `--connection` (argument) | migrator | yes | Same connection string as the API. |

Compose-level variables (`.env`, see `.env.example`): `MEDIA_STORE`, `MEDIA_ENCRYPTION_KEY`, `MEDIA_AZURE_CONNECTION_STRING`, `MEDIA_AZURE_SERVICE_URI`, `MEDIA_AZURE_MANAGED_IDENTITY_CLIENT_ID`, `MEDIA_AZURE_CONTAINER`, `MEDIA_RETENTION_DAYS`, `REPORTS_WEB_BASE_URL`, `EMAIL_PROVIDER`, `EMAIL_FROM_ADDRESS`, `EMAIL_FROM_NAME`, `EMAIL_SMTP_HOST`, `EMAIL_SMTP_PORT`, `EMAIL_SMTP_SECURITY`, `EMAIL_SMTP_USERNAME`, `EMAIL_SMTP_PASSWORD`, `POSTGRES_DB`, `POSTGRES_USER`, `POSTGRES_PASSWORD`, `JWT_SIGNING_KEY`, `ERROR_REPORT_KEY`, `D360_API_KEY`, `PLATFORM_ADMIN_EMAIL`, `PLATFORM_ADMIN_PASSWORD`, `PLATFORM_ADMIN_PASSWORD_FILE`, `SUPPORT_CONTACT_TEXT`, `API_PORT`, `WEB_PORT`, `POSTGRES_PORT`, `CONVERSIA_TAG`, `CONVERSIA_VERSION`, `CONVERSIA_GIT_SHA`, `CONVERSIA_BUILD_DATE`.

### Volumes

| Volume | Mounted at | Holds |
|---|---|---|
| `postgres-data` | `/var/lib/postgresql/data` (postgres) | The database. The password is fixed here when the volume is first created. |
| `web-keys` | `/keys` (web) | The Web's ASP.NET Core Data Protection keys. |
| `api-media` | `/var/lib/conversia/media` (api) | The local media store (`Media__Store=Local`): every file encrypted with `Media__Local__EncryptionKey`. Empty with `None` or `Azure`. |

### Email of the manager reports

The compose stack sends no email by default (`EMAIL_PROVIDER=None`). For a real server set `EMAIL_PROVIDER=Smtp`, `EMAIL_FROM_ADDRESS`,
`EMAIL_SMTP_HOST` and, if it needs a login, `EMAIL_SMTP_USERNAME` and `EMAIL_SMTP_PASSWORD` in `.env`; the connection always uses TLS.
Running the API with `dotnet run` (Development), `appsettings.Development.json` uses `Email:Provider=Pickup`: every report email is written as
an `.eml` file to `.email-outbox/` at the repository root (ignored by git), to open with any mail program. Nothing leaves the machine.
Also set `REPORTS_WEB_BASE_URL` to the address people use to open the Web, or the links of the emails point to `localhost`.

### Media storage

- **Development and this compose:** `MEDIA_STORE=Local`, `MEDIA_LOCAL_ALLOW_OUTSIDE_DEVELOPMENT=true` (the images run as Production) and
  `MEDIA_ENCRYPTION_KEY=$(openssl rand -base64 32)` in `.env` (all new; add
  them by hand, `.env.example` does not list them yet). Losing the key makes the stored files unreadable (the messages stay). The smoke test
  runs with `Local` and a throw-away key.
- **Production (Azure):** a Storage account with a **private** container (no anonymous access; the API refuses a public one), "Secure transfer
  required", and preferably the App Service's managed identity with the role *Storage Blob Data Contributor* on the container
  (`Media__Azure__ServiceUri`), so no secret is configured. Azure encrypts blobs at rest by default (Microsoft-managed keys; customer-managed
  keys in Key Vault are an option of the account). Lifecycle rules are not needed: the API purges by the companies' retention.
- **Azurite** (the Azure Storage emulator) is what the integration tests use, in a Testcontainers container
  (`mcr.microsoft.com/azure-storage/azurite`); to try the Azure adapter by hand, run it and point `Media__Azure__ConnectionString` at
  `UseDevelopmentStorage=true`-style settings of the emulator.

The Web uses Data Protection to protect the sign-in cookie and the antiforgery tokens of every form. Without persisted keys, each container restart or recreate (`docker compose up --build` included) generates a new key ring, so every cookie and every form that was open before the restart is rejected. The `web-keys` volume keeps the ring across restarts; the application name is fixed (`Conversia.Web`) so the keys belong to this app only. The Dockerfile creates `/keys` owned by the non-root app user before dropping privileges, so a fresh named volume inherits a writable directory.

The keys are stored **unencrypted** on the volume. That is acceptable on a single host and for development, where the volume is as private as the machine; keep it that way and do not share it. `docker compose down -v` deletes the keys together with the database (everyone has to sign in again). Follow-up for production: protect the ring with Azure Key Vault and Blob Storage (`PersistKeysToAzureBlobStorage` + `ProtectKeysWithAzureKeyVault`) and share it across replicas; not configured yet.

## Health checks

| Image | Endpoint | Meaning |
|---|---|---|
| api | `GET /health` | The webhook queue can be read from PostgreSQL. `Healthy` and `Degraded` (old pending events, many failures) answer `200`; `Unhealthy` (database unreachable) answers `503`. |
| web | `GET /health` | The process is serving. Liveness only: it does not call the API, so a database outage does not take the Web out of rotation. |

Both are anonymous and return just the status word. The `HEALTHCHECK` lives in the image (interval 15 s, timeout 5 s, start period 20-30 s, 3 retries), so `docker run` and compose behave the same and `depends_on: condition: service_healthy` works without extra configuration.

**The probe.** The runtime image has no `curl` or `wget`. `docker/healthcheck.sh` opens a TCP connection with bash's built-in `/dev/tcp`, sends `GET /health` and requires an `HTTP/1.x 200` status line. Reasons: bash is already in the image (no package to install or patch, no larger attack surface), it runs as the unprivileged app user, it costs a few milliseconds instead of starting a second .NET runtime every 15 seconds, and reading the status line catches a hung or failing app that a bare port check would miss. If the base image ever changes to one without bash (a distroless or chiseled variant), replace the probe with a small dotnet-based one; the smoke test fails if the probe stops working.

A failing health check does not restart a container by itself (Docker only reports it). In production the orchestrator should use the same endpoint: liveness against the Web, readiness against the API.

## Smoke test

`scripts/docker-smoke-test.sh` is the acceptance test of the images. It needs `docker` (compose >= 2.24), `curl`, `jq`, `openssl` and `python3`, and takes about 80 seconds on a warm build cache (a cold native build adds roughly 30-40 seconds; the amd64 build under emulation on Apple Silicon took about 160 seconds).

```bash
scripts/docker-smoke-test.sh            # build, test, tear everything down
scripts/docker-smoke-test.sh --keep     # leave the stack running; prints URLs, never secrets
scripts/docker-smoke-test.sh --quick    # skip waiting for Docker to flag the API as unhealthy
```

It builds the three images with a throwaway tag (`smoke-<random>`), starts its own compose project on free loopback-only ports with random per-run secrets kept in a mode-600 temp directory outside the repository, and prints one `PASS`/`FAIL` line per check. The exit status is non-zero if anything failed. It checks:

- labels, `HEALTHCHECK` and a non-root user on all three images; no secret of the run in `docker history` or `docker image inspect`;
- PostgreSQL healthy, migrator exit 0, and the number of applied migrations equal to the migration classes in the repository;
- API and Web `/health`, container health `healthy`, `/` and `/login` render, every CSS and JavaScript asset the login page references (including `blazor.web.js`) answers 200 with the right content type and an immutable cache header;
- non-root and read-only `/app` in the running containers, secrets present only as run-time environment;
- end to end: bootstrap a platform administrator with a random password, register a tenant (it is Pending: company endpoints answer `403 tenant_not_active`), check that an admin token is `401` on company endpoints and a company token `401` on the admin API, activate the company and set a quota of 1 through the admin API, create a branch, an advisor and a channel (inactive; its webhook answers 401), switch it on, check a second line is refused beyond the quota (409), suspend and reactivate the company (API `403`, webhook `401`, then `200`), and then post an inbound message and an echo to the webhook with the secret returned once, a redelivery (idempotent), a wrong secret and an unknown key (401), wait for the conversation, all six metrics endpoints, and a sign-in and conversation list through the Web;
- logs: no Error-level entries or stack traces (the migrator's expected first read of a missing `__EFMigrationsHistory` aside), no phone number, contact name or message text, no secret;
- Data Protection keys: a login form is fetched (cookie and antiforgery token), only the Web container is recreated (a plain `restart` keeps the container file system and would hide the problem), and the same form is submitted afterwards; an antiforgery rejection (400) fails the check, and a key file must exist in `/keys`;
- failure mode: with PostgreSQL stopped the API `/health` answers 503 and Docker marks the container unhealthy without a crash loop; the Web stays healthy; everything recovers when PostgreSQL returns.

It only creates and removes resources of its own project (`down -v --rmi local` plus its own tags) and never reads the repository's `.env`. CI runs it as the `docker` job of `.github/workflows/tests.yml`.

## Local LLM validation over Replay

> **Development only. Never in production.** The overlay runs the API in the `Development` environment (OpenAPI, developer error pages,
> sandbox conversations included in the LLM path) and approves the LLM privacy switch for this local stack. The API itself refuses
> `Classification:Provider=Llm` and `Classification:Llm:Client=Replay` in any other environment. Because Development exposes OpenAPI and
> developer error pages, the overlay publishes the API and the Web on **127.0.0.1 only**: it replaces the base port mappings with
> `ports: !override` (a plain `ports:` list would be merged with the base `0.0.0.0` mapping; needs Docker Compose 2.24+). Check with
> `docker compose -f docker-compose.yml -f docker-compose.simulator.yml -f docker-compose.llm-dev.yml config | grep -A3 ports`.

`docker-compose.llm-dev.yml` turns on the LLM classifier (docs/CLASSIFICATION.md, "The LLM provider") over the **replay** client: no API key,
no network call, zero cost. Every conversation gets a fixed, valid reading (or a canned one from `Classification__Llm__ReplayPath`), so the
whole path runs end to end: pseudonymizer, preprocessor, prompt, mapper, Won guard, breaker, log line and the profile write.

```bash
cp .env.example .env    # if not done yet; fill in POSTGRES_PASSWORD and JWT_SIGNING_KEY
docker compose -f docker-compose.yml -f docker-compose.simulator.yml -f docker-compose.llm-dev.yml up -d --build
```

Compose merges the `environment` maps: the simulator overlay shortens both debounces to 5 s (`Classification__DebounceSeconds`,
`Classification__Llm__DebounceSeconds`; the LLM default is 300 s) and the LLM overlay sets `Provider=Llm`, `Client=Replay`,
`PrivacyApproved=true`, `TimeoutSeconds=8`, `MaxRetries=0`. Then:

1. Create a company and a line, and play conversations through the webhook with the simulator (docs/SIMULATOR.md), or turn on the company's
   internal sandbox and start a simulated conversation from `/conversaciones/simular` (docs/SANDBOX.md). **Switch the AI on for the company
   first** (`/admin/empresas/{id}/ia/activar`, docs/PLATFORM_ADMIN.md): it is off by default and, while it is off, the rules read everything
   and no call is made. Each call is then recorded in the company's usage (`/admin/empresas/{id}`, "Inteligencia artificial"). The LLM reads
   a company on its **schedule** (docs/CLASSIFICATION.md, "When the AI reads"), nightly at 01:00 Bogota by default: to see it now, set the
   company's schedule to "Casi en tiempo real" (or "Cada noche" with the current hour) in "Límites" on the same page. A nightly company goes in
   a Message Batch; the Replay batch client answers it at once and the next poll (`Classification__Llm__Batch__PollSeconds`, 60 s) applies it.
2. Wait for the debounce (about 5 s) and look for the call in the API log:
   `docker compose logs api | grep "LLM classification"`. Each line carries the ids, `Sandbox`, provider, model (`replay`), status, the four
   token counters, the estimated USD (0 with replay) and the preprocessor statistics, never text.
3. Tear down: `docker compose -f docker-compose.yml -f docker-compose.simulator.yml -f docker-compose.llm-dev.yml down` (add `-v` to drop the data).

### Against the real API

`docker-compose.llm-real.yml` switches the same stack to the real Anthropic API. It **costs money and sends data** (pseudonymized
conversations) to the provider: use synthetic conversations only. It always goes on top of `docker-compose.llm-dev.yml`, which keeps the ports
on loopback. With the real client **only sandbox conversations** are sent (`Classification:Llm:AllowRealClientNonSandbox=false`, the
default); simulator conversations arrive through the webhook as real ones, so they are read by the rules unless you set that switch, which is
meant only for after the privacy review and the processor agreement. Sandbox text is typed by staff and may still contain real data: it goes
through the pseudonymizer like everything else, but never paste a real customer chat into it. Put the key in your local `.env` (never in a file of the repository):

```bash
# .env
ANTHROPIC_API_KEY=<your key>
```

```bash
docker compose -f docker-compose.yml -f docker-compose.simulator.yml -f docker-compose.llm-dev.yml -f docker-compose.llm-real.yml up -d --build
```

Compose stops with a clear message if `ANTHROPIC_API_KEY` is empty. The overlay maps it to `Anthropic__ApiKey` and sets
`Classification__Llm__Client=Anthropic`; the log line of each call then shows real tokens (cache reads included) and the estimated USD.

## Upgrade notes

### Platform limits, licences and AI usage (migration `AddPlatformLimitsLicensesAndUsage`)

* **AI off by default, Development included.** Every company, existing ones too, starts with the AI switched off. The Replay and real-API
  overlays above make no LLM call until the platform administrator switches the AI on for the company (`/admin/empresas/{id}/ia/activar`, with a
  reason and the version of the accepted terms; docs/PLATFORM_ADMIN.md, "Upgrade notes"). Do it before testing.
* **Index builds without blocking writes.** The migration creates `IX_WebhookEvents_ReceivedAt` and `IX_Conversations_TenantId_ClosedAt` with
  `CREATE INDEX CONCURRENTLY IF NOT EXISTS`, each outside the migration's transaction, so webhooks and conversations keep being written while
  they build (on a large table it can take a while; the migrator waits). The rest of the migration (new columns with defaults and new tables)
  runs in its own transaction first. If the migrator is interrupted during a concurrent build, PostgreSQL may leave the index `INVALID`:
  check with `SELECT c.relname, i.indisvalid FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid WHERE c.relname IN
  ('IX_WebhookEvents_ReceivedAt', 'IX_Conversations_TenantId_ClosedAt');`, drop an invalid one (`DROP INDEX CONCURRENTLY "<name>";`) and run the
  migrator again. Rolling back (`dotnet ef database update AddLlmClassificationState`) drops them `CONCURRENTLY` too. Verified on a fresh
  database, on one at the previous migration with data, and back.

## Troubleshooting

Start with the logs of the failing service: `docker compose logs --tail 50 api` (also `web`, `migrator`, `postgres`), and `docker compose ps -a` for the state and health of every container.

**Port already allocated.** Symptoms: `Bind for 127.0.0.1:5432 failed: port is already allocated` (or `0.0.0.0:5030` / `5112`) on `docker compose up`; some containers show as `Created`; the postgres container runs but is detached from the compose network, so the migrator or the API fails with `Name or service not known` for host `postgres`. Another program (often another project's PostgreSQL on 5432) owns the host port. Fix: pick free ports in `.env` and recreate the stack.

```bash
# .env
POSTGRES_PORT=15432
API_PORT=15030
WEB_PORT=15112
```

```bash
docker compose down && docker compose up -d
```

Only the host side changes; containers keep talking to each other on the internal ports. The URLs become `http://localhost:15030` (API) and `http://localhost:15112` (Web).

**`password authentication failed` (`28P01`).** The PostgreSQL password is written into the data volume the first time the volume is created; changing `POSTGRES_PASSWORD` in `.env` afterwards does not change it, so the API and the migrator are refused. Either put the old password back in `.env`, change the password inside the database (`docker compose exec postgres psql -U <user> -d <db> -c "ALTER USER <user> PASSWORD '<new>'"`), or recreate the volume with `docker compose down -v` (**this deletes this project's database and the Web's keys**) and start again.

**A form fails after a restart (`AntiforgeryValidationException`, "key not found in the key ring").** A form or session opened before the restart was protected with keys the new container did not have. Current compose files keep the keys in the `web-keys` volume (see Volumes), so this no longer happens on a normal restart or `up --build`. Browser tabs left open from before you first got the volume still hold tokens made with the lost keys: reload them (and sign in again once). If it keeps happening, check `docker volume ls` for `<project>_web-keys` and that the Web logs do not say it stores keys in `/home/app/.aspnet/DataProtection-Keys`, which means `DataProtection__KeysPath` is not set. `down -v` also wipes the keys.

## Security properties

- All three images run as the non-root `app` user (uid 1654); `/app` is owned by root and is not writable by the process.
- No secret is baked in. Secrets arrive as environment variables or arguments at run time; the smoke test searches the image metadata for them.
- The build context is strict (`.dockerignore`), so `.env` files, tests, docs and tools never reach the daemon or an image layer.
- The Web's Data Protection keys live in the `web-keys` volume, unencrypted (see Volumes); the directory is mode 0700 and owned by the app user.
- The healthcheck script is root-owned, mode 0555, and only talks to localhost.
- Containers listen on plain HTTP (8080). Terminate TLS in a reverse proxy and configure forwarded headers (see `docs/WEBHOOKS.md`).
- Outside Development the Web's session cookies are always `Secure`, whatever scheme the container sees, unless
  `Auth__AllowInsecureCookies=true`. The compose file sets that opt-out because its local stack is plain http; it is for local use only:
  any deployment reached over the network terminates TLS and must leave it unset.
- The EF Core bundle is built with a placeholder signing key that exists only for that single build command.

## Known limitations

- No registry push, image signing or SBOM/provenance configuration; the build script loads images into the local daemon only.
- Images are not scanned for vulnerabilities. Next step: `docker scout cves` or Trivy in CI (not installed here).
- The base images (`mcr.microsoft.com/dotnet/aspnet:10.0`, `sdk:10.0`, `runtime-deps:10.0`) use floating tags; pin digests for reproducible releases.
- Images are large (about 370-400 MB) because they use the full Ubuntu-based runtime and ship debug symbols; a chiseled base and `--no-symbols` publish would shrink them.
- The migrator receives the database password in its command line (visible in `docker inspect` of that container). Acceptable for local compose; use a secret store or Key Vault in production.
- `docker compose up` waits for the API to be healthy before starting the Web, so a slow API start delays the Web.
- The smoke test builds on the host architecture only; the amd64 build is verified separately (see Multi-arch).

## Billing behind a proxy

The Wompi events endpoint (`POST /api/billing/wompi/events`, docs/BILLING.md) limits forged events per client address. Behind a reverse
proxy, configure the forwarded headers (`ForwardedHeaders:KnownProxies` / `KnownNetworks`) so that address is the real client's; without them
every caller shares the proxy's address. Verified events are never blocked by that budget, so Wompi keeps working either way. The images
carry the `America/Bogota` time zone data the billing calendar needs; the smoke test checks it.
