# Users, Tenants & Permissions — foundational data model

This is the concrete spec of the foundation Conversia is built on. It is intentionally minimal: **three
tables**, enough to register a tenant, log a user in, and gate an
endpoint behind a permission. Everything client-specific gets built on
top of this, not instead of it.

## Why three tables

The requirement is "users, permissions and tenant" — three concepts,
three tables. No `Roles` table: permissions are assigned directly to a
user. This avoids the RBAC layer (and the extra table it would need)
until a real client requirement demands role-grouping — at which point
it's a deliberate addition documented in an ADR, not a default.

## Tables

All three inherit `BaseEntity` (`Id: Guid`, `CreatedAt`, `CreatedBy`,
`UpdatedAt`, `UpdatedBy`).

### `Tenants`

| Column | Type | Notes |
|---|---|---|
| Id | Guid | PK (from `BaseEntity`) |
| Name | string, required, max 200 | Display name of the tenant (the company) |
| Status | `Pending` / `Active` / `Suspended`, stored by name | A company registers `Pending`; only a platform administrator makes it `Active` or `Suspended` (`docs/PLATFORM_ADMIN.md`) |
| MaxActiveLines | int, 0 to 1000 (database check) | How many WhatsApp lines may be active at once; 0 at registration |
| StatusChangedAt / StatusChangedBy / StatusReason | nullable | When, which platform administrator (id) and why (up to 500 characters) |

### `Users`

| Column | Type | Notes |
|---|---|---|
| Id | Guid | PK (from `BaseEntity`) |
| TenantId | Guid | FK -> `Tenants.Id`, required, `Restrict` on delete |
| Email | string, required, max 256 | **Globally unique** (unique index) — see "Login and tenant resolution" below |
| PasswordHash | string, required | Produced by `Microsoft.AspNetCore.Identity.PasswordHasher<User>` — never store or log a plaintext password |
| IsOwner | bool, required, default false | True for the user created during tenant registration. An owner bypasses permission checks *within their own tenant* — see Authorization below |

### `UserPermissions`

| Column | Type | Notes |
|---|---|---|
| Id | Guid | PK (from `BaseEntity`) |
| UserId | Guid | FK -> `Users.Id`, required, `Cascade` on delete |
| Permission | int | Stores a value from the `Permission` enum (`Domain/Enums/Permission.cs`) |

Unique index on `(UserId, Permission)` — a user cannot hold the same
permission twice.

The permission **catalog** is the `Permission` enum in code, not a
table — adding a new permission is adding an enum value, not a
migration to a lookup table.

```csharp
public enum Permission
{
    UsersView = 1,
    UsersManage = 2,
    // 3 and 4 were ProductsView and ProductsManage (retired: never reuse them).
    OrganizationView = 5,
    OrganizationManage = 6,
    ConversationsView = 7,
    ConversationsManage = 8,
    MetricsView = 9,
    ContactsSuppress = 10,
    BillingManage = 11,
    ReportsManage = 12,
    AssistantManage = 13,
}
```

| Permission | Value | Gates |
|---|---|---|
| `UsersView` | 1 | `GET /api/users` |
| `UsersManage` | 2 | creating users, granting and revoking permissions |
| `OrganizationView` | 5 | `GET` on `/api/branches`, `/api/advisors` and `/api/channels` |
| `OrganizationManage` | 6 | `POST` on `/api/branches`, `/api/advisors` and `/api/channels`, and `POST /api/channels/{id}/activate`, `/deactivate` and `/rotate-secret`, and `PUT`/`DELETE /api/channels/{id}/provider-credentials` (the provider API key of a channel, write-only, `docs/MESSAGING.md`); also shows the channel key and webhook path in `GET /api/channels` |
| `ConversationsView` | 7 | `GET /api/conversations`, `GET /api/conversations/{id}` (the detail includes message text), `GET /api/messages/recent`, `GET /api/messages/summary` and `GET /api/webhook-events` |
| `ConversationsManage` | 8 | `PUT /api/conversations/{id}/advisor`, `PUT /api/conversations/{id}/opportunity` and `POST /api/conversations/{id}/messages` (a person sends a WhatsApp message to the customer, `docs/MESSAGING.md`) |
| `MetricsView` | 9 | every `GET /api/metrics/*` endpoint (docs/METRICS.md) |
| `BillingManage` | 11 | `/api/billing/*`: the company's subscription, payment method, charges, payment links and cancellation (docs/BILLING.md). Money-sensitive: grant it only to whoever pays. |
| `ReportsManage` | 12 | `/api/reports/definitions*` and `/api/reports/options`: create, change, preview and delete the company's automatic manager reports (docs/REPORTS.md). Reading the history needs `MetricsView`; a person always reads the reports they receive. |
| `AssistantManage` | 13 | `/api/assistant/*`: the AI sales assistant's settings, lines and knowledge base, and switching it off (docs/ASSISTANT.md). Switching it **on** is the owner's alone (`403` for anyone else). Taking a conversation over or handing it back needs `ConversationsManage`. |
| `ContactsSuppress` | 10 | `POST /api/contacts/{id}/suppression` (deletes a customer's data on their request, see [Contact suppression](#contact-suppression)) |

(`Organization*` gate the Conversia branches, advisors and WhatsApp channels; `Conversations*` the conversations captured from them.
Client projects add their own values as they add features: the next free number, never a retired one.)

**Retired numbers.** `UserPermissions.Permission` stores the number, so a number that
was granted once can exist in a database forever. `3` (`ProductsView`) and `4`
(`ProductsManage`) belonged to the retired Products reference feature, removed on
2026-10-19; the `RemoveProducts` migration deletes the grants that carried them. Do not
reuse `3` or `4` for a new permission, and never renumber the others
(`PermissionCatalogTests` pins every value).

## Platform administrators and the company status

Outside every company there is the **platform administrator** (table `PlatformAdmins`, no `TenantId`), with its own login
(`POST /api/admin/auth/login`), its own token (audience `<Jwt:Audience>.platform-admin`, key derived from `Jwt:SigningKey`, claim `role=platform_admin`,
no `tenant_id`) and its own policy `PlatformAdmin`. See `docs/PLATFORM_ADMIN.md`. The two token kinds are rejected on each other's endpoints.

A company that is not `Active` (Pending, Paused, Suspended or Cancelled, `docs/PLATFORM_ADMIN.md`, "Lifecycle of a company") cannot operate:
on every endpoint that needs a signed-in company user the API answers `403` with `"code": "tenant_not_active"`, `tenantStatus` and, for a
suspension, `suspensionCause` (`Manual` or `Billing`) ("Tu empresa está pendiente de activación." / "Tu empresa está en pausa." / "Tu empresa
está suspendida." / "Tu empresa está suspendida por un pago pendiente." / "El servicio de tu empresa fue cancelado."), before permissions are evaluated.
Exempt: login and registration, `GET /api/tenant` (name, status, quota and line usage) and `GET /api/users/me`. The status is read per request,
so a suspension applies at once to tokens already issued.

## Contact suppression

A customer can ask a company to delete their data (Ley 1581 de 2012, habeas data: the right of suppression). A company user with
`ContactsSuppress` (or the owner) does it from the conversation (`/conversaciones/{id}` > "Suprimir datos del cliente", a confirmation page with
an explicit checkbox) or with `POST /api/contacts/{id}/suppression`. A contact of another company is the same `404` as a missing one.

**What goes.** First, in **one short transaction** under the company's ingestion lock (so no delivery is being turned into this contact's
messages meanwhile) and the contact row: every conversation of the contact in the company (not only the one it was asked from), their
messages and opportunities, the AI distinct-conversation rows of those conversations (`AiUsageConversations`, design D24), the contact, and
the mark below is written. Then, **without** the ingestion lock, the finished raw deliveries that carry the number (`Processed` and `Failed`:
`WebhookEvents.RawPayload` holds its messages too; matched as a whole JSON string value) are deleted in batches of 500 rows, each batch its
own short transaction: a company with years of deliveries never holds up its ingestion during the scan. The answer gives the counts.

**What remains, and for how long.**

| Left | Until |
|---|---|
| A delivery still `Pending` that carries the number | It is processed: the worker drops this number's old messages and **deletes the delivery right after processing it**, in the same transaction. A company that does not receive (suspended by the team, pending) keeps it until it receives again or its data is deleted. |
| A delivery that carries the number only in a delivery receipt (`statuses`), processed after the scan | The webhook retention purge: 14 days (`Webhooks:Retention:RetentionDays`). |
| The mark | The company's own data deletion. |

**Deleting a whole delivery** also deletes the raw diagnostic copy of the other customers it carried: their messages stay (they are stored as
messages), only the raw payload that `/mensajes/eventos` shows goes. Accepted: one delivery rarely carries two customers.

**Deleted, not anonymised.** The choice is to delete: an anonymised conversation shell (branch, advisor, times, outcome) of a small business
can still point at one person, and a contact row cannot be kept without a number. The cost is accepted and documented: the metrics of past
periods stop counting that customer's conversations (one customer barely moves them). What stays is aggregate only: the monthly AI totals
(`AiUsageMonths`: counts, tokens, USD) and the send counters (`MessageSendOutcomes`: counts per day and outcome), which hold no conversation or
contact.

**Never recreated from old messages.** The suppression leaves a mark (`ContactSuppressions`): an **HMAC-SHA256** of the company id and the
number with the deployment's privacy key (`Privacy:HashKey`), the id of that key and the moment of the suppression. Without the key the mark
cannot be confirmed by trying every phone number; it is kept only to honour the request, inside the company's data, and deleted with the
company. Ingestion drops any message of that number **sent up to and including that moment** (`SentAt <= SuppressedAt`): a delivery still
queued when the contact was suppressed, or the provider re-sending an old one. A message the customer **sends after** the suppression opens a
**new contact**, with nothing of the old one. Suppressing the same number again moves the mark forward.

**Clock skew.** `SuppressedAt` is the API's clock; a message's `SentAt` is the provider's timestamp (whole seconds). If the two clocks differ
by *d* seconds, a message sent within *d* of the suppression can fall on the other side: a message sent just before it, timestamped by a
provider clock that is ahead, opens a new contact (it would have been deleted a moment earlier anyway); one sent just after, timestamped by a
clock that is behind, is dropped. With synchronised clocks the window is the provider's one-second resolution.

**A suppression and a delivery at once** serialize on the company's ingestion lock: either the delivery is stored first and the suppression
deletes it, or the suppression commits first and the delivery's old messages are dropped. Never both survive (`ContactSuppressionTests`).

**The privacy key** (`Privacy:HashKey`, base64 of at least 32 random bytes; `Privacy:HashKeyId`, default `1`). Its own secret, not
`Classification:Llm:HashKey` (optional, for the LLM snapshot hash) nor `Messaging:CredentialEncryptionKey` (optional, and an encryption key):
this one is **required outside Development** (the API does not start without it, naming the key). In Development, when unset, a fixed key that
is not a secret is used and a warning is logged at startup. **Rotation:** set the new key and a new `Privacy:HashKeyId`, and move the old key to
`Privacy:RetiredHashKeys:<old id>`: new marks use the new key, and lookups accept a mark made with any retired key, so every suppression keeps
working. Dropping a retired key forgets the marks made with it (their numbers could then come back from old deliveries); a mark is never
re-keyed in place.

**Trail.** There is no tenant-side audit table: the trail is the API log line (Information, event 4201 `ContactSuppressed`) with the
contact id, the company id, the user id and the counts, never the number, the name or a message.

## Login and tenant resolution

`Email` is unique **globally**, not per-tenant. This is a deliberate
simplification: a login only needs `email +
password`, no separate "which company" step. `TenantId` is resolved
from the authenticated user's own record, not supplied by the client.

If a client project needs the same email to exist in more than one
tenant (a consultant working across companies, for example), that is
a breaking change to this table's unique index and to the login flow,
and must be an explicit, documented decision — not an assumption made
silently while extending the project.

## Auth flow

Two anonymous endpoints, both in `Conversia.API`, `Controllers/AuthController.cs`:

- `POST /api/auth/register-tenant` — creates a new `Tenant` and its
  first `User` in one transaction. That user is created with
  `IsOwner = true`. Request: `{ tenantName, email, password }`.
  Response: `201` with the issued JWT (the owner is logged in
  immediately — no separate login round-trip after registering).
  The password must follow the password policy below. Rate limited per
  client address (see "Login rate limiting"). An email that is already
  taken answers `409` with a message that does not say the email exists
  ("No se pudo completar el registro con esos datos. Si ya tienes una
  cuenta, inicia sesión."); the password is hashed before the email is
  looked up so the timing does not tell either. The status itself still
  tells a taken email from a free one: hiding that needs an
  email-verification step, a product decision not taken yet.
- `POST /api/auth/login` — `{ email, password }` -> validates the
  hash with `PasswordHasher<User>.VerifyHashedPassword`, issues a JWT
  on success (`200`, same `AuthResponse` as registration: `token`,
  `userId`, `tenantId`, `isOwner`; the token is valid for 8 hours). Wrong email or wrong password both return the same
  `401` with a generic message — never reveal which one was wrong. An
  unknown email is verified against a decoy hash (`AdminLoginDecoy`,
  built at startup), so it takes as long as a wrong password.

Password policy (`register-tenant` only, enforced by
`[StrongPassword]` on `RegisterTenantRequest`): 12–128 characters with
at least one uppercase letter, one lowercase letter and one digit
(Unicode-aware `char.IsUpper` / `char.IsLower` / `char.IsDigit`).
Login deliberately applies no complexity rules, so accounts created
before the policy can still sign in. Validation messages never echo
the submitted password.

Startup validation: the API refuses to boot (`InvalidOperationException`
naming `Jwt:SigningKey`, never its value) when `Jwt:SigningKey` is
missing/blank, shorter than 32 bytes (UTF-8), or still the placeholder
from `appsettings.json` (also when padded with leading/trailing
whitespace). See `JwtSigningKeyValidator` in `API/Configuration`; the validated
settings are bound once into `JwtOptions` (Infrastructure) and shared by
the JWT bearer setup and `JwtTokenService`.
Supply the key via `dotnet user-secrets` or the `Jwt__SigningKey`
environment variable.

## Login rate limiting

`POST /api/auth/login` is protected against brute force by
ASP.NET Core's built-in rate limiter: a fixed window per client IP
(`HttpContext.Connection.RemoteIpAddress`), no queueing. Every login
request counts, successful or not, even with a malformed body: the
limiter runs before model binding and authentication, so a throttled
request never reaches the login logic or the database. Different IPs
have independent budgets; `/api/users/*` is not limited.
`POST /api/auth/register-tenant` has the same limit
(`RateLimiting:Login`) with a budget of its own per client IP
(`RegistrationRateLimitingExtensions`), so registrations never spend
login budget and the other way round. A request with no resolvable remote address shares a single
"unknown client" budget instead of bypassing the limit.

**Per account.** The per-address limit cannot stop a guesser who
changes address, so each account also has a brake
(`ITenantLoginThrottle`, the same `LoginThrottle` rules as the platform
administrator's, with a state of its own). It has two levels, keyed by
the client's real address, so a stranger who knows an email cannot keep
its owner out: after 5 failed logins on one email **from one address**
that address waits for that account, while the owner still signs in
from elsewhere; after 20 failed logins on the email **from any
addresses** the whole account waits. Failures are counted while they
keep coming and forgotten after 15 minutes without one; a locked
address or account waits 30 s, doubling per further failure up to 15
minutes, and is answered `429` with `Retry-After` before the account is
looked up, even with the right password. Memory is bounded (10,000
keys) and a locked key is never evicted to make room for new ones. It is
keyed by the normalized email whether or not a user has it, so it does
not tell which emails exist. A successful login clears the count. In
memory: per API instance, gone on restart.

**Sign-ins through the Web.** The Web calls the API from its own
server, so without help every sign-in through the Web would share the
Web's address and one budget. With the shared key configured on both
sides (`RateLimiting:WebClientAddressKey` on the API,
`Api:ClientAddressKey` on the Web, the same secret of at least 32
characters) the Web adds the browser's address
(`X-Conversia-Client-Address`) and the key (`X-Conversia-Web-Key`) to
its login, registration and administrator-login calls, and only to
those. The API checks the key in constant time (both sides hashed) and
only then takes that address as the client's, after the forwarded
headers and before the rate limiters. No key configured, a wrong key or
an unparsable address: the headers are ignored. Both headers are removed
from every request; the key is never logged.

Once an IP has used its budget, further logins in the window get `429`
as `application/problem+json` with a whole-second `Retry-After` (>= 1,
at most one window). After the window elapses the client can log in again.

```json
"RateLimiting": { "Login": { "PermitLimit": 10, "WindowSeconds": 60 } }
```

Shipped defaults are 10 requests per 60 s, also used when the section
or a single key is absent. A value that is not a whole number >= 1
makes the API refuse to boot with an `InvalidOperationException` naming
`RateLimiting:Login:PermitLimit` / `RateLimiting:Login:WindowSeconds`
(`LoginRateLimitOptionsValidator` in `API/Configuration`; the policy is
registered by `AddLoginRateLimiting` in `API/RateLimiting`). The limiter
is in-memory: counters are per API instance and add no database
round-trips.

Deployment note: behind a reverse proxy or load balancer,
`RemoteIpAddress` is the proxy's address unless forwarded headers are
configured, which would put every client in one shared budget. Configure
the ASP.NET Core Forwarded Headers middleware (`UseForwardedHeaders`
with `ForwardedHeaders.XForwardedFor` and `KnownProxies`/`KnownNetworks`
limited to your proxies) so the real client IP is resolved before the
rate limiter runs. The API already ships it, off by default: set
`ForwardedHeaders:KnownProxies:N` and/or `ForwardedHeaders:KnownNetworks:N`
(`docs/WEBHOOKS.md`, "Rate limits and proxies").

## User endpoints

All live in `Controllers/UsersController.cs` (`/api/users`, class-level
`[Authorize]`, so a missing/invalid token is `401`). Owners bypass the
permission policies within their own tenant. Authorization runs before
the target is resolved, so a caller without the required permission gets
`403` regardless of whether a target exists.

- `GET /api/users/me` — any authenticated user. `200` with
  `UserProfileResponse` (`userId`, `tenantId`, `isOwner`, `permissions`).
- `GET /api/users` — requires `UsersView`. `200` with the caller's
  tenant's users as `UserSummaryResponse` (`userId`, `email`, `isOwner`).
- `POST /api/users` — requires `UsersManage`. Creates a user in the
  **caller's own tenant**.
  Body `{ email, password }`; the tenant always comes from the JWT
  `tenant_id` claim, and any `tenantId`/`isOwner` in the body is
  ignored. The new user has `IsOwner = false` and no permissions
  (assign them afterwards). Email rules are `[Required]`,
  `[EmailAddress]`, `[MaxLength(256)]`; the password follows the same
  `[StrongPassword]` policy as registration. Response: `201` with a
  `UserSummaryResponse`. The email is
  globally unique, so a duplicate from any tenant is a `409`. Under
  concurrent requests for one email the unique index decides: exactly
  one `201`, the rest `409`. `CreatedBy` is stamped centrally from the
  caller's `sub`.
- `POST /api/users/{userId}/permissions` — requires `UsersManage`.
  Body `{ permission }` (a `Permission` value). Grants one permission to
  a user of the caller's tenant, within "Who may grant what" below: `204`. Granting a permission the target
  already holds is an idempotent `204` (the unique index decides under
  concurrency). A target that does not exist or is in another tenant is
  `404`; an undefined permission is `400`.
- `DELETE /api/users/{userId}/permissions/{permission}` — requires
  `UsersManage`. Revokes one
  permission (within "Who may grant what" below), effective on the target's next request. `{permission}`
  is a `Permission` name (case-insensitive) or its number. The
  target lookup is tenant-scoped, then a single set-based `DELETE`
  removes the row. Revoking a permission the target does not hold is
  an idempotent `204`. A target that does not exist and one in another
  tenant both return the same `404`. A non-GUID `userId` is a `404`
  (`:guid` route constraint). A value that is not a single catalog permission
  (`0`, `999`, `-1`, `NotAPermission`, and any comma list such as
  `UsersView,UsersManage` or `1,2`, which is never combined as flags) is
  a `400`.

### Who may grant what

User decision (verbatim): "para el tema de los permisos ten en cuenta que los administradores del sistema en general, y los dueños de negocio si podrían asignarle cualquier permiso a los demás, sin importar que no lo tengan habilitado. (Para el caso de los dueños, nunca podran asignarse a si mismos el permiso de administradores del sistema, ete si se encontraría reservado)". Accepted proposal for everyone else: a non-owner can only grant permissions they hold, and nobody grants permissions to themselves.

Enforced by `PermissionService` after the target check (so a missing or
cross-tenant target is still the same `404`):

- The owner (`IsOwner`, read from the database) may grant or revoke any
  permission for any **other** user of the company, even a permission
  nobody holds explicitly.
- A user who is not the owner may grant or revoke only the permissions
  they hold themselves (besides `UsersManage`, which the endpoint
  requires).
- Nobody grants a permission to themselves, the owner included.
  Revoking one's own permission is allowed (a non-owner can only revoke
  what they hold anyway).
- Refusals are `403` `application/problem+json` with the title "Cambio
  de permiso no permitido" and the `code` extension
  `permission_self_grant` or `permission_not_held`
  (`PermissionChangeForbiddenException`). The Web shows its usual
  "not authorized" notice on the users page.
- The platform administrator ("administrador del sistema") is a separate
  account type (`PlatformAdmins`, its own token and API), not a
  `Permission` value: no company endpoint can grant it, and no company
  user (the owner included) can become one.
- The platform administrator may grant or revoke **any** permission for
  **any** user of **any** company, whatever anyone holds (user decision,
  2026-11-30: "Sí, agregarla"), through its own API
  (`PUT`/`DELETE /api/admin/tenants/{id}/users/{userId}/permissions/{permission}`,
  `docs/PLATFORM_ADMIN.md`, "Users and permissions"). The holder and
  self rules above do not apply to it (it is not a user of the company);
  the tenant boundary does: a user of another company is `404`. Every
  change is audited (`user.permission_granted` / `user.permission_revoked`).
  `PermissionService.GrantAsPlatformAdminAsync` / `RevokeAsPlatformAdminAsync`
  are that separate entry point; the company routes never reach them.

JWT claims: `sub` (User.Id), `tenant_id` (User.TenantId), `is_owner`.
Permissions are **not** embedded in the token — they're resolved from
`UserPermissions` per request, so revoking a permission takes effect
on the user's very next request without forcing a re-login.

## Web front end

`Conversia.Web` is a client of the endpoints above (see
`docs/ARCHITECTURE.md`). It signs in through `POST /api/auth/login` or
`register-tenant`, keeps the returned JWT only inside its encrypted auth
cookie (valid no longer than the JWT's `exp`) and replays it as the bearer
token per request. Mapping of API answers shown to the user: login `401` ->
"Correo o contraseña incorrectos.", `400` -> the per-field messages, `429` ->
"Demasiados intentos" with the `Retry-After` seconds ("1 segundo" / "N segundos"),
register `409` -> "Ese correo ya está registrado.", `403` -> "No tienes
permiso para hacer eso.", an unreachable API -> "El servicio no está disponible
...", `401` on any other call -> sign-out and redirect to `/login`. The Web never decides authorization itself:
it hides management controls from callers without `UsersManage`, but every
action is still checked by the API.

All text shown to users is Spanish, including the permission labels: the enum
names (`UsersView`, `UsersManage`, `OrganizationView`, ...) stay in
routes, JSON, form values and `data-permission` attributes, while the pages
show "Ver usuarios", "Gestionar usuarios", "Ver organización", ...
(`Web/Services/PermissionLabels.cs`; a permission added to the enum
needs a label there). The Web always renders in the `es` culture, whatever
`Accept-Language` says.

The API's messages are Spanish too, whatever `Accept-Language` says: the `detail`
of the handled errors is the message of the exception (for example "Sucursal no
encontrada.", "Ya existe una sucursal con ese nombre.", "Correo o contraseña
incorrectos."), validation problems are titled "Uno o más errores de validación."
and the login `429` says "Demasiados intentos de inicio de sesión. Inténtalo de
nuevo más tarde.".

## Authorization

One ASP.NET Core authorization policy per `Permission` enum value,
named after the enum (e.g. `nameof(Permission.UsersManage)`),
enforced with `[Authorize(Policy = "...")]` on controller actions.

`PermissionAuthorizationHandler` (`Infrastructure/Authorization/`):
1. If the current user's `is_owner` claim is `true`, succeed
   immediately (an owner administers their own tenant fully). The claim
   is not trusted from the token alone: `OwnerFlagMiddleware`
   (`API/Authorization/`, after authentication, before authorization)
   checks a token that claims ownership against the user's record on
   every request and replaces the claim with `false` when the record is
   no longer an owner (or is gone). An owner whose ownership is taken
   away therefore loses the owner's powers on the next request, in the
   permission policies and in the owner-only endpoints, without a new
   login. A token that does not claim ownership is not looked up.
2. Otherwise, look up whether `UserPermissions` contains a row for
   this user and the required permission (scoped to the user's own
   tenant via the global query filter — see below). Succeed or fail
   accordingly.

## Multi-tenancy enforcement

`ApplicationDbContext` applies a global query filter on every entity that carries a company (`Users`, `UserPermissions`, branches, advisors, channels,
conversations, ...), scoped to `CurrentTenantService.TenantId` (resolved
from the `tenant_id` claim via `IHttpContextAccessor`). `Tenants`
itself is not filtered — it is the tenant root and is only ever
queried by `Id` during registration/lookup, never listed cross-tenant
by a request.

## Error handling contract

Every input this system accepts must lead to a controlled, defined
outcome — never an unhandled exception:

- Duplicate email on `register-tenant` -> `409 Conflict` with a
  message that does not say the email exists.
- Duplicate email on `POST /api/users` -> `409` with the generic
  "email already registered" message, even when the email belongs to
  another tenant (an authenticated `UsersManage` action).
- Granting or revoking for a nonexistent or cross-tenant `userId` -> an
  identical `404` (`UserNotFoundException`); an undefined `{permission}`
  on revoke -> `400` with an error under `permission`.
- Invalid/missing fields -> `400 Bad Request` with per-field errors.
  A weak `register-tenant` password is a `400` with an error under
  `Password` that states the policy but never the submitted value.
- Unsafe or missing `Jwt:SigningKey` -> the API fails at startup
  (not a request-time error); the message never contains the key.
- More than `RateLimiting:Login:PermitLimit` login requests from one IP
  within `WindowSeconds` -> `429 Too Many Requests` (problem+json,
  `Retry-After`); invalid `RateLimiting:Login` values fail at startup.
- Login with unknown email or wrong password -> `401 Unauthorized`,
  identical generic message for both cases (and the same cost: the
  decoy hash).
- More than 5 failed logins on one email -> `429` with `Retry-After`
  until the account's wait is over, the same for unknown emails.
- More than `RateLimiting:Login:PermitLimit` registrations from one IP
  within `WindowSeconds` -> `429` (its own budget).
- Granting to oneself, or a non-owner granting or revoking a permission
  they do not hold -> `403` with `code` `permission_self_grant` /
  `permission_not_held`.
- Every error response produced by the middleware (`409`, `401`, `404`,
  `400` domain errors, `500`) and the automatic validation `400` is
  `application/problem+json`.
- Any unanticipated exception -> caught by the global exception
  middleware in `API/Middleware`, logged, and returned as a `500`
  `application/problem+json` body with **no stack trace and no
  exception message** in the response body.

This contract is what Role A (tests) writes against, Role B verifies
against, and Role C implements — see `docs/WORKFLOW.md`.
