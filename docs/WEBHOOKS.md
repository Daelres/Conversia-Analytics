# 360dialog webhook ingestion

How Conversia receives WhatsApp messages: 360dialog calls a webhook, the API stores
the delivery untouched and answers `200`, and a background worker turns stored
deliveries into contacts, conversations, messages and opportunities.

```
360dialog ──POST──► /api/webhooks/360dialog/{channelKey}
                      │ authenticate (channel key + secret: X-Webhook-Secret or Authorization: Basic)
                      │ validate (one JSON object, size limit), SHA-256 of the body
                      ▼
                  WebhookEvents (Pending, jsonb)  ──► 200 immediately
                      │
        background worker (FOR UPDATE SKIP LOCKED, one transaction per event)
                      ▼
        Contacts · Conversations · Messages · Opportunities
```

The request path never parses the payload and never does business work. Whatever
360dialog sends that is a JSON object is stored first; interpreting it is the
worker's job, so a parsing bug can never lose a message.

## Endpoint

`POST /api/webhooks/360dialog/{channelKey}`

| | |
|---|---|
| Authentication | None (no JWT). The channel is identified by `{channelKey}` and authenticated by its secret, sent in the header `X-Webhook-Secret` **or** as the password of `Authorization: Basic` (see [Authentication](#authentication)). Never in the URL. |
| Body | One JSON object, at most `Webhooks:MaxBodyBytes` (default 1 MiB), or `Webhooks:HistoryImportMaxBodyBytes` (default 8 MiB, or `MaxBodyBytes` when that is larger; from `MaxBodyBytes` up to 16 MiB, checked at startup) for a channel that imports its history, so a large history chunk is not refused on every retry. The limit is chosen after authentication, before the body is read. Any content type. |
| `200` | Stored as a new pending event, **or** an event with the same body hash already existed for the channel (nothing stored). 360dialog must always see `200` for a delivery we have, otherwise it retries. Empty body. |
| `400` | The body is empty, not a single JSON object, or JSON that PostgreSQL `jsonb` cannot hold (a `\u0000` escape, an unpaired surrogate). `application/problem+json`. |
| `401` | Unknown key, malformed key, inactive channel, **channel of a company that does not receive (pending, suspended by the team, cancelled or deleted)**, missing secret, wrong secret or a malformed `Authorization` header. **One identical answer** for all of them, so nothing tells an attacker which part failed. The body is not read. |
| `413` | Body over the limit (checked on `Content-Length` and, for chunked bodies, while reading). |
| `429` | The client IP failed to authenticate more than `Webhooks:FailedAuthRateLimitPerMinute` times (default 60) in a minute (its requests that fail to authenticate then get `429` instead of `401`, and those without any secret are refused before the lookup; a request that authenticates is never refused by this budget), or the channel received more than `Webhooks:ChannelRateLimitPerMinute` deliveries (default 6000). Has `Retry-After`. See [Rate limits](#rate-limits-and-proxies). |

The channel (key and secret) is created with `POST /api/channels` (permission
`OrganizationManage`). The `201` answer holds the relative `webhookPath` and the
`webhookSecret`, **shown only once**: only its SHA-256 hash is stored. The key is
256 random bits (43 URL-safe characters), unique across all tenants; the secret is
another 256 random bits. The call compares `SHA-256(received secret)` with the
stored hash using `CryptographicOperations.FixedTimeEquals`.

### Rate limits and proxies

Two limits, both fixed one-minute windows without queueing, kept in memory per instance (idle partitions are evicted
by the limiter, so memory stays bounded):

- **Unauthenticated junk, per client IP**: only *failed* authentications count (60 per minute by default). Once an address is over its budget, for
  up to a minute its requests that fail to authenticate answer `429` (with `Retry-After`) instead of `401`, and a request that presents no secret at
  all is refused with `429` before any lookup. A request that presents the right secret is **still authenticated and accepted**: 360dialog sends
  every customer's webhooks from a few shared addresses, so one channel with a wrong secret (a misconfigured company, a person testing) must never
  block the correctly authenticated deliveries of the other companies. A wrong secret costs one indexed lookup and the constant-time comparison,
  never the body.
- **Authenticated deliveries, per channel**: generous, counted after the secret matched. One misbehaving channel cannot starve the others,
  and tenants behind the same proxy IP do not compete.

Behind a reverse proxy or tunnel every request arrives from the proxy's address, so all failed attempts would share one IP
budget. `X-Forwarded-For` is therefore supported but **off by default and never trusted blindly**: name the proxies explicitly with
`ForwardedHeaders:KnownProxies:0=10.0.0.5` (addresses) and/or `ForwardedHeaders:KnownNetworks:0=10.0.0.0/8` (CIDR). The header is
honored only when the immediate sender is one of them, one hop (`ForwardLimit = 1`); otherwise it is ignored. Invalid entries stop
the API at startup. It applies to the whole API (the login limiter too), as the rest of the API does.

### Companies that are not Active

What a delivery meets depends on the company's status (`docs/PLATFORM_ADMIN.md`, "Lifecycle of a company"):

| Status | Webhook | Event processing and automatic closing | Classification |
|---|---|---|---|
| Active | accepted | yes | yes |
| **Paused** | **accepted and stored** | yes: no message is lost and conversation boundaries follow the messages | waits, flagged, until it is Active again |
| **Suspended for a late payment** (`SuspensionCause = Billing`) | **accepted and stored** | yes | waits |
| Pending, Suspended by the team (`Manual`), Cancelled | the same uniform `401` as for a wrong secret; **nothing stored** | no: events stored before stay `Pending` and are processed once the company receives again | no |

The rule lives in one place: `Tenant.StatusesThatReceive` and `Tenant.ReceivingSuspensionCause` in the domain. `TenantIngestion` generates
from them both the LINQ expression (webhook lookup, monitors) and the SQL condition spliced into the two claim statements (the webhook
worker's and the auto-closer's); `TenantReceivingStatesTests` checks, for every status, that the lookup, the worker and the auto-closer agree
with the domain. The queue monitor and the platform backlog count the events of the companies that
receive.

**Suppressed contacts.** Before a message is stored, ingestion looks up the number in `ContactSuppressions` (once per number and delivery):
a message sent up to and including the suppression is dropped and counted as skipped; one sent after it opens a new contact
(`docs/USERS_TENANTS_PERMISSIONS.md`, "Contact suppression"). A delivery that had such messages is **deleted right after it is processed**, in
the same transaction (its other messages are stored; only its raw copy goes); the log says so, with ids only.

### Managing a channel

| Call | Permission | Effect |
|---|---|---|
| `POST /api/channels/{id}/deactivate` | `OrganizationManage` | The provider gets the same `401` as for a wrong secret. Idempotent. |
| `POST /api/channels/{id}/activate` | `OrganizationManage` | Turns it on. Idempotent. A new channel starts **inactive**: it only works after this, and only while the company is Active and below its line quota (`409` "Tu cupo de líneas activas está completo (X de X)..." otherwise). |
| `POST /api/channels/{id}/rotate-secret` | `OrganizationManage` | Returns the **new** `webhookSecret` once (`Cache-Control: no-store`); the old one stops working immediately. The URL (channel key) does not change: update the secret header at 360dialog right after. |

`GET /api/channels` shows `channelKey` and `webhookPath` only to callers who hold `OrganizationManage` (the owner included); a caller with
only `OrganizationView` sees the channel without them, because the key is half of the webhook credential. Another tenant's channel is a `404`.
The channel key of the URL is also redacted (`/api/webhooks/360dialog/{channelKey}`) from the paths and route values stored in the error
registry and from the log lines of unexpected errors.

### Tenant context

The webhook has no JWT, so the tenant is not known until the channel is. The only
lookup that ignores the tenant filter is `GetByChannelKeyAsync`; once the secret
matches, `ITenantContext.SetTenant(channel.TenantId)` fixes the tenant of the DI
scope, and everything afterwards (the insert, and in the worker every query) runs
under the normal tenant query filters. The worker claims across tenants (the queue
is shared) and then sets the tenant of the claimed event on a scope of its own
before it touches any tenant data. Every Conversia table carries `TenantId`, and
`ConversationModelSchemaTests` fails if an entity with a `TenantId` has no filter.

## Registering the webhook with 360dialog (sandbox)

**Documentation only. Nothing in this repository registers a webhook at 360dialog** (the only call the API makes to 360dialog is sending a message, [`MESSAGING.md`](MESSAGING.md)).

1. Create a branch and a channel through the `/organizacion` page or the API (`POST /api/branches`,
   `POST /api/channels`), after a platform administrator has activated the company and set a line quota, and keep the `webhookPath` and the
   `webhookSecret`. The channel starts inactive: activate it. The number you register is the **business line** (in the sandbox, the
   sandbox number), not the tester's phone; `displayPhoneNumber` is informational. If you know the number's `phone_number_id`, send it as
   `providerPhoneNumberId`; deliveries naming a different number are then ignored (leave it empty in the sandbox).
2. The sandbox must reach the API from the internet, so a public tunnel (ngrok,
   Cloudflare Tunnel, ...) in front of the local API is needed. Use its HTTPS URL.
3. Register the URL with your sandbox API key (never commit the key; the app reads
   it from `Dialog360:ApiKey` / the environment variable `Dialog360__ApiKey`, and
   compose passes `D360_API_KEY` through):

```bash
curl -X POST "https://waba-sandbox.360dialog.io/v1/configs/webhook" \
  -H "D360-API-KEY: $D360_API_KEY" \
  -H "Content-Type: application/json" \
  -d '{
        "url": "https://<your-tunnel-host>/api/webhooks/360dialog/<channelKey>",
        "headers": { "X-Webhook-Secret": "<webhookSecret>" }
      }'
```

360dialog then sends the secret back in the `X-Webhook-Secret` header of every call. If the sandbox does not forward custom headers, register the
`Authorization: Basic` variant instead (next section).

**Unverified for the sandbox.** 360dialog's API reference documents a `headers` object (string values) for `POST /v1/configs/webhook`, but the sandbox
page does not mention custom headers on deliveries and the reference lists only the production server. That is why the endpoint accepts the secret in
two headers. If the sandbox forwards neither, every delivery gets the uniform `401` and there is no further option in code: the secret is never
accepted in the URL. The step-by-step test procedure is [`docs/PRUEBAS_SANDBOX.md`](PRUEBAS_SANDBOX.md) (Spanish).

## Authentication

The same per-channel secret can be presented in either header. Pick one when you register the webhook; the secret itself is the one shown once when the
channel is created (or rotated).

| Variant | Header | Registration body (`headers` of `POST /v1/configs/webhook`) |
|---|---|---|
| Custom header (default) | `X-Webhook-Secret: <SECRET>` | `{"X-Webhook-Secret": "<SECRET>"}` |
| HTTP Basic | `Authorization: Basic base64(conversia:<SECRET>)` | `{"Authorization": "Basic <base64 of conversia:<SECRET>>"}` |

Rules of the Basic variant (`WebhookBasicAuth`, `Conversia.Application/Ingestion`):

- The secret is the Basic **password**: everything after the first `:` of the decoded value. The **user name is ignored**: any value is accepted, even an empty
  one (`:<SECRET>`). The documented convention is `conversia`.
- The scheme name is case-insensitive and surrounding whitespace is tolerated. Anything else is "no credential" and a failed authentication (the same uniform
  `401`, never a `400`, never an exception): another scheme (`Bearer`), invalid base64 (also unpadded), bytes that are not UTF-8, no colon, an empty password.
- The value of `Authorization` is capped at 1 KiB (`WebhookBasicAuth.MaxHeaderLength`); a longer one is refused before it is decoded.
- If **both** headers are present, `X-Webhook-Secret` is checked first; only when it does not authenticate is the Basic password tried. Either one being valid
  is enough, and neither can make a failure succeed that would fail on its own (a wrong secret in one header never blocks a right one in the other, but
  there is no way to authenticate without the real secret). Why not "exactly one": a proxy or tunnel that adds its own `Authorization` must not break a
  delivery that carries a valid `X-Webhook-Secret`.
- Same checks as for the header, in the same order and **before the body is read**: SHA-256 of the presented secret compared in constant time with the stored
  hash, unknown / malformed key / inactive channel / non-Active company all answer the identical `401`. A request that presents nothing valid counts **once** as a
  failed authentication toward the per-IP throttle (`429` after `Webhooks:FailedAuthRateLimitPerMinute`); authenticated deliveries count toward the channel's
  own limit. See [Rate limits](#rate-limits-and-proxies).
- The `Authorization` value and the secret are never logged, never put in an exception or a problem detail, and not captured by the error registry
  (`ErrorLogs` keeps the method, the redacted path, the user agent and the error, never request headers). The channel key in the path is redacted too.
- A `?secret=...` / `?key=...` in the query string is **ignored**: without a header the call is a `401`.

```bash
# Header variant
curl -i -X POST "https://<TUNNEL_HOST>/api/webhooks/360dialog/<CHANNEL_KEY>" -H "X-Webhook-Secret: <SECRET>" -H "Content-Type: application/json" -d '{}'

# Basic variant: curl builds the header; read the secret from a prompt so it does not stay in the shell history
read -rs WEBHOOK_SECRET
curl -i -u "conversia:$WEBHOOK_SECRET" -X POST "https://<TUNNEL_HOST>/api/webhooks/360dialog/<CHANNEL_KEY>" -H "Content-Type: application/json" -d '{}'
```

## Payload mapping

`Dialog360PayloadParser` (`Conversia.Application/Ingestion`) is the only class that
knows the shape of a delivery. It never throws on content: what it cannot use is
skipped and counted, and a delivery with nothing to store is processed as
"ignored", not failed.

The WhatsApp Cloud API envelope is `entry[].changes[].value`. The older on-premise
shape, with `contacts`, `messages` and `statuses` at the root, is read too.

| Payload | Becomes |
|---|---|
| `value.messages[]` | An **Inbound** message. |
| `messages[].from` | The customer: `Contact.WaId`. **Strict**: after trimming and an optional leading `+`, only ASCII digits, 7 to 15 of them (E.164). Spaces, dashes, dots and letters are *not* repaired: such a message is skipped and counted. In particular a business-scoped user id (`CO.13491208655302741918`) never becomes a phone number, so different customers cannot merge. |
| `value.contacts[].profile.name` (matched by `wa_id`) | `Contact.DisplayName`; the latest non-blank name wins. |
| `messages[].id` | `Message.ProviderMessageId` (case-sensitive; unique per channel). |
| `messages[].timestamp` (unix seconds, string or number; decimals and exponents such as `1792324800.0` or `1.7923248e9` are truncated to the second) | `Message.SentAt`, UTC. Only 2015-01-01 up to one day after now is plausible; anything else is skipped and counted. |
| `messages[].type` | `Message.Type` in lower case (`text`, `image`, `audio`, ...); an odd value becomes `unknown`. |
| `text.body`, or `button.text`, or the title of an `interactive` reply, or the `caption` of a media message | `Message.Text` (4096 characters at most, NUL removed). Null for media without caption. |
| `messages[].referral` (click-to-WhatsApp ad) | `Conversation.Source = Ads`; `SourceReference` is the first *non-blank* of `headline`, `source_url`, `source_id`, `body`; a later referral fills a reference the ad conversation lacked. The ad's data is kept too, see "Ad referral". |
| `messages[].{image,audio,video,document,sticker}` | Media metadata, see "Media metadata". The file is downloaded afterwards by the media job (docs/MESSAGING.md, "Media"), never by ingestion. |
| Who sent it | Inbound: `Messages.Sender = Customer`. An echo (outbound): `PhoneApp`, no author (`SentByAdvisorId` null); `AssignedAdvisorIdAtReceipt` records the advisor assigned to the conversation when it arrived, as context, not authorship (docs/MESSAGING.md "Who sent it"). |
| `value.statuses[]` | Ignored (delivery receipts); counted in `WebhookEvents.StatusCount`. |
| `messages[]` with a `group_id` (or `recipient_type: group`) | Skipped and counted: group chats are not customer conversations. |
| `messages[]` of type `reaction` or `system`, echoes of type `revoke` or `edit` | Ignored: they never create a conversation nor set `FirstInboundAt`/`FirstResponseAt`. |
| `value.message_echoes[]` (`field: smb_message_echoes`) | An **Outbound** `PhoneApp` message; the customer is `to`. Shape checked against Meta's reference, see "Coexistence". |
| `field: history` | The shared chat history: imported messages, stored only when the channel opted in. See "History import". |
| `field: smb_app_state_sync` | The app's address book: **never stored**, only counted (`Ignored`). |
| `field: account_update` | `PARTNER_REMOVED`, `ACCOUNT_OFFBOARDED`, `ACCOUNT_RECONNECTED` flag or clear the channel; other events change nothing. See "Coexistence". |
| A `messages[]` entry whose `from` is the business number (`metadata.display_phone_number`, compared by its digits) | Also **Outbound**, customer = `to`. Defensive fallback, **unverified**. |
| An outbound entry with no `to` | Belongs to `contacts[0]` only when the delivery has exactly one contact; otherwise skipped and counted (never a guess). |
| `metadata.phone_number_id` | Not used to find the channel (the URL does). If the channel has a `ProviderPhoneNumberId` and the delivery names another one, its messages are ignored. |
| Anything else (unknown fields) | Ignored. |

### Ad referral

Checked on 2026-11-13 against Meta's Cloud API reference (text message webhook, "Click to WhatsApp ad" example:
https://developers.facebook.com/documentation/business-messaging/whatsapp/webhooks/reference/messages/text). The `referral` object
comes only with a message sent through a Click to WhatsApp ad: `source_url` (the ad's URL), `source_id` (the ad's id), `source_type`
(`ad`; the welcome-message sequences page also lists `post`), `body` (the ad's text), `headline`, `media_type`, `image_url` /
`video_url` / `thumbnail_url`, `ctwa_clid` (the click id; omitted for WhatsApp Status placements) and `welcome_message.text`.

| Referral field | Stored |
|---|---|
| `source_type` | `Conversations.ReferralSourceType` (a lower-case word, else dropped) |
| `source_id` (the ad id) | `Conversations.ReferralSourceId` (100 characters) |
| `source_url` | `Conversations.ReferralSourceUrl` (500): **scheme, host and path only**; the query and the fragment are dropped (tracking parameters such as `fbclid` or `utm_*` can identify the click). A value that is not an http(s) URL is not kept. The same applies when the URL is the `SourceReference` fallback |
| `headline` | `Conversations.ReferralHeadline` (500) |
| `ctwa_clid`, `body`, media URLs, `welcome_message` | **Not kept**: the click id identifies the person's click in Meta's systems, and the rest adds nothing to the analysis (minimisation, docs/decisiones.md) |

The first referral that brings data is kept (the ad that started the conversation). **Unverified:** that 360dialog forwards the
object unchanged, and whether `ctwa_clid` comes only on the first message (one community report says so).

### Media metadata

Checked on 2026-11-13 against Meta's image message reference
(https://developers.facebook.com/documentation/business-messaging/whatsapp/webhooks/reference/messages/image): the media object has
`id`, `mime_type`, `sha256`, `caption` and (being rolled out) `url`; **no file size**.

| Field | Stored |
|---|---|
| `id` | `Messages.MediaId` (200 characters; blank or longer: null). Used **only** by the media job to download the file within Meta's 7 days (verified, docs/MESSAGING.md); it never appears in an API answer or a log line (`TenantDtoGuardTests`, `AdminDtoGuardTests`). A message with an id starts `MediaStatus = Pending`, one without is `Failed` |
| `mime_type` | `Messages.MediaMimeType`, lower case, parameters dropped (`audio/ogg; codecs=opus` is `audio/ogg`); a malformed value is null |
| `caption` present | `Messages.HasCaption` (the caption itself is `Messages.Text`, as before) |
| file size, `sha256`, `url`, a document's `filename` | Not kept. The size comes from the stored copy; the `url` is not used (the job asks `GET /{media-id}`); a file name can carry personal data |

Templates: neither the message webhook nor the `smb_message_echoes` reference documents a template name or category, so none is stored.

### Coexistence

Checked on 2026-11-17 against Meta's references (links in docs/MESSAGING.md, "Verified provider facts"); the samples in
`tests/Shared/Dialog360Samples.cs` follow them (`EchoImageDocShaped`, `HistoryChunk`, `HistoryMediaFollowUp`, `HistoryDeclined`,
`AppStateSync`, `AccountUpdate`). Still **not verified against a live 360dialog delivery**.

- **Echoes** (`smb_message_echoes`): the delivery's `contacts[]` carries `wa_id` and `user_id`, each echo `to` and `to_user_id`. `to` is the
  customer; an echo without `to` (a username-only customer) follows the one-contact rule below or is skipped. `revoke` and `edit` are ignored.
- **`account_update`:** only `PARTNER_REMOVED` (with `disconnection_info.reason`, kept when it is an upper-case word), `ACCOUNT_OFFBOARDED`
  and `ACCOUNT_RECONNECTED` are read, with the entry's `time`; the channel whose URL received the delivery is the one flagged
  (`WhatsAppChannels.ProviderDisconnection*`). Logged at Warning with ids, the event and the reason word.
- **`smb_app_state_sync`:** counted in `Ignored`; names and numbers are never read into anything.

### What is kept of a raw delivery

`WebhookEvents.RawPayload` keeps the delivery as received (for the retention of the queue), **except**, rewritten before it is stored
(`WebhookPayloadRewriter`, Application):

- `smb_app_state_sync` changes become `{"redacted": "smb_app_state_sync", "count": n}`: no name and no number of the phone's address book is
  ever kept, not even raw;
- `history` changes of a channel that does not import its history become `{"redacted": "history", "messages": n}`;
- a delivery that carries **only delivery receipts** (every change's value holds a non-empty `statuses[]` and nothing else but
  `messaging_product` and `metadata`) becomes `{"redacted": "statuses", "statuses": [{}, ...]}`, one empty object per receipt: the count shown
  as "delivery receipts" stays right, and no message id or recipient number is kept. Its event keeps the hash of the body **as received**,
  so a retry of the same delivery is still a duplicate and two different receipt deliveries are still two events. A delivery that mixes
  receipts with messages is kept as is;
- a `history` change the channel imports, with more than 500 messages, is split into one stored delivery per 500 messages (each with the
  chunk's metadata and the thread's context), each processed in its own transaction.

A delivery with none of these keeps its bytes and its hash. Tests: `CoexistenceIngestionTests` (no contact name or number, no history message
remains in any stored row; the 5,000-message chunk is ten deliveries, processed quickly and once).

### History import

A change with `field: history` (Meta's `history` reference): `history[]` chunks, each with `metadata` (`phase`, `chunk_order`, `progress`) and
`threads[]` (one per customer: `context.wa_id` or `id`) of `messages[]`; a message from the business number is Outbound (`PhoneApp`), any
other Inbound. There is no `to`. A thread without a phone number is skipped and counted. `errors[]` (code `2593109`) means the business
declined: logged, nothing stored. A media follow-up comes as `messages[]` under the same field and completes the stored `media_placeholder`
of the same message id.

- The parser marks these messages **imported**; the processor stores them **only when the channel's `HistoryImportEnabled`** is on
  (docs/MESSAGING.md, "History import"); otherwise they are counted and dropped, and the delivery is `Processed`.
- Imported messages go to the contact's imported conversation (closed, `IsImported`), never to a live one; the AI reads it only with the
  channel's `HistoryAiAnalysisEnabled`.
- Bound: `Webhooks:Processing:MaxHistoryMessagesPerDelivery` (5000) for a delivery with history chunks, `MaxMessagesPerDelivery` (500) otherwise.
- **Unverified:** that 360dialog forwards the `history` field to the channel's webhook URL, and the envelope of the declined variant (Meta's
  page shows it without `entry`; the parser reads both shapes).

### The (formerly) unverified part: messages sent from the phone

Advisors keep answering from the WhatsApp Business app, so the product depends on
receiving those outgoing messages (coexistence "echoes"). The format implemented
follows the public documentation (360dialog "Coexistence Webhooks" and Meta's
`smb_message_echoes` reference: `message_echoes[]` with `from`, `to`, `id`,
`timestamp`, `type` and a type-named object; checked again on 2026-11-17, see "Coexistence") but **has not been verified against a
real 360dialog delivery**. Until it is, treat first-response metrics as unproven.
If the real shape differs, only `Dialog360PayloadParser` has to change; the tests
build their payloads from `tests/Shared/Dialog360Samples.cs`. Also open: newer API
versions may identify users by a business-scoped id (BSUID) and omit the phone
number; such messages are skipped and counted in `SkippedMessageCount`, never stored under a fake number. Supporting them needs a decision about the contact key.

### Template status

A change whose `field` is `message_template_status_update` (Meta's reference:
<https://developers.facebook.com/documentation/business-messaging/whatsapp/webhooks/reference/message_template_status_update>) is read
as a template status, not as messages: `message_template_name`, `message_template_language`, `event`, `message_template_category`. The
worker updates the status of the channel's stored template of that name and language (docs/MESSAGING.md, "Templates"): `APPROVED` and
`REINSTATED` → approved; `PENDING`, `IN_APPEAL` → pending; `REJECTED`; `PAUSED`; `DISABLED`, `ARCHIVED`, `DELETED`, `PENDING_DELETION` →
disabled. `FLAGGED`, `LOCKED`, `UNLOCKED`, `UNARCHIVED`, `LIMIT_EXCEEDED` and unknown events change nothing (the next sync settles them).
A template the channel has not synced yet is left for the sync; an entry without a valid name or language is counted as skipped.

**Unverified:** whether 360dialog delivers this field to a channel's webhook URL at all. The periodic sync does not depend on it.

## Processing

`WebhookEventProcessingService` (hosted service, `Webhooks:Processing:Enabled`, on by
default) polls the queue. `WebhookEventRunner` handles one event per call, in three steps:

1. **Claim** (short transaction): `SELECT ... WHERE "Status" = 'Pending' AND "NextAttemptAt" <= now ORDER BY ... LIMIT 1 FOR UPDATE SKIP LOCKED`.
   A row another worker is claiming is skipped, never waited for. In that same committed step
   the **attempt is counted** (`Attempts + 1`) and the event is **leased**: `NextAttemptAt` moves to
   now + `2 * ProcessingTimeoutSeconds + 10 s`. Nobody else can take it meanwhile.
   If the process dies, the lease expires, the event is claimed again and the attempt it used
   stays counted, so a payload that kills the worker ends up `Failed` (an event found with all its
   attempts used and never finished is marked `Failed` on the claim, not processed again).
   *Design choice*: counting at claim time on `Attempts`/`NextAttemptAt` needs no extra column and no
   clock-skew-sensitive "locked until" field; the cost is that `Attempts` means "attempts started".
2. **Process** (second transaction, bounded): `statement_timeout` and
   `idle_in_transaction_session_timeout` are set `LOCAL` to `ProcessingTimeoutSeconds` (60 s) and
   the whole step has that same total budget. The tenant is set, then a per-tenant advisory lock is
   **tried** (`pg_try_advisory_xact_lock`, spinning at most `TenantLockWaitMilliseconds`, 2 s): if
   another worker holds the tenant, the event is **deferred** `TenantBusyDelaySeconds` (10 s, jittered
   50-150 %) *without consuming the attempt*, and the worker moves on to other events and tenants.
   Otherwise the delivery is processed and the event marked `Processed` in one commit.
   A delivery with more than `MaxMessagesPerDelivery` (500) messages is a permanent failure: `Failed`
   at once, no retries, nothing stored.
3. **Failure bookkeeping**: any exception anywhere after the claim (setting the tenant, the lock, the
   processing, the commit) rolls the processing transaction back and records the attempt in a *fresh*
   transaction on a fresh context that does not depend on the tenant context or on the dead
   transaction: sanitized `LastError` and the exponential back-off, or `Failed` at the limit. If even
   that cannot be written, the lease brings the event back later. The bookkeeping (failure, permanent
   failure, deferral) is applied only while the event is still the claimed attempt (`Pending`, same
   `Attempts`, row locked): a worker that outlived its lease never moves an event another worker
   finished (or claimed again) toward `Failed`, nor gives back its attempt. The worker loop never faults: a
   failing cycle is logged (sanitized description, never the raw exception) and the next one waits
   2 s, 4 s, ... up to 60 s, back to normal after a cycle that works; shutdown never faults it.

Rules applied when a message is stored:

- **Contact**: upsert by normalized `WaId` within the tenant.
- **Conversation**: the contact's `Open` conversation on that channel is reused;
  otherwise one is created with `StartedAt` = the message time, `Source` = `Ads`
  if the message has a referral, else `Organic`. A new conversation always gets
  one `Opportunity` (`Stage = New`). The database allows at most one open
  conversation per contact and channel, and one opportunity per conversation.
  A **closed** conversation takes no more messages: the customer's next message opens a
  new conversation (and a new opportunity), see [Closing](#closing-conversations). The
  open conversation is looked up with `SELECT ... FOR UPDATE`, so the job that closes idle
  conversations (which skips locked rows) can never close one a message is being added to.
- **Message**: unique on `(ChannelId, ProviderMessageId)`. A message that is already
  stored (the same message inside another delivery) is skipped.
- **Times** are recomputed from the stored message times once per conversation after a
  delivery's messages are in, never from arrival order: `StartedAt` is the earliest
  message, `LastMessageAt` the latest, `FirstInboundAt` the earliest customer message,
  and `FirstResponseAt` the earliest business message **at or after** `FirstInboundAt`
  (timestamps have one-second resolution, so a same-second reply counts; a business
  message sent *before* the customer's first one is not a response). A delivery that
  arrives late or out of order therefore fixes the markers instead of breaking them.
- **Classification**: every conversation that received a new message is flagged (`ClassificationDirty`, `ClassificationRequestedAt`,
  failures reset) in the same transaction; the classification worker reads it once it has been quiet (`docs/CLASSIFICATION.md`).
- **Display name**: the profile name of the latest message (by message time) wins; an
  older delivery processed late never overwrites a newer name.
- **Skipped messages are visible**: `WebhookEvents.SkippedMessageCount` (customer or
  advisor messages that could not be stored: no usable phone number or id, implausible
  timestamp, group, ambiguous recipient, another business number) and `StatusCount` are
  filled when the event is processed, and a Warning (without any customer data) is logged
  when the skipped count is above zero.

### Lock order: why two workers cannot deadlock on conversations

A review asked whether two ingestion workers that touch conversations A and B in opposite order can deadlock. They cannot, and nothing needs ordering:

- **Ingestion is serialized per tenant.** Before touching any row, the processing transaction takes the tenant's advisory lock
  (`pg_try_advisory_xact_lock(hashtextextended(tenantId))`) and keeps it until it commits or rolls back. Every ingestion transaction of a tenant therefore runs alone;
  a second worker of the same tenant never gets as far as `SELECT ... FOR UPDATE` on a conversation, it defers the event. A conversation belongs to one tenant, so two
  workers of *different* tenants never meet on the same row. (If two tenants collide on the 64-bit hash they merely wait for each other.) The `FOR UPDATE` of
  `FindOpenAsync` is not there to order workers: it is there against the jobs below.
- **Every other path that locks conversation rows never waits for one.** The job that closes idle conversations and the classification worker claim with
  `FOR UPDATE SKIP LOCKED` (a locked row is skipped, not waited for) and only write rows they hold. The manual outcome (`PUT .../opportunity`) takes one
  conversation row and then its opportunity; assigning an advisor (`PUT .../advisor`) takes the same conversation row (`SELECT ... FOR UPDATE` in a
  transaction) before it checks the advisor's branch and saves, so it decides on the row it writes. All of them take the **conversation row before its opportunity**, and nobody
  takes an opportunity row without holding its conversation, so there is no cycle: a path that waits (ingestion, a person's decision) waits for a path that does not.

- **A person sending a message** (`POST /api/conversations/{id}/messages`, [`MESSAGING.md`](MESSAGING.md)) holds nothing while it calls the provider. To record the
  sent message it takes the **tenant's advisory lock first, waiting for it** (`pg_advisory_xact_lock`, the same key ingestion tries), and only then the conversation row.
  It therefore runs alone with respect to ingestion, exactly like a second ingestion transaction would, and it waits for a row only while nobody who holds that row
  wants the tenant lock (the manual outcome and the jobs never take it). `TenantIngestionLock` is the one definition of the key for both sides.
  Both waits are bounded by the transaction's `lock_timeout` and `statement_timeout` (`Messaging:RecordTimeoutSeconds`), so a stuck holder cannot hang the request.

- **The LLM analysis** (`Classification:Provider=Llm`, Development only, docs/CLASSIFICATION.md, "When the AI reads") **never calls the model while it holds
  a row**. Phase 1 claims one conversation of a company with `FOR UPDATE SKIP LOCKED`, reads it, writes a lease (`LlmLeaseUntil`) and commits in a few
  milliseconds; the call runs with no lock and no open transaction; phase 3 takes the row again by id with `SKIP LOCKED` (three tries 200 ms apart, then it
  gives up and the lease expires) and applies the answer only if the snapshot hash, `ClassificationRequestedAt` and the opportunity's stage did not change
  meanwhile. So ingestion, a manual edit or the auto-closer never wait for the model: they may change the conversation during the call, and the answer is then
  discarded (`LlmClassificationTests.DuringASlowCall_TheConversationRowIsFree_IngestionWritesItAtOnce_AndTheAnswerIsDiscarded` measures ingestion under one
  second during a slow call). The first stage's limit (the call inside the claim transaction, up to 8 s) is gone for every mode. Message Batches (nightly
  companies) hold no row at all while the provider processes them; their results go through the same phase 3. Ingestion takes the **contact row before the
  conversation row**; the runner writes the contact profile **only after its phase 3 commit**, in a transaction of its own that takes the contact row alone, so it
  never holds the conversation while it waits for a contact.

If a new code path ever locks several conversations and *waits* for them, it must either take the tenant lock first or lock them in `Id` order.

### Idempotency, in layers

1. Same body twice on a channel: one `WebhookEvents` row (`(ChannelId, BodyHash)` unique); `200` both times.
2. Same message inside different bodies: one `Messages` row (`(ChannelId, ProviderMessageId)` unique). The same holds for a message sent through the API
   whose echo arrives later under the same id ([`MESSAGING.md`](MESSAGING.md#recording-and-echoes)).
3. Processing an event twice: the second pass finds every message already stored.

### Retries

A failed attempt sets `NextAttemptAt = now + RetryBaseDelaySeconds * 2^(attempts-1)`
(30 s, 1 min, 2 min, 4 min, 8 min, 16 min, 32 min, capped at 6 h). At `MaxAttempts` (default 8,
about an hour of retries, so a short database outage does not burn the budget) the event is
`Failed`, nothing retries it, and it is also registered in the error registry (`ErrorLogs`,
`docs/ERRORS.md`). `LastError` is `WebhookErrors.Describe`: the exception type and its innermost
message, sanitized with `ErrorSanitizer` (secrets redacted, cut to 1000 characters) and with digit
runs of 7 or more masked, because database errors can quote values such as phone numbers.

### Runbook

- **See the queue**: `SELECT "Status", count(*), min("ReceivedAt") FROM "WebhookEvents" GROUP BY 1;`
  and `GET /health` (see below).
- **Why did an event fail?** `SELECT "Id", "TenantId", "Attempts", "LastError" FROM "WebhookEvents" WHERE "Status" = 'Failed' ORDER BY "UpdatedAt" DESC;`
- **Requeue failed events** once the cause is fixed. In code: `IWebhookEventMaintenance.RequeueFailedAsync(tenantId, eventId?)`
  (tenant-scoped, there is deliberately no HTTP endpoint). By SQL:

  ```sql
  UPDATE "WebhookEvents"
  SET "Status" = 'Pending', "Attempts" = 0, "NextAttemptAt" = now(), "LastError" = NULL, "ProcessedAt" = NULL
  WHERE "Status" = 'Failed' AND "TenantId" = '<tenant id>';   -- add AND "Id" = '<event id>' for one
  ```

- **Rolling back a deploy**: roll the *application* back to the previous version and leave the database
  as it is. The migrations only add tables and columns, which older code ignores. **Do not run the
  `Down` of `AddConversationsModel`** (or of any later migration): it drops the conversation tables
  and destroys every stored contact, conversation, message and webhook event. If a migration is
  wrong, fix forward with a new migration. If the webhook must stop meanwhile, deactivate the
  channels (`POST /api/channels/{id}/deactivate`) or set `Webhooks:Processing:Enabled=false`:
  deliveries keep being stored (when the endpoint is up) and are processed later.

## Closing conversations

`ConversationLifecycleService` (`Conversations:AutoCloseEnabled`, on by default) closes, once at startup and
then every `Conversations:AutoCloseIntervalMinutes` (15), every **open** conversation whose last message is
older than `Conversations:AutoCloseAfterDays` (7). It works across tenants, in batches of
`Conversations:AutoCloseBatchSize` (200), one short transaction per batch with `FOR UPDATE SKIP LOCKED`: a row an
ingestion or a person is holding is skipped and met again on the next run. A failing run is logged (masked
description, no raw exception) and retried at the next one.

- **Reopen policy**: a message that arrives after the close always starts a *new* conversation. There is no
  "reopen window": it would need a rule for the opportunity of the closed conversation (Won? Lost?) and for
  messages that arrive late and out of order, and nothing in the pilot asks for it yet. (A `Conversation.Reopen()` method that
  nothing called was removed: reopening would also have to decide what happens to the opportunity, so it belongs with the
  reopen window, if the pilot ever asks for one.)
- **Opportunity**: when the last message of the closed conversation is the business's, and the customer had
  written before (the customer went silent), the opportunity becomes `Lost` / `NoResponse` (`StageSource = Auto`).
  Nothing changes when the stage is already `Won` or `Lost`, when a person decided it (`StageSource = Manual`), or when the
  customer spoke last (or at the same second as the business: when unclear, it is not given up for lost).

## Configuration

See the README configuration table: `Webhooks:MaxBodyBytes`, `Webhooks:HistoryImportMaxBodyBytes`,
`Webhooks:FailedAuthRateLimitPerMinute`, `Webhooks:ChannelRateLimitPerMinute`, `ForwardedHeaders:*`, `Webhooks:Processing:*`, `Webhooks:Retention:*`, `Webhooks:Health:*`, `Conversations:*` and
`Dialog360:ApiKey` (bound, not used by the API: the key that sends messages is stored per channel, [`MESSAGING.md`](MESSAGING.md)). Invalid values stop the API at startup naming the key.

## Logs

The ingestion never logs a raw exception nor a payload. A failing event is described by `WebhookErrors.Describe` (exception type and
innermost message, sanitized, digit runs of 7 or more masked) in the log, in `LastError` and in the error registry; an unexpected
failure of the webhook request is registered and logged the same way (no stack trace, channel key redacted). A repeated delivery is
`INSERT ... ON CONFLICT DO NOTHING`, so routine retries throw nothing. JSON that PostgreSQL `jsonb` cannot store (a `\u0000` escape, an
unpaired surrogate) is recognized and refused with `400` before the insert. Because Npgsql's error text can quote the offending value,
`appsettings.json` sets the EF Core categories `Microsoft.EntityFrameworkCore.Update` and
`Microsoft.EntityFrameworkCore.Database.Command` to `None`; keep them off in production, and never enable sensitive data logging.

## Health and backlog

`GET /health` is anonymous and answers only a status word with `200` (`Healthy`, `Degraded`) or
`503` (`Unhealthy`, the queue cannot be read). It is **Degraded** when the oldest pending event has
waited longer than `Webhooks:Health:MaxPendingAgeMinutes` (10) or more than
`Webhooks:Health:MaxFailedPerHour` (5) events became `Failed` in the last hour. It says nothing about
tenants, events or errors. The worker also logs the backlog at Information once a minute at most
(pending count, age of the oldest, failures in the last hour). No metrics system is involved: point an
uptime probe or the platform's health probe at `/health`.

## Verifying deliveries in the UI

To prove that what you send from WhatsApp reaches the service, without opening the database, sign in and use two pages (permission `ConversationsView`;
a company that is not Active is sent to its pending page):

* **`/mensajes` ("Mensajes recibidos")**: the messages the service has stored, newest first, in the company's time zone (`Metrics:TimeZone`), each with its
  direction chip (Entrante/Saliente), the customer's name and the last four digits of the number (`...1234`, never the whole number), the line and branch,
  the time it was sent and the time it arrived, and the text (plain text, HTML-encoded; long messages are cut to a few lines and the whole text is in the
  conversation it links to). Above it: messages today, the last inbound and outbound message, the last 24 hours and, **per line, when the last delivery
  arrived** ("Nunca ha llegado una entrega a esta línea" means the provider never called that line's webhook: check the registered URL, the secret and that the
  line is active). **Actualizar** reloads; **Actualizar solo: 5 s / 10 s / 30 s** adds a `<meta http-equiv="refresh">` (`?auto=10`; off by default; no
  JavaScript). **Marcar como vistos** (`?visto=<message id>`) flags the messages that arrive after it with "Nuevo", and the refresh keeps the mark.
  The total above the list (and the pager) counts **at most 10,000 messages** (`RecentMessagesQuery.MaxCountedMessages`): a company with more gets
  exactly 10,000 and the pages beyond them come back empty, so no page counts every message of the company. The last delivery per line reads the
  index `IX_WebhookEvents_ChannelId_TenantId_ReceivedAt` (one backward step per line, not every delivery).
* **`/mensajes/eventos` ("Entregas del webhook")**: every delivery the lines received, including those that stored nothing: arrival time, line, status
  (Pendiente/Procesada/Fallida), outcome, messages stored, skipped and delivery receipts, attempts and the sanitized last error (secrets redacted, long
  numbers masked). A legend on the page explains each outcome. If your message is not in `/mensajes` but its delivery is here, the outcome says why
  ("Mensajes omitidos": no usable phone number, id or timestamp, a group, another number; "Solo recibos de entrega": only sent/delivered/read notices).
  If there is no delivery at all, the provider did not call the webhook.

The same data is behind `GET /api/messages/recent`, `GET /api/messages/summary` and `GET /api/webhook-events` (README, endpoint table). The raw body of a
delivery is never exposed by either page or endpoint. Deliveries disappear from `/mensajes/eventos` when the retention below purges them (14 days for
processed ones, 60 for failed ones by default); the messages stay. The outcome labels come from the counts the worker records on each event
(`StoredMessageCount`, `DuplicateMessageCount`, `SkippedMessageCount`, `StatusCount`); a delivery processed before those two columns existed only knows what
it skipped and shows "Procesada". These endpoints share the rate limit of the metrics (`Metrics:RateLimitPerMinute`, 60 per minute and user), so a 5 s
refresh (two calls per reload) leaves room for the rest.

## Privacy and retention

`WebhookEvents.RawPayload` holds the delivery as received: customers' phone numbers,
names and message text, besides what is also stored normalized. `WebhookEventRetentionService`
(modeled on the error-log retention) deletes, at startup and then every 24 hours, **Processed**
events older than `Webhooks:Retention:RetentionDays` (14) and **Failed** events older than
`Webhooks:Retention:FailedRetentionDays` (60, longer because an operator may still want to look at
or requeue them); `Pending` events are never purged. It can be turned off with
`Webhooks:Retention:Enabled=false`. The stored contacts, conversations and messages are *not* covered
by this purge. Deletion is now covered two ways (Ley 1581 de 2012): **a customer's request** suppresses the contact and everything of it,
processed raw deliveries with its number included (`docs/USERS_TENANTS_PERMISSIONS.md`, "Contact suppression"), and **the end of the service**
deletes everything of the company after its retention window (`docs/PLATFORM_ADMIN.md`, "Deleting a company's data"). A retention period for
the conversations of an active company (how long they are kept while the service runs) remains open (`docs/decisiones.md`). Secrets never reach the repository: the webhook secret is stored as a hash,
the 360dialog key only comes from configuration.
