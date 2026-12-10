# 65. Webhooks: Standard Webhooks signing, a day of retries, and only public addresses

- Status: Accepted; amended 2026-12-09 (`X-Nabu-Signature` beside the Standard Webhooks headers)
- Date: 2026-12-08
- Requirement: EXT-03, INT-08 (and SEC-11's `webhook-test` limit)
- Builds on: ADR 0022 (domain events and the outbox), ADR 0037 (scopes), ADR 0044 (people's data), ADR 0057
  (automatic versions), ADR 0064 (API versioning)

## Context

EXT-03 asks for webhooks when a guide is created, updated, published or deleted, and when it is commented on; INT-08
for generic webhooks. A webhook calls a server someone typed in, from inside the network Nabu runs in, so it is a
server-side request forgery risk: the address could be the cloud metadata service, a database on the private network,
or a name that resolves somewhere else at the moment of the call. Receivers need to know a message is from Nabu and
not replayed, need a message again when they were down, and should not be flooded by an editor's autosaves.

## Decision

**Who and what.** A workspace's Owners and Admins add webhooks on Administration → Webhooks or through
`/api/v1/workspace/webhooks` (`workspace:admin` scope): a name, an address, and the events wanted from
`guide.created`, `guide.updated`, `guide.published`, `guide.deleted` and `comment.added`. Up to
`Webhooks:MaxPerWorkspace` (20). Every change is audited (`webhook.created`, `webhook.changed`, `webhook.deleted`,
`webhook.secret_rotated`), naming only the address's host: the rest of an address can hold a secret of the receiver's
(a Slack incoming webhook does). For the same reason logs name only the host, the HTTP client's own logging is off and
OpenTelemetry does not trace these calls. Owners and Admins can see every guide (ADR 0025), so a webhook sends nothing
its makers could not read.

**From events to messages.** A subscriber of the outbox (ADR 0022) turns each committed event into a delivery for every
webhook of the workspace that is on and wants it, with its first try queued in the same transaction; a unique index on
(webhook, event) makes a second delivery of the same event to subscribers harmless. `guide.updated` covers the guide's
own fields (`changes`: `title`, `description`, `tags`), its `status`, its `folder`, its return from the trash
(`restored`), and its `steps`. Steps change at every autosave of the editor, so they are announced once editing has
paused: with the automatic version that keeps them after ten quiet minutes (ADR 0057), as a new event,
`guide.content_changed`, raised in the same transaction as that version. `guide.deleted` is the move to the trash;
`comment.added` covers comments on guides.

**The message.** A POST with a JSON body in Standard Webhooks' shape, version 1: `{"type", "timestamp", "data"}`, where
data names the workspace (id, name, slug), the actor (id, name), the guide (id, title, status, folder, its address, when
it was last updated, whether it is in the trash), what `changes`, and for a comment its id, thread, step, its text as
plain text and its address. The body is built once, when the delivery is made, and kept with it, so every try sends the
same bytes. Like the API (ADR 0064), version 1 only gains fields.

**Signing: Standard Webhooks.** Each message carries `webhook-id` (the delivery's id, the same on every try, for
receivers to drop repeats), `webhook-timestamp` (Unix seconds of this try, for receivers to refuse old ones) and
`webhook-signature`: `v1,` and the base64 HMAC-SHA256 of `{id}.{timestamp}.{body}` under the webhook's key,
`whsec_` and 32 random bytes in base64. This is the Standard Webhooks specification (standardwebhooks.com, an open
specification with verification libraries for most languages), so receivers need no code of Nabu's; the
specification's own example is a unit test. The key is shown once, when the webhook is made or given a new key, and is
kept encrypted with the server's Data Protection keys (Nabu needs it back to sign; a hash would not do). A new key does
not cut receivers off: for 24 hours each message carries a signature with the old key and one with the new (the header
holds several, separated by spaces). `X-Nabu-Event` repeats the type for routing.

**Retries.** A try succeeds on a 2xx answer within `Webhooks:TimeoutSeconds` (10). Anything else is recorded (the
status, or `timeout`, `dns`, `connection`, `tls`, `redirect`, `not-public`, `insecure`) and the delivery is tried again 1 minute, 5
minutes, 30 minutes, 2, 6, 12 and 24 hours after it was made: eight tries in a day, each at least a minute after the
last, then it is given up. The delivery job queues its own next try at the time due, so the job queue's general
back-off (an hour at most, NFR-08) is kept for Nabu's own failures. Deliveries run on workers of their own, a job
lane (`Webhooks:Workers`, 2 per server; the other workers leave them alone), so a receiver that does not answer holds
up only webhooks, never email, exports or the outbox. A failed delivery can be sent again by hand, under
the same `webhook-id`. A webhook turned off sends nothing, and its waiting retries end as `turned-off`. Order is not
guaranteed; receivers order by `timestamp` if they need to. Finished deliveries, the webhooks' log, are kept for
`Webhooks:DeliveryRetentionDays` (30), and those naming a person are deleted when the person's data is erased (ADR 0044).

**Tests.** "Send a test message" (or `POST .../ping`) sends a `ping` at once, tried once, even to a webhook that is
off, and shows how it went in the log. Each person may send 10 in 10 minutes (`RateLimiting:WebhookTestPermitLimit`),
on the page and the API together.

**SSRF defence.** Webhooks reach public addresses only. The HTTP client opens connections itself: it looks the host up,
keeps only the addresses allowed, and connects to one of them, so the check is made on the address actually used and a
name that points somewhere else later (DNS rebinding) gains nothing. Refused: loopback, private networks (RFC 1918,
unique local), shared address space, link-local (with the cloud metadata service), multicast, documentation,
benchmarking and reserved ranges, and IPv6 addresses that carry such an IPv4 address (mapped, NAT64, 6to4). The client
uses no proxy (a proxy would make the check on Nabu's side meaningless), follows no redirect (a 3xx is a failure), sends
no cookies and reads only the answer's status. Addresses are checked when a webhook is saved too: an address that is not
public, `localhost`, a name whose addresses are all ones a webhook may not reach (looked up then, for at most 3
seconds), and an address with a user name and password are refused. A name that cannot be looked up yet is taken,
since the connection is checked anyway. *Amended 2026-12-10:* names used to be looked up only when a message was sent,
so a name pointing at a private address was taken and failed later as `not-public`; the brief asks for URLs that
resolve to such addresses to be refused, and checked again at delivery. Only `https://`
addresses are taken unless `Webhooks:AllowHttp` is set, and the setting applies when a message is sent too
(`insecure`). Servers whose receivers are inside the network list their hosts
in `Webhooks:AllowedPrivateHosts` (the server's operator decides this, not a workspace); `*` allows everything, for an
installation whose receivers are all internal.

## Consequences

- Receivers verify messages with Standard Webhooks' libraries or a few lines of code (`docs/api.md` shows them).
- A receiver that is down for less than a day misses nothing; one down longer can have failed deliveries sent again
  from the log.
- Servers that reach the internet only through a proxy cannot send webhooks to the internet yet; their internal
  receivers work with `AllowedPrivateHosts`. Supporting a proxy would need the check moved to the proxy.
- Editors' step changes reach receivers up to ten minutes late, once, instead of at every save.
- Webhooks are not in workspace files (EXP-08): their keys are secrets, and their addresses point at the old server's
  neighbours.

## Amendment (2026-12-09): the brief's `X-Nabu-Signature` as well

EXT-03 in the brief names the header: each payload signed with HMAC-SHA256 in `X-Nabu-Signature`, with a timestamp
against replays. The Standard Webhooks headers stay, as decided above, and every message now carries this header too:
`t=<Unix seconds>,v1=<lower-case hex HMAC-SHA256 of "{t}.{body}">`, under the same key bytes, at the same time as
`webhook-timestamp`, with one `v1` per key while an old key still signs. Receivers check either; `docs/api.md` shows
how. A receiver that checks `t` is a recent whole number cannot be handed one signature as the other: what this one
signs starts with the time, what Standard Webhooks signs starts with the message's id, a GUID with hyphens, and its
timestamp would then be the body's `{"type`. A unit test checks the header against an HMAC worked out with Python and
openssl, and the integration tests check every message they receive against an HMAC worked out in the test.
