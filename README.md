# Conversia

Conversia reads the WhatsApp sales conversations between advisors and customers in the
background and turns them into metrics and an executive dashboard, so the managers of a
small or medium company can see why customers do not buy. Advisors keep answering
manually; Conversia only reads, classifies, stores and analyzes. It does not reply to
anyone.

> **Test version.** This is the pilot under construction (first customer: a laser
> hair-removal company with four branches). Behavior, screens and data may change, and
> it is not a certified product. Open questions and scope live in [`CLAUDE.md`](CLAUDE.md).

Provenance: the codebase started from an internal .NET template and has since been
adapted to PostgreSQL and rewritten around this product.

## What it does

- **Ingestion** — receives the incoming and outgoing messages of a WhatsApp Business number
  through the webhook of the provider (360dialog), stores them idempotently and processes
  them in a background worker ([`docs/WEBHOOKS.md`](docs/WEBHOOKS.md)).
- **Classification** — a rule-based classifier (Spanish rules, no AI model) reads each
  conversation and extracts the service asked about, the reason for interest, the
  objection and the outcome: won, lost or in follow-up
  ([`docs/CLASSIFICATION.md`](docs/CLASSIFICATION.md)).
- **Metrics** — conversion by branch, advisor and source; how far the conversations without a sale got (closing point); first-response time;
  unanswered conversations; top reasons for not closing; volume by day and hour; and
  alerts ([`docs/METRICS.md`](docs/METRICS.md)).
- **Executive dashboard** — `/panel` shows six headline numbers, alerts and the breakdowns.
  `/conversaciones` lists the chats and shows each thread with its classification, and
  lets a person send a plain-text message into an open one (manual, not a bot:
  [`docs/MESSAGING.md`](docs/MESSAGING.md#from-the-web));
  `/mensajes` ("Mensajes recibidos") and `/mensajes/eventos` ("Entregas del webhook") show
  what the webhook received, to check that messages are arriving;
  `/organizacion` manages branches, advisors and WhatsApp numbers (the lines used out of
  the company's quota, and the 360dialog API key of each number, which is written and
  never shown again); `/users` manages users and their permissions.
  A company that is still pending or suspended sees `/cuenta-pendiente` instead.
- **Platform administration** — `/admin/login` is the administrator's own sign-in;
  `/admin` lists the companies, `/admin/empresas/{id}` approves, suspends and sets the line
  quota of one, and `/admin/auditoria` shows every change
  ([`docs/PLATFORM_ADMIN.md`](docs/PLATFORM_ADMIN.md)).
- **Internal sandbox mode** — the platform administrator can put a company in a test mode
  that leaves 360dialog out: a simulated customer writes through the real ingestion
  pipeline, the advisor's messages are recorded without reaching any phone, and the
  dashboard shows only that test data, which is marked and never mixed with real numbers
  ([`docs/SANDBOX.md`](docs/SANDBOX.md)).
- **AI sales assistant** — off by default; once the owner switches it on, it attends a customer nobody answered within the
  company's delay, from the company's published knowledge base, and leaves the conversation pending human review when it gets
  out of hand. Never claims to be a person; advisors can take over at any moment. Unit 5a is deterministic (no model yet)
  ([`docs/ASSISTANT.md`](docs/ASSISTANT.md)).
- **Data separation** — every record belongs to a company (tenant); access is controlled
  per company and per permission. The design takes the Colombian data-protection law
  (Ley 1581 de 2012) into account; the project makes no certification claim.
- **Spanish UI** — the interface and the messages the API returns to users are in Spanish;
  code, logs, configuration keys, routes and JSON property names are in English.
- **Not included** — automatic replies or a chatbot, integrations with external CRM/ERP
  systems, and a mobile app.

## Stack

- .NET 10 (LTS)
- ASP.NET Core Web API (Controllers) + Blazor Web App (static server-side
  rendering, cookie sign-in) as the front end
- EF Core 10 + PostgreSQL 17 (Npgsql)
- xUnit, Moq (unit tests), Testcontainers.PostgreSql (integration tests —
  real PostgreSQL in Docker, spun up and torn down per test run)
- GitHub Actions (`.github/workflows/tests.yml`) builds the solution and
  runs all six test projects (and the Docker smoke test) on every push/PR to `main`

## Solution layout

Four layers plus the web front end, a background worker inside the API, and a
development-only simulator:

```
WhatsApp -> 360dialog -> webhook (API) -> stored events -> background worker
                                  |                              |
                                  v                              v
                             PostgreSQL <---- classification (rules) ----> metrics API -> Web dashboard
```

```
src/
  Conversia.Domain          entities, enums, domain interfaces — no dependencies
  Conversia.Application     use-case services, DTOs, validation — depends on Domain
  Conversia.Infrastructure  EF Core, repositories, JWT, auth handler — depends on Domain + Application
  Conversia.API             ASP.NET Core Web API — depends on all three
  Conversia.Web             Blazor front end — depends on Application only, talks to the API over HTTP
tests/
  Conversia.Domain.UnitTests
  Conversia.Application.UnitTests
  Conversia.Infrastructure.UnitTests   permission authorization handler
  Conversia.IntegrationTests           the API against real PostgreSQL (Testcontainers)
  Conversia.Web.IntegrationTests       the Web against the real API + PostgreSQL (Testcontainers)
  Conversia.WebhookSimulator.UnitTests the simulator's chats, plan, payloads and commands (no network)
tools/
  Conversia.AssistantEval              the AI sales assistant's evaluation set and runner (Replay by default; --real with a key) (docs/ASSISTANT.md)
  Conversia.WebhookSimulator           dev-only: fills a local API with believable WhatsApp conversations (docs/SIMULATOR.md)
docs/                                    ARCHITECTURE, WEBHOOKS, METRICS, CLASSIFICATION, ASSISTANT, SIMULATOR, DOCKER, ...
docker-compose.yml, .env.example         full local stack
docker/healthcheck.sh                    container health probe (bash /dev/tcp, no curl in the image)
scripts/docker-build.sh                  builds the conversia-api, -migrator and -web images
scripts/docker-smoke-test.sh             image acceptance test: builds and exercises the real stack
```

Read `docs/ARCHITECTURE.md` before adding anything — it defines the
dependency direction and per-layer conventions of the project. Background work (webhook
event processing, classification, closing idle conversations, retention) runs in hosted
services inside the API process.

## Quick start with Docker Compose

Prerequisite: Docker with Compose v2. Nothing else is needed — no .NET SDK.

```bash
cp .env.example .env     # then edit the required secrets
docker compose up -d --build
```

- `POSTGRES_DB`, `POSTGRES_USER`, `POSTGRES_PASSWORD` — database, user and
  password of the PostgreSQL container; the API and the migrator get the
  same values in their connection string. Avoid `;`, `=` and `"` in the
  password.
- `JWT_SIGNING_KEY` — at least 32 bytes (`openssl rand -base64 48`).
- Compose fails immediately with a message if any of them is missing. `.env`
  is git-ignored.

Services: `postgres` (`postgres:17-alpine`, with a `pg_isready` healthcheck
and the `postgres-data` volume), `migrator` (one-shot job that applies the EF Core migrations
through a migrations bundle and exits), `api` and `web`. The API and Web
start only after the migrator completed successfully.

| What | URL |
|---|---|
| Web | http://localhost:5112 |
| API | http://localhost:5030 |
| PostgreSQL | `127.0.0.1:5432` (`POSTGRES_USER` / `POSTGRES_PASSWORD`) |

Host ports can be changed with `WEB_PORT`, `API_PORT` and `POSTGRES_PORT` in
`.env`. Open the Web, register a company and sign in. A new company is
**Pending** and cannot register or activate WhatsApp numbers until a platform
administrator activates it and sets its line quota: add `PLATFORM_ADMIN_EMAIL` and
`PLATFORM_ADMIN_PASSWORD` to `.env` (not in `.env.example` yet) before the first
start and use `/admin/login` ([`docs/PLATFORM_ADMIN.md`](docs/PLATFORM_ADMIN.md)).
Stop with `docker compose down`; add `-v` to also delete the database volume.

To test with real WhatsApp messages through the 360dialog sandbox, follow
[`docs/PRUEBAS_SANDBOX.md`](docs/PRUEBAS_SANDBOX.md) (in Spanish): step by step, with an
acceptance checklist.

To fill the stack with believable WhatsApp conversations (branches, advisors, numbers
and chats the classifier and the dashboard can show), use the webhook simulator:
[`docs/SIMULATOR.md`](docs/SIMULATOR.md). If a port is already in use, you get
`password authentication failed`, or forms fail after a restart, see
[Docker troubleshooting](docs/DOCKER.md#troubleshooting).

The images, their build arguments and labels, health checks, multi-arch builds
and the smoke test (`scripts/docker-smoke-test.sh`) are described in
[docs/DOCKER.md](docs/DOCKER.md).

Notes: the containers listen on plain HTTP (port 8080 inside), so put a
TLS-terminating reverse proxy in front for anything beyond local use.
Behind a proxy or load balancer, configure the API's forwarded headers with
trusted proxies: otherwise the per-IP rate limits (login and the error
report endpoint) see the proxy's IP, so all clients, including the Web's
error reports, share one budget (see [docs/ERRORS.md](docs/ERRORS.md)).
The Web's auth cookie keys persist in the `web-keys` volume, so restarting `web`
keeps users signed in. The Docker builds restore NuGet packages from nuget.org, so
the build needs internet access.

## Quick start without Docker (for development)

Prerequisites: .NET 10 SDK and a PostgreSQL 17 you can reach (Docker is
needed for the integration tests; `docker compose up -d postgres` is the
quickest way to get a database).

```bash
dotnet restore
dotnet build
```

Configure the API (user secrets or environment variables, never in
committed files):

```bash
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "Host=localhost;Port=5432;Database=conversia;Username=conversia;Password=<your password>" --project src/Conversia.API
dotnet user-secrets set "Jwt:SigningKey" "<random-secret-of-32+-bytes>" --project src/Conversia.API
# or: export Jwt__SigningKey="<random-secret-of-32+-bytes>"
```

Apply migrations:

```bash
dotnet ef database update --project src/Conversia.Infrastructure --startup-project src/Conversia.API
```

Run the API (https://localhost:7199, http://localhost:5030):

```bash
dotnet run --project src/Conversia.API --launch-profile https
```

Run the Web app (https://localhost:7221, http://localhost:5112) in a second
terminal; it needs the API to be running:

```bash
dotnet run --project src/Conversia.Web --launch-profile https
```

The Web's default `Api:BaseUrl` is the API's https launch URL. Trust the
dev certificate once with `dotnet dev-certs https --trust`, then open
https://localhost:7221, register a company and sign in. Use an https
`Api:BaseUrl` wherever the API redirects http to https (as it does with
the https launch profile), because the bearer token would not survive
the redirect.

## Configuration reference

Every key can be set in `appsettings*.json`, user secrets, or as an
environment variable (`:` becomes `__`, e.g. `Jwt__SigningKey`).

| Key | App | Default | Description |
|---|---|---|---|
| `ConnectionStrings:DefaultConnection` | API | `Host=localhost;Port=5432;Database=conversia;...` (placeholder) | PostgreSQL (Npgsql) connection string. Set it per environment. |
| `Jwt:SigningKey` | API | placeholder (rejected at startup) | HS256 signing secret, at least 32 bytes (UTF-8). Required. |
| `Jwt:Issuer` | API | `Conversia` | Token issuer, validated on every request. |
| `Jwt:Audience` | API | `Conversia` | Token audience, validated on every request. |
| `PlatformAdmin:Email` | API | empty | With `PlatformAdmin:Password`, creates the first platform administrator at startup when none has that email (never overwrites one). Empty = no bootstrap. Compose: `PLATFORM_ADMIN_EMAIL`. `docs/PLATFORM_ADMIN.md`. |
| `PlatformAdmin:Password` | API | empty | At least 12 characters, not a template placeholder, otherwise the API will not start (the error names the key only). Compose: `PLATFORM_ADMIN_PASSWORD`. It is only needed until the account exists: **remove it from your `.env` after the first start** (the API forgets it in memory right after the bootstrap, but the container's environment keeps it as long as the variable is set). |
| `PlatformAdmin:PasswordFile` | API | empty | Instead of `PlatformAdmin:Password`: the path of a file that holds the password (for example a Docker secret mounted at `/run/secrets/...`); a trailing newline is dropped. Setting both is a startup error, and so is a file that is unreadable or empty (the error names the key, never the path). Compose: `PLATFORM_ADMIN_PASSWORD_FILE`. |
| `PlatformAdmin:TokenMinutes` | API | `60` | Lifetime of the administrator's token (1 to 720). |
| `RateLimiting:Login:PermitLimit` | API | `10` | Login requests allowed per IP per window. Whole number >= 1, otherwise the API will not start. |
| `RateLimiting:Login:WindowSeconds` | API | `60` | Length of the login rate-limit window in seconds. Whole number >= 1. |
| `RateLimiting:WebClientAddressKey` | API | *(unset: off)* | Shared key (>= 32 characters, otherwise the API will not start) that lets the Web tell the API the browser's address on sign-in and registration, so the per-IP limits count each browser instead of the Web server. Must equal the Web's `Api:ClientAddressKey`. Unset or wrong key: the address header is ignored. A secret: set it from the environment (`RateLimiting__WebClientAddressKey`). |
| `Reports:WebBaseUrl` | API | `http://localhost:5112` | Public address of the Web for the links of the manager reports (https outside Development unless loopback). Other `Reports:*` keys: `docs/REPORTS.md`. |
| `Email:Provider` | API | `None` | Email of the manager reports: `None`, `Smtp` (TLS required; `Email:FromAddress`, `Email:Smtp:Host`, ... ) or `Pickup` (Development: `.eml` files). `docs/REPORTS.md`. |
| `ErrorLogging:Enabled` | API | `true` | Store unexpected errors. `false`: the code is still generated, returned and logged, nothing is stored. `true`/`false` only, otherwise the API will not start. |
| `ErrorLogging:RetentionDays` | API | `90` | Error rows older than this are purged. 1 to 3650. |
| `ErrorLogging:MaxPerFingerprintPerMinute` | API | `20` | Rows stored per defect and minute; beyond it an error still gets a code and a log entry. Whole number >= 1. |
| `ErrorLogging:PersistTimeoutSeconds` | API | `3` | How long a failing request waits for its error row to be written. 1 to 30. |
| `ErrorLogging:ReportRateLimitPerMinute` | API | `60` | Reports per client IP and minute accepted by `POST /api/diagnostics/errors`. Whole number >= 1. |
| `ErrorLogging:ReportKey` | API | *(unset)* | Shared secret (>= 32 characters) of `POST /api/diagnostics/errors`; **unset turns the endpoint off** (`404`). Set it as a secret, never in a committed file. |
| `Dialog360:ApiKey` | API | *(empty)* | The 360dialog API key. Bound but **not used by the API**: the key that sends messages is stored per channel (`docs/MESSAGING.md`). In compose it comes from `D360_API_KEY`. Set it as a secret, never in a committed file. |
| `Messaging:CredentialEncryptionKey` | API | *(unset)* | Master key that encrypts each channel's 360dialog API key: base64 of exactly 32 random bytes (`openssl rand -base64 32`). **Unset: the API runs and sending answers `503`**; malformed: the API does not start. In compose it comes from `CREDENTIAL_ENCRYPTION_KEY`. Set it as a secret, never in a committed file. |
| `Messaging:CredentialEncryptionKeyId` | API | `1` | Id written in front of every value the master key encrypts. 1 to 32 letters, digits, `-` or `_`. |
| `Messaging:SendRateLimitPerMinute`, `Messaging:TenantSendRateLimitPerMinute` | API | `30`, `120` | `POST /api/conversations/{id}/messages` per minute and user, and per minute and company (sliding windows); the next one answers `429` with `Retry-After`. Whole numbers >= 1. |
| `Assistant:TermsVersion` | API | `asistente-2026-11` | The AI sales assistant terms an owner accepts to switch it on. Other `Assistant:*` keys (job pace, lease, timeout): `docs/ASSISTANT.md`. |
| `Assistant:Generator` | API | `None` | `Llm`: the AI sales assistant answers with Claude Haiku 5.5 (Development only; needs `Assistant:Llm:PrivacyApproved=true` and, with `Assistant:Llm:Client=Anthropic`, `Anthropic__ApiKey`; `Replay` needs no key). Real conversations only with `Assistant:Llm:AllowRealClientNonSandbox`. Caps, prompts, checks and evaluation: `docs/ASSISTANT.md`, "The model". |
| `Licensing:RequireAssignedLicense` | API | `false` | `true`: a company can switch a line on only with a 360dialog licence assigned to it for that number, and releasing the licence switches the line off. `false`: lines work as before and licences are linked for reporting only. `docs/PLATFORM_ADMIN.md`, "Line licences". |
| `Usage:Retention:Enabled`, `Messaging:TenantSendLimitRefresh:Enabled` | API | `true`, `true` | The purge of the AI distinct conversation sets (older than the previous month) and of the send counters (older than 90 days), every 6 hours; and the reload of the per-company send limits every 30 s. Switch them off only in tests: without the reload an instance only knows the limits saved through itself. |
| `Privacy:HashKey` (compose: `PRIVACY_HASH_KEY`), `Privacy:HashKeyId` (`PRIVACY_HASH_KEY_ID`) | API | none, `1` | **Required outside Development**: base64 of at least 32 random bytes (`openssl rand -base64 32`) that keys the hashes kept of suppressed customers' numbers and deleted companies' names. Unset in Development: a fixed non-secret key and a startup warning. To rotate, set a new key and id and move the old one to `Privacy:RetiredHashKeys:<old id>` (docs/USERS_TENANTS_PERMISSIONS.md, "Contact suppression"). Add `PRIVACY_HASH_KEY` to your `.env` before upgrading: compose refuses to start without it. |
| `Tenants:Deletion:RetentionDays` | API | `30` | Days a cancelled company's data is kept before it is deleted (1 to 365; it can be reactivated until the deletion starts). docs/PLATFORM_ADMIN.md, "Deleting a company's data". |
| `Tenants:Deletion:Enabled`, `Tenants:Deletion:IntervalMinutes`, `Tenants:Deletion:BatchSize` | API | `true`, `60`, `1000` | The deletion job: runs at startup, every interval (1 to 1440 minutes) and when an administrator asks to delete now; rows per batch (100 to 10,000), each batch its own short transaction. Switch it off only in tests. |
| `Billing:Wompi:Environment` | API | (unset) | `Sandbox` or `Production`: switches the Wompi gateway on (fixed base URL per environment). Unset: charges are created but nothing is sent and the events endpoint answers 404. docs/BILLING.md. |
| `Billing:Wompi:PublicKey`, `Billing:Wompi:PrivateKey`, `Billing:Wompi:EventsSecret`, `Billing:Wompi:IntegritySecret` | API | | Required with the environment, each with its environment's prefix (`pub_test_`, `prv_test_`, `test_events_`, `test_integrity_` or `_prod_`); the API refuses to start otherwise. Secrets: environment variables or Key Vault, never the repository. |
| `Billing:Dunning:RetryDays`, `Billing:Dunning:GraceDays`, `Billing:Dunning:CancelAfterSuspendedDays`, `Billing:Dunning:AttemptHourLocal` | API | `1,3,5`, `7`, `30`, `9` | Retries after the due date, days before the billing suspension, days suspended before cancelling for non-payment (0 = never), local hour of the automatic attempts. |
| `Billing:Job:Enabled`, `Billing:Job:IntervalSeconds`, `Billing:Job:BatchSize`, `Billing:PaymentLinkValidDays` | API | `true`, `60`, `100`, `3` | The billing job (switch it off only in tests) and the validity of a payment link. |
| `Billing:Events:RateLimitPerMinute`, `Billing:Events:FailedRateLimitPerMinute`, `Billing:Events:MaxAgeHours` | API | `600`, `30`, `72` | Verified events per minute (platform-wide), forged or stale ones per client address, and the oldest signed event accepted. |
| `PlatformMonitoring:*` | API | see docs | Thresholds of the administrator's monitoring flags (`OverviewCacheSeconds` 20, the per-process cache of the overview, 0 to 300; `WebhookBacklog` 500, `WebhookOldestPendingMinutes` 10, `ClassificationBacklog` 500, `ClassificationOldestMinutes` 60, `FailedDeliveryRatePercent` 5 with `MinDeliveriesForRate` 20, `SilentLineHours` 24, `ErrorsLast24h` 20, `SendFailureRatePercent` 20 with `MinSendsForRate` 10). Validated at startup. `docs/PLATFORM_ADMIN.md`, "Monitoring". |
| `Messaging:TenantSendRateLimitMaxPerMinute` | API | 10 x `TenantSendRateLimitPerMinute` (1200) | The most a company's own send limit (set by the platform administrator) may be. At least `TenantSendRateLimitPerMinute`, at most 1,000,000. |
| `Messaging:RecordTimeoutSeconds` | API | `30` | Limit of each statement and lock wait of the transaction that records a sent message; past it the answer is `500` `message_sent_not_recorded`. 1 to 300. |
| `Dialog360:SandboxBaseUrl`, `Dialog360:ProductionBaseUrl` | API | `https://waba-sandbox.360dialog.io`, `https://waba-v2.360dialog.io` | Where a channel of each environment sends. Absolute `https` URL (`http` only for loopback). |
| `Dialog360:TimeoutSeconds` | API | `15` | Time limit of a call to 360dialog. 1 to 120. |
| `Webhooks:MaxBodyBytes` | API | `1048576` | Largest accepted body of `POST /api/webhooks/360dialog/{channelKey}`; more is `413`. 1024 to 16777216. |
| `Webhooks:FailedAuthRateLimitPerMinute` | API | `60` | Failed webhook authentications per client IP and minute; beyond it the address gets `429` before being authenticated. Whole number >= 1. |
| `Webhooks:ChannelRateLimitPerMinute` | API | `6000` | Authenticated deliveries per channel and minute; beyond it `429`. Whole number >= 1. |
| `ForwardedHeaders:KnownProxies:N` | API | *(none: off)* | Addresses of the reverse proxies whose `X-Forwarded-For` is trusted (one hop). With neither this nor `KnownNetworks` set the header is ignored. |
| `ForwardedHeaders:KnownNetworks:N` | API | *(none)* | CIDR ranges (`10.0.0.0/8`) of trusted proxies. Invalid entries stop the API at startup. |
| `Webhooks:Processing:Enabled` | API | `true` | Runs the background worker that processes stored webhook events. `false`: events are stored and stay pending. |
| `Webhooks:Processing:PollIntervalMilliseconds` | API | `2000` | Pause of the worker when the queue is empty. 10 to 600000. |
| `Webhooks:Processing:BatchSize` | API | `20` | Events processed per cycle before the worker looks at the clock again. 1 to 1000. |
| `Webhooks:Processing:MaxAttempts` | API | `8` | Attempts after which an event is marked `Failed` (counted when the event is claimed). 1 to 100. |
| `Webhooks:Processing:RetryBaseDelaySeconds` | API | `30` | Delay before the first retry; it doubles each time (cap 6 h). 0 to 86400. |
| `Webhooks:Processing:ProcessingTimeoutSeconds` | API | `60` | `statement_timeout`, `idle_in_transaction_session_timeout` and total budget of processing one event; the lease is twice this plus 10 s. 1 to 3600. |
| `Webhooks:Processing:MaxMessagesPerDelivery` | API | `500` | A delivery with more messages is `Failed` at once, without retries. 1 to 100000. |
| `Webhooks:Processing:TenantBusyDelaySeconds` | API | `10` | Wait (jittered) of an event whose tenant another worker is processing; it does not use up an attempt. 1 to 3600. |
| `Webhooks:Processing:TenantLockWaitMilliseconds` | API | `2000` | How long a worker spins trying to get the tenant lock before deferring the event. 0 to 60000. |
| `Webhooks:Retention:Enabled` | API | `true` | Runs the purge of old webhook events (they hold customers' phone numbers and message text). |
| `Webhooks:Retention:RetentionDays` | API | `14` | Processed webhook events older than this are deleted. 1 to 3650. |
| `Webhooks:Retention:FailedRetentionDays` | API | `60` | Failed webhook events older than this are deleted (kept longer to investigate and requeue). 1 to 3650. |
| `Webhooks:Health:MaxPendingAgeMinutes` | API | `10` | `GET /health` reports Degraded when the oldest pending event has waited longer. 1 to 10080. |
| `Webhooks:Health:MaxFailedPerHour` | API | `5` | `GET /health` reports Degraded when more events than this became Failed in the last hour. Whole number >= 0. |
| `Conversations:AutoCloseEnabled` | API | `true` | Runs the job that closes conversations nobody has written in for a while. |
| `Conversations:AutoCloseAfterDays` | API | `7` | A conversation whose last message is older than this is closed (the customer's next message then opens a new one). 1 to 365. |
| `Conversations:AutoCloseIntervalMinutes` | API | `15` | How often the job runs (it also runs once at startup). 1 to 1440. |
| `Conversations:AutoCloseBatchSize` | API | `200` | Conversations closed per transaction. 1 to 5000. |
| `Metrics:TimeZone` | API, Web | `America/Bogota` | IANA time zone of the business: date ranges of the conversation list and the metrics (`docs/METRICS.md`) are local dates of this zone, and days and hours are grouped in it. Must be known to the machine, otherwise the API (or the Web, which reads the same key to know what "today" is for the dashboard's periods) will not start. |
| `Classification:Enabled` | API | `true` | Runs the background worker that classifies conversations (service, reason, objection, outcome). `false`: conversations stay flagged. See `docs/CLASSIFICATION.md`. |
| `Classification:Provider` | API | `Rules` | `Rules` (rule-based Spanish) or `Llm` (Claude Haiku 5.5 with the rules as fallback; Development only for now). Any other value stops the API at startup. See `docs/CLASSIFICATION.md`, "The LLM provider". |
| `Classification:Llm:Client` | API | `Anthropic` | With `Provider=Llm`: `Anthropic` (real API, needs `Anthropic:ApiKey`) or `Replay` (canned answers, no key, Development only). |
| `Anthropic:ApiKey` | API | *(none)* | Anthropic API key, required with `Provider=Llm` and `Client=Anthropic`. Environment (`Anthropic__ApiKey`) or Key Vault only; never logged. Docker: `ANTHROPIC_API_KEY` in `.env` with `docker-compose.llm-real.yml`. |
| `Classification:Llm:PrivacyApproved` | API | `false` | Must be `true` with `Provider=Llm`: records the privacy approval (`docs/decisiones.md`). |
| `Classification:Llm:DebounceSeconds` | API | `300` | Quiet period before the LLM reads a conversation (one call per burst of messages). 0 to 86400. |
| `Classification:Llm:IncludeSandbox` | API | `true` in Development | Sandbox conversations go through the LLM too (their log lines say `Sandbox=True`). |
| `Classification:Llm:AllowRealClientNonSandbox` | API | `false` | With the real client (`Anthropic`), only sandbox conversations are sent until this is `true` (only after the privacy review and the processor agreement). |
| `Classification:Llm:HashKey` | API | *(none)* | Optional secret (base64, 32+ bytes) of the stored conversation hash (HMAC-SHA256). Unset: plain SHA-256 (Development). |
| `Classification:Llm:BaseUrl` | API | `https://api.anthropic.com` | Endpoint of the real client, https only; `ANTHROPIC_BASE_URL` is never read. |
| `Classification:Schedule:DefaultNightlyHour` | API | `1` | Local hour (America/Bogota) the nightly AI window opens for companies without their own; each company's schedule (nightly, every N hours, near real time) is set by the platform administrator. 0 to 23. |
| `Classification:Schedule:*` (others) | API | see docs | `TimeZone`, `NightlyWindowHours` (5), `SpreadMinutes` (60), `MaxConversationsPerWindow` (2000): `docs/CLASSIFICATION.md`, "When the AI reads". |
| `Classification:Llm:MaxConcurrent` | API | `4` | LLM analyses in flight per API instance (1 to 16); `Classification:Workers` defaults to it. The connection pool must hold `MaxConcurrent x 2 + 1 + Workers + 20`. |
| `Classification:Llm:Batch:Enabled` | API | `true` | Nightly companies are analysed in Message Batches (half price, results within 24 h). `Batch:MaxRequests` (1000), `Batch:PollSeconds` (60), `Batch:DiscountFactor` (0.5). |
| `Classification:Llm:*` (others) | API | see docs | Model, effort, thinking, timeout (1 to 15 s, at most one retry, shorter than the retry delay), breaker, age range (needs `AgeRangeLegalRef`), pricing, preprocessing: `docs/CLASSIFICATION.md`. |
| `Classification:Quota:DefaultMonthlyConversations`, `TenantMonthlyUsdPerQuotaUnit`, `DeploymentMonthlyUsdCap`, `TimeZone`, `SandboxMonthlyUsdPerCompany` | API | `500`, `0.02`, `20`, `America/Bogota`, `2` | The AI quota of a company without its own, its USD ceiling per quota unit, the deployment's monthly USD cap (sandbox included), the zone of the month and the most a company's sandbox may spend a month. Read whatever the provider. Every company starts with the AI **off** until the platform administrator switches it on. `docs/CLASSIFICATION.md`, "Usage and quota". |
| `Classification:RulesPath` | API | *(embedded rules)* | Path of a JSON file with the classifier's dictionaries (another vertical or country). Validated at startup. |
| `Classification:DebounceSeconds` | API | `60` | A conversation is classified once its classification request (the arrival of its last message) is at least this old. 0 to 86400. |
| `Classification:PollIntervalMilliseconds` | API | `2000` | Pause of the classification worker when nothing is due. 10 to 600000. |
| `Classification:BatchSize` | API | `20` | Conversations classified per cycle. 1 to 1000. |
| `Classification:MaxFailures` | API | `5` | Consecutive failures after which a conversation is no longer tried, until a new message arrives. 1 to 100. |
| `Classification:RetryDelaySeconds` | API | `60` | Wait before a failed conversation is tried again. 0 to 86400. |
| `Classification:ProcessingTimeoutSeconds` | API | `30` | Time budget of one classification (also its `statement_timeout`). 1 to 3600. |
| `Metrics:FirstResponseSlaMinutes` | API | `30` | First-response SLA of the metrics and the unanswered alert. 1 to 1440. |
| `Metrics:ConversionMaturityDays` | API | `7` | A conversation enters the conversion rate once it started this many days ago (an undecided one idle that long counts against it). 1 to 365; at least `Conversations:AutoCloseAfterDays` while the closing job is on, otherwise the API does not start. |
| `Metrics:TopLossReasons` | API | `5` | Loss reasons listed by `/api/metrics/loss-reasons`. 1 to 20. |
| `Metrics:MinSampleSize` | API | `20` | Decided conversations needed on both sides of a rate comparison for an alert. 1 to 100000. |
| `Metrics:ConversionDropAlertPoints` | API | `10` | Points of conversion drop against the previous period that raise `CONVERSION_DROP`. 1 to 100. |
| `Metrics:BranchBelowAveragePoints` | API | `15` | Points below the tenant's conversion that raise `BRANCH_BELOW_AVERAGE`. 1 to 100. |
| `Metrics:RateLimitPerMinute` | API | `60` | Requests per minute and authenticated user for `/api/metrics/*`, `GET /api/conversations`, `/api/messages/*` and `GET /api/webhook-events` (one shared budget); the next one answers `429` with `Retry-After`. 1 to 100000. |
| `Metrics:QueryTimeoutSeconds` | API | `15` | Time limit of each SQL statement of the metrics; a slower one is cancelled and answers `503`. 1 to 300. |
| `ErrorReporting:Enabled` | Web | `true` | `false`: the Web still shows and logs the code of its errors, it does not send them to the API. `true`/`false` only. |
| `ErrorReporting:ApiKey` | Web | *(unset)* | The API's `ErrorLogging:ReportKey` (>= 32 characters), sent as `X-Error-Report-Key`. **Unset: the Web only logs its codes.** In compose both come from `ERROR_REPORT_KEY`. Set it as a secret, never in a committed file. |
| `ErrorReporting:TimeoutSeconds` | Web | `2` | How long the Web waits for the API to take a report (one attempt, no retries). 1 to 30. |
| `ErrorReporting:MaxPerFingerprintPerMinute` | Web | `20` | Reports sent per defect and minute; beyond it an error still gets a code and a log entry. Whole number >= 1. |
| `Support:ContactText` | Web | *(unset)* | Optional, one line of plain text (up to 300 characters, no control characters; longer or invalid stops the Web at startup) shown on the pending and suspended page as "Cómo contactar al equipo", for example `Escríbenos a soporte@empresa.co o al +57 300 000 0000`. Shown as text, never as markup. Compose: `SUPPORT_CONTACT_TEXT`. |
| `Api:BaseUrl` | Web | `https://localhost:7199/` | Absolute http(s) URL of the API. Required. |
| `Api:ClientAddressKey` | Web | *(unset)* | The API's `RateLimiting:WebClientAddressKey` (>= 32 characters, otherwise the Web will not start). With it the Web sends the browser's address on its login, registration and administrator login calls. A secret: set it from the environment (`Api__ClientAddressKey`). |
| `ForwardedHeaders:KnownProxies:N`, `ForwardedHeaders:KnownNetworks:N` | Web | *(none: off)* | Same shape as the API's: the TLS proxy in front of the Web. With them the Web trusts its `X-Forwarded-For` and `X-Forwarded-Proto` (one hop), so it sees the browser's address and https (HSTS). Outside Development the session cookies are always `Secure`, unless `Auth:AllowInsecureCookies` is `true`. |
| `Auth:AllowInsecureCookies` | Web | `false` | Local plain-HTTP stacks only (the compose file sets it): the session cookies follow the request's scheme instead of always being `Secure`. Never set it where the Web is reached over the network. |
| `Api:TimeoutSeconds` | Web | `10` | Timeout of each API call, 1 to 300. |
| `Templates:SyncEnabled`, `Templates:SyncIntervalMinutes` | API | `true`, `360` | The periodic sync of every channel's templates from 360dialog (15 to 10080 minutes; `docs/MESSAGING.md`, "Templates"). |
| `Media:Store` | API | `None` | Where WhatsApp media is kept: `None` (not downloaded, no attachments), `Local` (encrypted files, `Media:Local:RootPath` + `Media:Local:EncryptionKey`) or `Azure` (private Blob container, `Media:Azure:ServiceUri` with managed identity or `Media:Azure:ConnectionString`). `docs/MESSAGING.md`, "Media"; `docs/DOCKER.md`. |
| `Media:RetentionDays` | API | `90` | Platform default of how long stored media is kept (a company may get its own from the administrator). |
| `Webhooks:Processing:MaxHistoryMessagesPerDelivery` | API | `5000` | Bound of a shared-history delivery (coexistence; `docs/WEBHOOKS.md`, "History import"). |
| `Inbox:PollIntervalSeconds` | Web | `5` | How often `/bandeja` and an open conversation poll for changes (2 to 300). |
| `Inbox:PollRateLimitPerMinute` | API, Web | `60` | Requests per user and minute to each polled endpoint (inbox, conversation version, template lists; the Web's `/bandeja/lista`, `/version`, `/escribiendo`, `/leido`). |
| `Messaging:PresenceRateLimitPerMinute` | API | `30` | Read receipts and typing indicators per user and minute. |
| `Api:SendTimeoutSeconds` | Web | `60` | Timeout of sending a WhatsApp message, the one call that waits for the provider. Keep it above `Dialog360:TimeoutSeconds` plus `Messaging:RecordTimeoutSeconds` (`docs/MESSAGING.md`). 1 to 600. |

## API endpoints

Errors are `application/problem+json`; an unexpected `500` also carries
`errorId` and the `X-Error-Id` header (`docs/ERRORS.md`). `401` means a missing/invalid
token, `403` a missing permission, or a company that is not Active (`"code": "tenant_not_active"`, `docs/PLATFORM_ADMIN.md`). Owners satisfy every permission
policy in their own tenant.

| Method | Path | Auth / permission | Success | Errors |
|---|---|---|---|---|
| POST | `/api/auth/register-tenant` | anonymous | `201` token | `400` invalid input / weak password, `409` email already registered |
| POST | `/api/auth/login` | anonymous, rate limited | `200` token | `400` invalid input, `401` invalid credentials, `429` too many attempts (`Retry-After`) |
| GET | `/api/tenant` | any signed-in user, in every status | `200` name, status (`Pending`/`Active`/`Suspended`), `maxActiveLines`, `activeLines`, `registeredLines` | `401` |
| POST | `/api/admin/auth/login` | anonymous, rate limited | `200` platform administrator token (60 min, own audience) | `400`, `401`, `429` |
| GET | `/api/admin/tenants`, `/api/admin/tenants/{id}`, `/api/admin/audit` | platform administrator only | `200` companies (filter by status and name), one company with its lines and recent audit, the audit trail | `400`, `401`, `403`, `404` |
| PUT | `/api/admin/tenants/{id}/status`, `/line-quota` | platform administrator only | `200` the company | `400`, `401`, `404`, `409` invalid transition / quota below the active lines |
| PUT | `/api/admin/tenants/{id}/ai-enabled`, `/ai-quota`, `/send-rate-limit` | platform administrator only | `200` the company | `400`, `401`, `404` |
| GET | `/api/admin/monitoring`, `/api/admin/tenants/{id}/monitoring` | platform administrator only | `200` counts only (no content) | `401`, `404` |
| GET, POST | `/api/admin/licenses`, `/{id}`, `/{id}/assign`, `/{id}/release`, `/{id}/retire` | platform administrator only | `200`/`201` the licence (number masked) | `400`, `401`, `404`, `409` `license_duplicate` / `license_not_available` / `license_not_assigned` / `license_assigned` / `concurrent_change` |
| PUT | `/api/admin/tenants/{id}/sandbox-mode` | platform administrator only | `200` the company; `{enabled, reason}` switches the internal sandbox mode, reason required (`docs/SANDBOX.md`) | `400`, `401`, `404` |
| POST | `/api/admin/tenants/{id}/channels/{channelId}/deactivate` | platform administrator only | `200` the line, off | `401`, `404` |
| GET | `/api/users/me` | any authenticated user, in every status | `200` profile (id, tenant, owner flag, permissions) | `401`, `404` |
| GET | `/api/users` | `UsersView` | `200` users of the caller's tenant | `401`, `403` |
| POST | `/api/users` | `UsersManage` | `201` created user | `400`, `401`, `403`, `409` email already registered |
| POST | `/api/users/{userId}/permissions` | `UsersManage` | `204` (idempotent) | `400`, `401`, `403`, `404` unknown or other-tenant user |
| DELETE | `/api/users/{userId}/permissions/{permission}` | `UsersManage` | `204` (idempotent) | `400` undefined permission, `401`, `403`, `404` unknown or other-tenant user |
| GET | `/api/branches`, `/api/branches/{id}` | `OrganizationView` | `200` branches of the tenant / one branch | `401`, `403`, `404` unknown or other-tenant branch |
| POST | `/api/branches` | `OrganizationManage` | `201` branch + `Location` | `400`, `401`, `403`, `409` name already in the tenant (any letter case) |
| GET | `/api/advisors`, `/api/advisors/{id}` | `OrganizationView` | `200` advisors / one advisor | `401`, `403`, `404` |
| POST | `/api/advisors` | `OrganizationManage` | `201` advisor + `Location` | `400` (also unknown branch or user), `401`, `403` |
| GET | `/api/channels`, `/api/channels/{id}` | `OrganizationView` | `200` WhatsApp channels; key and webhook path only with `OrganizationManage`, never the secret | `401`, `403`, `404` |
| POST | `/api/channels/{id}/deactivate`, `/activate` | `OrganizationManage` | `200` channel (webhook answers 401 while inactive); `activate` also needs an Active company, a free slot of the line quota and, with `Licensing:RequireAssignedLicense`, a licence assigned for that number | `401`, `403`, `404`, `409` quota full / `license_required` (`activate`) |
| POST | `/api/channels/{id}/rotate-secret` | `OrganizationManage` | `200` channel + the NEW `webhookSecret` (once); the old one stops at once | `401`, `403`, `404` |
| PUT, DELETE | `/api/channels/{id}/provider-credentials` | `OrganizationManage` | `200` channel; `PUT` stores the 360dialog API key (encrypted, **never returned**) and the environment (`Sandbox`, `Production`), `DELETE` forgets the key (`docs/MESSAGING.md`) | `400`, `401`, `403`, `404`, `503` no master key |
| POST | `/api/channels` | `OrganizationManage` | `201` channel, **inactive**, + `webhookSecret` (shown only once) | `400` (also unknown branch), `401`, `403` |
| GET | `/api/conversations` | `ConversationsView` | `200` page of conversations, newest first (filters `branchId`, `advisorId`, `unassigned`, `stage`, `source`, `status`, `from`, `to`, `unanswered` (open, no reply yet), `closedUnanswered` (closed, never replied); page size 1 to 100); no message text | `400`, `401`, `403` |
| GET | `/api/messages/recent` | `ConversationsView` | `200` page of the newest messages (filters `channelId`, `direction`, `since`, `afterId` for "newer than the last one I saw"; page size 1 to 100, default 50) with line, branch, customer name and masked number (`…1234`), arrival time and a Spanish type label; same rate limit as the metrics | `400`, `401`, `403`, `404` unknown or other-tenant `afterId` |
| GET | `/api/messages/summary` | `ConversationsView` | `200` messages today (`Metrics:TimeZone`), last inbound/outbound, last 24 hours and, per line, the last webhook delivery that arrived | `401`, `403` |
| GET | `/api/webhook-events` | `ConversationsView` | `200` page of webhook deliveries, newest first (filters `channelId`, `status`): counts, outcome in Spanish and the sanitized last error; never the raw body | `400`, `401`, `403` |
| GET | `/api/conversations/{id}` | `ConversationsView` | `200` conversation + opportunity (stage, outcome source, service, reason, objection, loss reason, classifier confidence and rule codes, `stageChangedBy`) + `advisorAssignedBy`/`advisorAssignedAt` (user ids only; null when the system did it) + `channel` (`isActive`, `hasProviderApiKey`, `providerEnvironment`: whether a message can leave through its number, nothing else about it) + messages (text included) | `401`, `403`, `404` unknown or other-tenant conversation |
| PUT | `/api/conversations/{id}/advisor` | `ConversationsManage` | `200` conversation (`{"advisorId": null}` unassigns); records who did it (`advisorAssignedBy`, `advisorAssignedAt`) | `400` unknown/other-tenant/inactive advisor or one from another branch, `401`, `403`, `404` |
| PUT | `/api/conversations/{id}/opportunity` | `ConversationsManage` | `200` opportunity; a manual `Won`, `Lost` (needs `lossReason`) or `InFollowUp`, which the classifier never overwrites; records who decided (`stageChangedBy`) | `400`, `401`, `403`, `404` |
| GET | `/api/inbox` | `ConversationsView` | `200` the open conversations by priority (awaiting reply first) with window badges, `ETag`/`304`; `?since=` only what changed (`docs/MESSAGING.md`, "Inbox") | `400`, `401`, `403` |
| POST | `/api/conversations/{id}/media-messages` | `ConversationsManage` | `201` the stored Outbound image or document; multipart `file` and `caption`, checked, stored, uploaded to 360dialog and sent by id (`docs/MESSAGING.md`, "Sending media") | `400`, `401`, `403`, `404`, `409` as a text send, `413` `media_too_large`, `415` `media_type_not_allowed`, `429`, `503` `media_storage_unavailable` / outcome unknown |
| GET | `/api/conversations/{id}/messages/{messageId}/media` | `ConversationsView` | `200`/`206` the stored file of the message, streamed (`nosniff`, `private`, documents as attachment) | `401`, `403`, `404` |
| PUT | `/api/channels/{id}/history-import` | owner only | `200` channel; turns the history import on (`legalBasisConfirmed` required) or off (`docs/MESSAGING.md`, "History import") | `400`, `401`, `403`, `404` |
| PUT | `/api/admin/tenants/{id}/media-retention` | platform admin | `200` company; its own media retention in days (`null` = default) with a reason, audited | `400`, `401`, `404` |
| POST | `/api/conversations/{id}/template-messages` | `ConversationsManage` | `201` the stored template message; an approved template of the channel with its values (`docs/MESSAGING.md`, "Templates") | `400`, `401`, `403`, `404`, `409` `template_unavailable` and the codes of a text send, `422`, `429`, `500`, `503` |
| GET, POST | `/api/channels/{id}/templates`, `/api/channels/{id}/templates/sync` | `OrganizationView`, `OrganizationManage` | The channel's synced templates; the sync reads them from 360dialog with the channel's key | `401`, `403`, `404`, `409`, `429`, `503` |
| POST | `/api/conversations/{id}/read`, `/api/conversations/{id}/typing` | `ConversationsManage` | `200` an `outcome`: read receipt / typing indicator when the company has them on (`GET`/`PUT /api/tenant/messaging-settings`, off by default) | `401`, `403`, `404` |
| POST | `/api/conversations/{id}/messages` | `ConversationsManage` | `201` the stored Outbound message; a person sends a plain text (1 to 4096 characters) to the customer through 360dialog. Manual, not a bot (`docs/MESSAGING.md`) | `400`, `401`, `403`, `404`, `409` closed / outside the 24-hour window (`customer_service_window_closed`) / inactive channel / no or invalid key / sandbox and real data do not mix (`sandbox_conversation`, `sandbox_mode_active`, `sandbox_data_deleted`), `422` recipient not allowed or rejected, `429`, `500` sent but not recorded, `503` outcome unknown: verify before resending |
| POST | `/api/sandbox/conversations`, `/api/sandbox/conversations/{id}/customer-messages` | `ConversationsManage`; only while the company is in sandbox mode; rate limited like sending | `202` a simulated customer's message is in the ingestion queue (`docs/SANDBOX.md`) | `400`, `401`, `403`, `404`, `409` `sandbox_mode_off` / `not_sandbox_conversation` / `conversation_closed` / `channel_inactive`, `429` |
| DELETE | `/api/sandbox/data` | `OrganizationManage` | `200` how many sandbox conversations, messages, contacts and deliveries were deleted; nothing real is touched | `401`, `403` |
| GET | `/api/metrics/summary`, `/conversion`, `/first-response`, `/loss-reasons`, `/volume`, `/alerts`, `/closing-point` | `MetricsView` | `200` the numbers of `docs/METRICS.md` for `from`/`to` (local dates between 2015-01-01 and today + 366 days, `to` exclusive, at most 366 days, default the last 30) and the filters `branchId`, `advisorId`, `unassigned`, `source` | `400`, `401`, `403`, `429` (per-user limit), `503` (a query ran out of time) |
| POST | `/api/webhooks/360dialog/{channelKey}` | anonymous; the channel's secret in the header `X-Webhook-Secret` or as the password of `Authorization: Basic` (never in the URL); rate limited (`docs/WEBHOOKS.md`) | `200` (also for a body already received) | `400` not a JSON object, `401` unknown/inactive channel, wrong secret or malformed `Authorization` (same answer), `413`, `429` |
| GET | `/health` | anonymous | `200` `Healthy` / `Degraded`, `503` `Unhealthy` (webhook queue; status word only) | |
| POST | `/api/diagnostics/errors` | header `X-Error-Report-Key`, rate limited; off without `ErrorLogging:ReportKey` | `201` `{code,persisted}` | `400`, `401`, `404` (off), `413` over 64 KB, `429` (`Retry-After`) |

The Web exposes `/`, `/login`, `/register`, `/cuenta-pendiente`, `/users`, `/panel`, `/conversaciones`,
`/conversaciones/{id}`, `/conversaciones/simular` (sandbox mode), `/mensajes` and `/mensajes/eventos` (the messages the service stored and the webhook deliveries it received), `/organizacion` (and `/organizacion/canales/{id}/{activar|desactivar|rotar-secreto}`, `/organizacion/sandbox/eliminar-datos`), `POST /logout` and the form endpoints
`POST /users/permissions/grant` and `POST /users/permissions/revoke`. The platform administrator has its own pages: `/admin/login`, `/admin`,
`/admin/empresas/{id}` (with `/estado/{accion}`, `/sandbox/{activar|desactivar}` and `/lineas/{id}/desactivar`), `/admin/auditoria` and `POST /admin/logout`, with a session of its own
(`docs/PLATFORM_ADMIN.md`).
Details and the full error contract: `docs/USERS_TENANTS_PERMISSIONS.md`.

## Testing

```bash
dotnet test tests/Conversia.Domain.UnitTests
dotnet test tests/Conversia.Application.UnitTests
dotnet test tests/Conversia.Infrastructure.UnitTests
dotnet test tests/Conversia.WebhookSimulator.UnitTests
dotnet test tests/Conversia.IntegrationTests
dotnet test tests/Conversia.Web.IntegrationTests
```

The four unit-test projects need nothing else. The two integration
projects require a running Docker daemon: they start their own
disposable PostgreSQL container via Testcontainers (`postgres:17-alpine`,
pulled on first use) and destroy it when the run ends — they never touch
a local or shared database, and no other container is affected. The
same six projects run in CI (`.github/workflows/tests.yml`), followed by the
Docker smoke test.

## Documentation

- `docs/PLATFORM_ADMIN.md` — the platform administrator: company approval, per-company limits (lines, AI, sends), the 360dialog licence inventory, monitoring without private content, admin API and Web area, sessions, bootstrap, security model, runbook.
- `docs/WEBHOOKS.md` — the 360dialog webhook: endpoint, mapping, retries, closing of conversations.
- `docs/MESSAGING.md` — sending a message by hand through 360dialog: endpoints, per-channel encrypted keys, errors, sandbox limits; media (storage, download job, serving, attachments, retention), coexistence and the history import.
- `docs/SANDBOX.md` — the internal sandbox mode: how it is switched, what is simulated and what is real, the data rules, and how it differs from the 360dialog sandbox and the webhook simulator.
- `docs/REPORTS.md` — the automatic manager reports: definitions, schedule, data pack, grounding of the model's text, template fallback, email (SMTP over TLS, one-click unsubscribe) and WhatsApp delivery, privacy, costs, configuration and runbook.
- `docs/METRICS.md` — the exact definition of every dashboard metric, the alerts and their settings.
- `docs/CLASSIFICATION.md` — the rule-based classifier and how to plug in another one.
- `docs/DOCKER.md` — the three images (api, migrator, web): build, variables, health checks, troubleshooting.
- `docs/decisiones.md` — project decision log (in Spanish).
- `docs/ARCHITECTURE.md` — layers, dependency rules, per-project
  conventions.
- `docs/WORKFLOW.md` — the mandatory TDD + isolated three-agent review
  process used to build every feature in this codebase.
- `docs/USERS_TENANTS_PERMISSIONS.md` — the concrete data model and
  auth flow already implemented (3 tables: `Tenants`, `Users`,
  `UserPermissions`) and the permission catalog.
- `docs/ERRORS.md` — the error registry: codes, what is stored and what is
  not, sanitization, storm control, the report endpoint, retention, SQL to
  investigate an error.
- `docs/PRUEBAS_SANDBOX.md` — test-phase guide (Spanish): run the stack, register the company and the line, connect the 360dialog sandbox through a tunnel, check the messages in the UI, problems table and acceptance checklist.
- `docs/SIMULATOR.md` — the webhook simulator: fill a local stack with believable
  conversations (setup, populate, play), the safety rules, and how to point the
  360dialog sandbox at your machine (documentation only).
- `docs/EXTENDING.md` — add a feature the way Branches are built, layer by
  layer, with the pitfalls hit so far.

## Status

Test version, pilot in progress. Product scope, open questions (how messages sent from the
advisors' phones are captured, dashboard technology, classification engine, final name)
and working conventions are in [`CLAUDE.md`](CLAUDE.md).
