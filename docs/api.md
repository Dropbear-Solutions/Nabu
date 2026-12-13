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
  service account of its own, a Viewer, an Editor or an Admin in one workspace, given access to folders and guides like
  a person. Use it for integrations that should not stop working when someone leaves. Only an Admin key can use the
  `admin` and `audit:read` scopes (for example, a security tool that collects the audit log); a key is never
  an Owner.

A token is shown once; Nabu keeps only its hash. Revoke it on the same page as soon as you no longer need it.

**Scopes.** A token reaches only the calls whose scope it has, and there only what its person (or key) may do:

| Scope | What it allows |
|---|---|
| `guides:read` | The library and search, guides with their steps and images, versions, comments, analytics and exports. |
| `guides:write` | Creating and changing guides, steps, folders, tags and favourites, and moving them to the trash. |
| `pages:read` | Pages with their blocks and files, versions and comments, and exports. |
| `pages:write` | Creating and changing pages and their blocks, tags and favourites, moving them between folders and to the trash. |
| `sharing` | Who can open guides, pages and folders, who owns guides and pages, share links, and folder approvals. |
| `recordings:write` | Uploading recordings to be made into guides, as the browser extension does. |
| `audit:read` | The workspace's audit log, for its Owners and Admins. The Owners of the server's workspace also get the failed sign-ins that match no account (ADR 0084). |
| `admin` | The workspace's members, invitations and teams, its webhooks, and its redaction settings, for its Owners and Admins. |

Each scope reaches only its own calls (ADR 0084): the guide scopes reach no pages, and the page scopes no guides. Who
can open a page (`/pages/{id}/access`) needs `sharing`, as for guides; exporting pages in bulk needs `pages:read`, and
pages in the trash the page scopes ([the trash](#the-trash-lib-08-adr-0084)). The OpenAPI document names the scope of
each call.

`admin` used to be called `workspace:admin`. A token can still be made with that name, and it counts as `admin`.
Tokens made before pages had scopes of their own reached pages with `guides:read` and `guides:write`; the upgrade gave
them `pages:read` and `pages:write`, so they keep reaching pages. Make new tokens with the page scopes they need.

**The workspace.** Calls work in one workspace. A token that reaches more than one names it in the `X-Nabu-Workspace`
header, by its address (`acme`) or its ID; a token limited to one workspace, and a key, always use theirs.
`GET /api/v1/me` lists the workspaces a token reaches.

**Errors** are [Problem Details](https://www.rfc-editor.org/rfc/rfc9457) (`application/problem+json`). A refused
request (400) names the field in `errors`, for example `{"errors": {"email": ["Enter a valid email address."]}}`. A call
without a valid token answers 401, one the token's scopes or its person's role do not allow 403, and something the token
cannot see 404, whether it exists or not. For a Guest's token, what their role does not allow answers 404 too (USR-07):
they have no guide, page or folder list (`GET /api/v1/guides`, `/api/v1/pages`, `/api/v1/folders`), no search, no
trash and no member list, only the guides and pages shared with them, by their ID.

**Limits.** Each token may make 600 requests a minute (`RateLimiting:ApiTokenPermitLimit` and `ApiTokenWindow`);
beyond that the API answers 429 with a `Retry-After` header in seconds. Some calls have their own limits as well (exports,
bulk actions and recordings, for example).

**Long lists, a page at a time.** `GET /api/v1/guides` and `GET /api/v1/pages` answer one page at a time. Ask for a
page by its number (`page`, from 1, and `pageSize`), or follow a cursor (NFR-03, ADR 0080):

- `GET /api/v1/guides` answers `nextCursor`. Send it back as `cursor`, with the same `sort` and filters, for the guides
  after the last one you got. On the last page, `nextCursor` is null. An answer found by a cursor has `page` 0.
- `GET /api/v1/pages` answers a list, so the cursor comes in the `X-Next-Cursor` header. It is left out on the last page.

A cursor is quick however deep the list goes. A guide added to or removed from the list meanwhile does not move the
next page, as it can with page numbers. Treat the cursor as an opaque string: its contents may change. It works for
every `sort` but `mostviewed`, and not with a `site` address (the guides on that page come first). Those page by number
only, and a cursor with them is refused (400). `total` counts the whole list either way.

**Changes that need to be made in order** carry the item's `rowVersion`: send back the one you last read, and a change
made meanwhile by someone else answers 409 instead of being overwritten.

## The people of a workspace

Owners and Admins, with an `admin` token, manage the people of their workspace as on the Members and Teams
pages, with the same rules and audit log:

| Call | What it does |
|---|---|
| `GET /api/v1/workspace/members` | Members with their role and when they joined (`members`), and deactivated members (`deactivated`). |
| `PUT /api/v1/workspace/members/{userId}/role` with `{"role": "Editor"}` | Changes a role. Only Owners make Owners; a workspace keeps an Owner; nobody changes their own role. |
| `POST /api/v1/workspace/members/{userId}/deactivate` with `{"receiverId": "..."}` | Deactivates someone: they lose access at once, and their guides, pages, folders and personal space go to the receiver. Answers what went. |
| `POST /api/v1/workspace/members/{userId}/reactivate` | Gives a deactivated member their access back, with their role. |
| `POST /api/v1/workspace/members/{userId}/sign-out` | Signs a member out of every browser and browser extension without deactivating them; they can sign in again. Answers `{"sessionsEnded": 2}`. Not for yourself (use the Sessions page); an Admin cannot sign out an Owner. |
| `GET /api/v1/workspace/invitations` | Invitations not yet accepted, revoked or expired. |
| `POST /api/v1/workspace/invitations` with `{"email": "...", "role": "Viewer"}` | Emails an invitation (201). |
| `DELETE /api/v1/workspace/invitations/{invitationId}` | Revokes an invitation. |
| `GET /api/v1/workspace/teams` | Teams with their people. |
| `POST /api/v1/workspace/teams` with `{"name": "Support"}` | Makes a team (201). |
| `PATCH /api/v1/workspace/teams/{teamId}` with `{"name": "..."}`, `DELETE /api/v1/workspace/teams/{teamId}` | Renames or deletes a team. |
| `PUT` and `DELETE /api/v1/workspace/teams/{teamId}/members/{userId}` | Adds someone to a team, or takes them out. |

## The trash (LIB-08, ADR 0084)

Deleting a guide, page or folder moves it to the trash, where it stays for the workspace's retention (30 days unless an
admin changed it). The API does what the **Trash** page does, with its rules: you see, restore and delete forever what
you could manage if it were not deleted (Owners and Admins: everything). Anything else answers 404, as an entry that
does not exist; Guests have no trash at all (404).

| Call | What it does |
|---|---|
| `DELETE /api/v1/pages/{id}`, `DELETE /api/v1/folders/{id}` | Moves the item to the trash. Answers `{"trashEntryId": "..."}`. |
| `DELETE /api/v1/guides/{id}` | The same for a guide. It answers 204 with no body, as it always has; send `Prefer: return=representation` to get `{"trashEntryId": "..."}` (with `Preference-Applied`). |
| `GET /api/v1/trash` | The entries, newest deletion first, 50 at a time: `items`, `nextCursor` (send it back as `cursor`; null on the last page) and `retentionDays`. Each item has its `id`, `itemType` (`Guide`, `Page` or `Folder`), `itemId`, `name`, `deletedUtc`, `purgeUtc` (when it leaves for good), `deletedBy`, and `location`, where it was (null when you may not see that folder). |
| `POST /api/v1/trash/{entryId}/restore` | Brings back everything deleted with the entry, where it was; if that folder is in the trash or gone, into your personal space (`movedToPersonalSpace`). Answers `itemType`, `itemId`, `name` and `folderId`. |
| `DELETE /api/v1/trash/{entryId}` | Deletes everything in the entry forever (204). 409 when a folder still holds items deleted on their own earlier: delete those first. |

The trash needs `guides:read` to list it and `guides:write` to restore or delete. Entries of pages need the page
scopes as well: without `pages:read` they are not listed, and without `pages:write` restoring or deleting one answers 403.

## Versions of guides and pages (ADR 0057, ADR 0074)

People who can edit a guide or a page can list, keep, name, compare and restore its versions. The calls are the same
for both: replace `guides` with `pages` (and the `guides:*` scopes with `pages:*`).

| Call | What it does |
|---|---|
| `GET /api/v1/guides/{id}/versions` | The versions, newest first, with their number, kind, name, who kept them and when. |
| `POST /api/v1/guides/{id}/versions` with `{"name": "Before the audit"}` or `{}` | Keeps the guide as it is now (201). The name is optional; a version kept this way stays for good. |
| `PATCH /api/v1/guides/{id}/versions/{number}` with `{"name": "..."}` | Names a version, which then stays for good. The name is needed here. |
| `GET /api/v1/guides/{id}/versions/{number}/diff?with={other}` | Compares version `number` with version `other`, or with the guide or page now when `with` is left out. |
| `POST /api/v1/guides/{id}/versions/{number}/restore` | Restores a version. The guide or page as it was is kept as a version first. |

**A comparison** answers `number`, `with`, `changed`, the `title` and `description` compared word by word (a page has
no description, so it is always empty), and `rows`: one per step or block, in the newer order, with those that went
where they were. Each row has its `id`, its `change` (`Same`, `Changed`, `Added`, `Removed` or `Moved`), its `kind`
and its `text`, compared word by word. A text is a list of runs, each `{"kind": "Same" | "Added" | "Removed",
"text": "..."}`: join the runs that are not `Added` for the older text, and those that are not `Removed` for the newer.
A row also says whether only its formatting changed (`formattingChanged`) and gives a callout's style on each side
(`beforeStyle`, `afterStyle`). A guide's row adds its step numbers (`beforeNumber`, `afterNumber`) and whether its
screenshot is another file (`imageChanged`) or has other layers (`layersChanged`). A page's row adds `fileChanged`
(another image, video or file) and `contentChanged` (another kind, heading level, guide, guide version or video).
`beforeImage` and `afterImage` link to a screenshot or image that changed, as each side showed it, for the browser of
someone signed in who can edit the item.

**Undoing a screenshot change (ADR 0056).** Replacing a step's screenshot (`POST …/steps/{stepId}/image` with a file)
or removing it (`DELETE …/steps/{stepId}/image`) answers `imageUndo`, a token. Send it back within the hour to
`POST /api/v1/guides/{id}/steps/{stepId}/image/restore` with `{"token": "...", "rowVersion": "..."}` to bring the
screenshot back, with its layers. The answer carries a new `imageUndo` for the screenshot it replaced, to redo. A token
works only for the step it came from. It is refused (400) once it is older than an hour, or when blurs have since been
drawn into that screenshot in a version, or its file is gone.

## Versions and deprecations (ADR 0064)

The full policy is in [api-versioning.md](api-versioning.md). In short:

- The major version is in the address: `/api/v1`. **Version 1 only grows**: new calls, new optional fields in
  requests, new fields in answers and new values of enums. Write clients that ignore fields they do not know and allow
  for enum values they have not seen, and your client keeps working on every later Nabu release with version 1.
- Anything that would break a client waits for version 2, at `/api/v2`. When it comes, version 1 keeps running beside
  it for at least twelve months.
- **Deprecated calls** have a replacement and keep working until version 1 ends. They are marked deprecated in the
  reference, and each answer carries a `Deprecation` header and a `Link` to the replacement; once an end is set, a
  `Sunset` header too. The list of deprecated calls is in [api-versioning.md](api-versioning.md#deprecated-calls).

**What a server can do.** `GET /api/v1/server-info` (no token needed) answers `apiVersion` (1) and `apiMinorVersion`,
which counts what version 1 has gained ([the list](api-versioning.md#what-your-client-should-do)); check it before you
call something newer than the servers you talk to. It also answers `desktopRecorder`: whether this server takes
recordings from the Windows desktop recorder (always true from v1.0; see [desktop-recorder.md](desktop-recorder.md)).

## AI suggestions (ADR 0062)

While AI is on for the server and the guide's workspace, `/api/v1/guides/{id}/ai/suggestions` asks for, lists, accepts
and rejects AI suggestions for a guide the caller can edit; otherwise it answers 404. See [AI help](ai.md#the-api).

## Webhooks (ADR 0065)

A webhook tells another system what happens in a workspace. Owners and Admins add them on **Administration →
Webhooks**, or with `POST /api/v1/workspace/webhooks` (`admin` scope) and `{"name", "url", "events"}`. Each
webhook gets a **signing key** (`whsec_...`), shown once; **New signing key** on its page (or
`POST /api/v1/workspace/webhooks/{id}/secret`) makes another, and for a day each message is signed with both.

| Event | When |
|---|---|
| `guide.created` | A guide is made, in the editor, from a recording or by importing a Scribe export. |
| `guide.updated` | A guide's title, description, language, tags, status or folder change, it comes back from the trash, or its steps change. `data.changes` says which: `title`, `description`, `language`, `tags`, `status`, `folder`, `restored` or `steps`. Steps are announced once editing has paused for 10 minutes, so a burst of edits makes one message. |
| `guide.published` | A guide is published. |
| `guide.deleted` | A guide is moved to the trash. |
| `page.created` | A page is made. |
| `page.updated` | A page's title, tags, status or folder change, it comes back from the trash, or its blocks change. `data.changes` says which: `title`, `tags`, `status`, `folder`, `restored` or `blocks`. Blocks are announced once editing has paused for 10 minutes, as steps are. |
| `page.published` | A page is published. |
| `page.deleted` | A page is moved to the trash. |
| `comment.added` | Someone comments on a guide or a page. |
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

The events of a page have `data.page` in place of `data.guide`, with the same fields (its `url` is the page's). A
`comment.added` also has `data.comment` (`id`, `threadId`, `stepId` on a guide or `blockId` on a page, `text` as plain
text, `url`, `createdUtc`), and a `ping` has `data.webhook` (`id`, `name`). Like the API, these messages only gain
fields within version 1.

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
private network address through except loopback and link-local ones (see [the installation guide](install.md)). A
webhook is refused when it is saved if its host is such an address or a name whose addresses are all such addresses,
and every connection is checked again on the address it is opened to, as DNS can change. Nabu connects directly, not
through a proxy, and does not follow redirects.
