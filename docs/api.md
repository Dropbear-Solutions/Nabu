# Nabu's API

Everything the web app does with guides, pages, folders, sharing and the people of a workspace can be done with
Nabu's REST API, at `https://<your server>/api/v1`. This page explains how to call it and how it changes over time.

**The reference** of every call, with its fields and answers, is at `https://<your server>/developers/api`, and the
OpenAPI document it is drawn from at `https://<your server>/openapi/v1.json` (load it into Postman, an OpenAPI code
generator or any other tool). Both are served by your own server and describe the version you run. Anyone can open
them; they list calls, not data.

## Calling the API

Every call needs a token, sent as a bearer token:

```bash
curl -H "Authorization: Bearer nabu_pat_..." https://nabu.example.com/api/v1/me
```

There are two kinds (ADR 0037):

- **Personal access tokens** (`nabu_pat_...`), made on **your name → Personal access tokens**. A token acts as you, with
  your role and access, within the scopes you give it; it can be limited to one workspace. Use it for your own scripts.
- **Workspace API keys** (`nabu_key_...`), made by Owners and Admins on **Administration → API keys**. A key is a
  service account of its own, a Viewer or an Editor in one workspace, given access to folders and guides like a person.
  Use it for integrations that should not stop working when someone leaves.

A token is shown once; Nabu keeps only its hash. Revoke it on the same page as soon as you no longer need it.

**Scopes.** A token reaches only the calls whose scope it has, and there only what its person (or key) may do:

| Scope | What it allows |
|---|---|
| `guides:read` | The library and search, guides with their steps and images, pages, versions, comments, analytics and exports. |
| `guides:write` | Creating and changing guides, steps, pages, folders, tags and favourites, and moving them to the trash. |
| `sharing` | Who can open guides and folders, share links, and folder approvals. |
| `recordings:write` | Uploading recordings to be made into guides, as the browser extension does. |
| `audit:read` | The workspace's audit log, for its Owners and Admins. |
| `workspace:admin` | The workspace's members, invitations and teams, its webhooks, and its redaction settings, for its Owners and Admins. |

**The workspace.** Calls work in one workspace. A token that reaches more than one names it in the `X-Nabu-Workspace`
header, by its address (`acme`) or its ID; a token limited to one workspace, and a key, always use theirs.
`GET /api/v1/me` lists the workspaces a token reaches.

**Errors** are [Problem Details](https://www.rfc-editor.org/rfc/rfc9457) (`application/problem+json`). A refused
request (400) names the field in `errors`, for example `{"errors": {"email": ["Enter a valid email address."]}}`. A call
without a valid token answers 401, one the token's scopes or its person's role do not allow 403, and something the token
cannot see 404, whether it exists or not.

**Limits.** Each token may make 600 requests a minute (`RateLimiting:ApiTokenPermitLimit` and `ApiTokenWindow`);
beyond that the API answers 429 with a `Retry-After` header in seconds. Some calls have their own limits as well (exports,
bulk actions and recordings, for example).

**Changes that need to be made in order** carry the item's `rowVersion`: send back the one you last read, and a change
made meanwhile by someone else answers 409 instead of being overwritten.

## The people of a workspace

Owners and Admins, with a `workspace:admin` token, manage the people of their workspace as on the Members and Teams
pages, with the same rules and audit log:

| Call | What it does |
|---|---|
| `GET /api/v1/workspace/members` | Members with their role and when they joined (`members`), and deactivated members (`deactivated`). |
| `PUT /api/v1/workspace/members/{userId}/role` with `{"role": "Editor"}` | Changes a role. Only Owners make Owners; a workspace keeps an Owner; nobody changes their own role. |
| `POST /api/v1/workspace/members/{userId}/deactivate` with `{"receiverId": "..."}` | Deactivates someone: they lose access at once, and their guides, pages, folders and personal space go to the receiver. Answers what went. |
| `POST /api/v1/workspace/members/{userId}/reactivate` | Gives a deactivated member their access back, with their role. |
| `GET /api/v1/workspace/invitations` | Invitations not yet accepted, revoked or expired. |
| `POST /api/v1/workspace/invitations` with `{"email": "...", "role": "Viewer"}` | Emails an invitation (201). |
| `DELETE /api/v1/workspace/invitations/{invitationId}` | Revokes an invitation. |
| `GET /api/v1/workspace/teams` | Teams with their people. |
| `POST /api/v1/workspace/teams` with `{"name": "Support"}` | Makes a team (201). |
| `PATCH /api/v1/workspace/teams/{teamId}` with `{"name": "..."}`, `DELETE /api/v1/workspace/teams/{teamId}` | Renames or deletes a team. |
| `PUT` and `DELETE /api/v1/workspace/teams/{teamId}/members/{userId}` | Adds someone to a team, or takes them out. |

## Versions and deprecations (ADR 0064)

The major version is in the address: `/api/v1`. **Version 1 only grows**: new calls, new optional fields in requests,
new fields in answers and new values of enums. Write clients that ignore fields they do not know and allow for enum
values they have not seen, and your client keeps working on every later Nabu release with version 1.

Anything that would break a client (removing or renaming a field or a call, changing a field's type or meaning, making
an optional field required) waits for version 2, at `/api/v2`. When it comes, version 1 keeps running beside it for at
least twelve months, and the release notes and [the upgrading notes](upgrading.md) say when version 1 ends. Fixes for
security problems are the only exception.

**What a server can do.** `GET /api/v1/server-info` (no token needed) answers `apiVersion` (1) and `apiMinorVersion`,
which counts what version 1 has gained; check it before you call something newer than the servers you talk to. It also
answers `desktopRecorder`: whether this server takes recordings from the Windows desktop recorder
(`Features:DesktopUpload`, see [desktop-recorder.md](desktop-recorder.md)).

| `apiMinorVersion` | Added |
|---|---|
| 0 (or missing) | v0.1 |
| 1 | Recording API v1.1: client step IDs, explicit order, screenshots sent in parts, sources (ADR 0045) |
| 2 | The recording policy (`GET /recordings/policy`) and the colour mode in `GET /me` |
| 3 | v1.0: pages, versions, reviews, analytics, Word and HTML exports, link passwords, expiry and embeds, members, invitations and teams, webhooks |
| 4 | The Windows desktop recorder (ADR 0068): `source: desktop` while the server takes it, the desktop fields and events of event format 2, the `usedApp` step action, `controlNames` in the recording policy and the `ControlName` rule kind |

**Deprecated calls** have a replacement and keep working until version 2. They are marked deprecated in the reference,
and each answer carries two headers:

```http
Deprecation: @1796688000
Link: </api/v1/guides/7f6c.../access>; rel="successor-version"
```

`Deprecation` ([RFC 9745](https://www.rfc-editor.org/rfc/rfc9745)) is the day the call was deprecated, as a Unix time;
`Link` is its replacement for the same item. Log them in your client to find the calls to move away from.

| Deprecated since | Calls | Use instead |
|---|---|---|
| 2026-12-08 | `GET /api/v1/guides/{guideId}/shares`, `GET /shares/candidates`, `PUT` and `DELETE /shares/{userId}` | `/api/v1/guides/{guideId}/access`, `/access/candidates` and `/access/users/{userId}` |

## AI suggestions (ADR 0062)

While AI is on for the server and the guide's workspace, `/api/v1/guides/{id}/ai/suggestions` asks for, lists, accepts
and rejects AI suggestions for a guide the caller can edit; otherwise it answers 404. See [AI help](ai.md#the-api).

## Webhooks (ADR 0065)

A webhook tells another system what happens in a workspace. Owners and Admins add them on **Administration →
Webhooks**, or with `POST /api/v1/workspace/webhooks` (`workspace:admin` scope) and `{"name", "url", "events"}`. Each
webhook gets a **signing key** (`whsec_...`), shown once; **New signing key** on its page (or
`POST /api/v1/workspace/webhooks/{id}/secret`) makes another, and for a day each message is signed with both.

| Event | When |
|---|---|
| `guide.created` | A guide is made, in the editor or from a recording. |
| `guide.updated` | A guide's title, description, language, tags, status or folder change, it comes back from the trash, or its steps change. `data.changes` says which: `title`, `description`, `language`, `tags`, `status`, `folder`, `restored` or `steps`. Steps are announced once editing has paused for 10 minutes, so a burst of edits makes one message. |
| `guide.published` | A guide is published. |
| `guide.deleted` | A guide is moved to the trash. |
| `comment.added` | Someone comments on a guide. |
| `ping` | A test, from **Send a test message** or `POST /api/v1/workspace/webhooks/{id}/ping` (10 per person per 10 minutes). |

Each event is a `POST` to the webhook's address with a JSON body:

```json
{
  "type": "guide.updated",
  "timestamp": "2027-01-11T09:00:00.0000000Z",
  "data": {
    "workspace": { "id": "01a2…", "name": "Acme", "slug": "acme" },
    "actor": { "id": "01a2…", "name": "Ada Lovelace" },
    "guide": {
      "id": "01a2…", "title": "Booking a meeting room", "status": "Draft", "folderId": "01a2…",
      "url": "https://nabu.example.com/guides/01a2…", "updatedUtc": "2027-01-11T08:59:58Z", "inTrash": false
    },
    "changes": ["title"]
  }
}
```

A `comment.added` also has `data.comment` (`id`, `threadId`, `stepId`, `text` as plain text, `url`, `createdUtc`), and
a `ping` has `data.webhook` (`id`, `name`). Like the API, these messages only gain fields within version 1.

**Checking a message.** Messages are signed as [Standard Webhooks](https://www.standardwebhooks.com) sign them, so
its libraries (for most languages) check them with the key. The headers are `webhook-id` (the same on every try of a
message: drop ones you have had), `webhook-timestamp` (Unix seconds: refuse old ones, say more than five minutes) and
`webhook-signature`, one or more `v1,<signature>` separated by spaces. A signature is the base64 HMAC-SHA256, under the
key's bytes (the base64 after `whsec_`), of `{webhook-id}.{webhook-timestamp}.{body}`, with the body exactly as it
arrived:

```python
import base64, hashlib, hmac

def is_from_nabu(secret: str, headers, body: bytes) -> bool:
    key = base64.b64decode(secret.removeprefix("whsec_"))
    signed = f"{headers['webhook-id']}.{headers['webhook-timestamp']}.".encode() + body
    expected = "v1," + base64.b64encode(hmac.new(key, signed, hashlib.sha256).digest()).decode()
    return any(hmac.compare_digest(expected, s) for s in headers["webhook-signature"].split(" "))
```

**Or check `X-Nabu-Signature`.** Each message also carries one more header, signed with the same key, for receivers
that do without the Standard Webhooks libraries:

```http
X-Nabu-Signature: t=1796979600,v1=5257a869e7ecebeda32affa62cdca3fa51cad7e77a0e56ff536d0ce8e108d8bd
```

`t` is the same Unix time as `webhook-timestamp`, and `v1` is the HMAC-SHA256, as lower-case hex, of `{t}.{body}`
under the same key bytes (the base64 after `whsec_`), with the body exactly as it arrived. While a new key and the old
one both sign, there is a `v1` for each. To check a message:

1. Split the header at the commas. Take `t`, and refuse the message unless it is a whole number within five minutes
   of now. This stops someone sending an old message again.
2. Work out the HMAC of `{t}.{body}` and compare it with each `v1`, in constant time. One must match.

```python
import base64, hashlib, hmac, time

def is_from_nabu(secret: str, header: str, body: bytes, tolerance: int = 300) -> bool:
    parts = [p.strip().partition("=")[::2] for p in header.split(",")]
    t = next((v for k, v in parts if k == "t"), "")
    if not t.isdigit() or abs(time.time() - int(t)) > tolerance:
        return False
    key = base64.b64decode(secret.removeprefix("whsec_"))
    expected = hmac.new(key, t.encode() + b"." + body, hashlib.sha256).hexdigest()
    return any(hmac.compare_digest(expected, v) for k, v in parts if k == "v1")
```

Both signatures say the same thing; check either. Drop a message whose `webhook-id` you have had already, whichever
you check.

**Answering and retries.** Answer with any 2xx within 10 seconds; do slow work afterwards. Anything else (another
status, a redirect, no answer) is a failure, and the message is tried again 1 minute, 5 minutes, 30 minutes, 2, 6, 12
and 24 hours later, then given up. Messages can arrive out of order, and more than once. The webhook's page (or
`GET /api/v1/workspace/webhooks/{id}/deliveries`) lists the last messages with how each went, and a failed one can be
sent again (`POST .../deliveries/{deliveryId}/redeliver`). The log is kept for 30 days.

**Addresses.** Webhooks reach public `https://` addresses only. To reach a system inside your network, the server's
operator lists its host in `Webhooks:AllowedPrivateHosts`, or sets `Webhooks:AllowPrivateNetworkTargets` to let every
private network address through except loopback and link-local ones (see [the installation guide](install.md)). Nabu
connects directly, not through a proxy, and does not follow redirects.
