# How Nabu's API changes

This is the versioning and deprecation policy of Nabu's REST API (EXT-02, ADR 0064). It applies to every call under
`/api/v1` and to webhook messages. How to call the API is in [api.md](api.md).

## The rules

1. **No breaking changes within a version.** The major version is in the address: `/api/v1`. Version 1 only grows:
   new calls, new optional fields in requests, new fields in answers, and new values of enums. Webhook messages only
   gain fields too.
2. **Breaking changes wait for a new version.** Removing or renaming a field or a call, changing a field's type or
   meaning, making an optional field required, or a stricter rule for an existing call waits for version 2, at
   `/api/v2`.
3. **A long deprecation period.** When version 2 comes, version 1 keeps running beside it for **at least twelve
   months** from the release that brings it. That is more than the six months the requirements ask for as a minimum.
   The release notes and [the upgrading notes](upgrading.md) say when version 1 ends.
4. **Deprecated calls keep working.** A call with a replacement within version 1 is marked deprecated, and keeps
   working for as long as version 1 does.
5. **Headers say so.** Deprecated calls answer with `Deprecation` and `Link` headers, and with a `Sunset` header once
   an end is set (below).
6. **Security fixes are the exception.** A call that leaks data is fixed in place, even if a client relied on it.

A change that breaks a version 1 client is a bug. Reviewers check that new request fields are optional and that
answers only gain fields.

## What your client should do

- Ignore fields you do not know, and allow for enum values you have not seen. Then your client keeps working on every
  later Nabu release with version 1.
- Read `apiMinorVersion` from `GET /api/v1/server-info` (no token needed) before you call something newer than the
  servers you talk to. A server older than the field sends none: read it as 0.
- Log the `Deprecation` and `Sunset` headers, so you find the calls to move away from before they stop.

| `apiMinorVersion` | Added |
|---|---|
| 0 (or missing) | v0.1 |
| 1 | Recording API v1.1: client step IDs, explicit order, screenshots sent in parts, sources (ADR 0045) |
| 2 | The recording policy (`GET /recordings/policy`) and the colour mode in `GET /me` |
| 3 | v1.0: pages, versions, reviews, analytics, Word and HTML exports, link passwords, expiry and embeds, members, invitations and teams, webhooks |
| 4 | The Windows desktop recorder (ADR 0068): `source: desktop` while the server takes it, the desktop fields and events of event format 2, the `usedApp` step action, `controlNames` in the recording policy and the `ControlName` rule kind; pages as guides (ADR 0074): the `pages:read` and `pages:write` scopes; tags, favourites, moving, access and bulk actions for pages; `GET /pages` a page at a time with filters; callouts, dividers, pinned guides and templates of the workspace; a page status, `/pages/{id}/versions`, `/pages/{id}/reviews`, `/pages/{id}/comments`, `/pages/{id}/owner` and `/pages/{id}/link`; `/pages/{id}/exports` (PDF, Word and HTML), exports in `pageId`, and pages in bulk exports; `/pages/{id}/analytics` and `sort=mostviewed` for pages; the webhook events `page.created`, `page.updated`, `page.published` and `page.deleted`, and `comment.added` for pages |
| 5 | Versions saved without a name (`POST /guides/{id}/versions` and `/pages/{id}/versions` with `{}`) and `/pages/{id}/versions/{number}/diff` (ADR 0057, ADR 0074); `imageUndo` in the answers to replacing or removing a step's screenshot, and `POST /guides/{id}/steps/{stepId}/image/restore` (ADR 0056); `suggestedCrop` in a step's view (ADR 0033); `viewerModes` in a guide's analytics; `cursor` for `GET /guides` and `GET /pages`, with `nextCursor` and the `X-Next-Cursor` header (ADR 0080) |
| 6 | The trash (`GET /trash`, `POST /trash/{entryId}/restore`, `DELETE /trash/{entryId}`) and a deleted guide's trash entry with `Prefer: return=representation` (LIB-08, ADR 0084); `app` for `GET /guides` and `sourceApp` in a guide, the desktop app it was recorded in (LIB-05) |

## The headers

Every answer to a deprecated call carries:

```http
Deprecation: @1796688000
Link: </api/v1/guides/7f6c.../access>; rel="successor-version"
```

- `Deprecation` ([RFC 9745](https://www.rfc-editor.org/rfc/rfc9745)) is the day the call was deprecated, as a Unix
  time (`@` and seconds).
- `Link` ([RFC 8288](https://www.rfc-editor.org/rfc/rfc8288)) with `rel="successor-version"` is the replacement, for
  the same item.

Once a call has an end, its answers also carry:

```http
Sunset: Sat, 01 Jan 2028 00:00:00 GMT
Link: </developers/api>; rel="sunset"; type="text/html"
```

- `Sunset` ([RFC 8594](https://www.rfc-editor.org/rfc/rfc8594)) is the day from which the call may stop answering,
  as an HTTP date.
- `Link` with `rel="sunset"` points to the API reference on your server, which states this policy.

**No call sends `Sunset` yet.** Within version 1 nothing ends: a deprecated call ends with version 1 itself, and
version 1 has no end until version 2 is released. The release that brings version 2 sets version 1's end, at least
twelve months later. From that release on, every deprecated call of version 1 sends `Sunset` with that day.

The reference at `/developers/api` and the OpenAPI document mark deprecated calls, name their replacement, and give
the day they may stop working once there is one.

## Deprecated calls

| Deprecated since | Calls | Use instead | Ends |
|---|---|---|---|
| 2026-12-08 | `GET /api/v1/guides/{guideId}/shares`, `GET /shares/candidates`, `PUT` and `DELETE /shares/{userId}` | `/api/v1/guides/{guideId}/access`, `/access/candidates` and `/access/users/{userId}` | With version 1 (no date yet) |

## For contributors

- Mark a call with `.Deprecated(since, replacement)` (`src/Nabu.Web/Endpoints/ApiDocument.cs`). It adds the headers
  and the marks in the OpenAPI document together. Add the call to the table above.
- When a change adds to version 1, raise `ApiMinorVersion` in `ServerInfoEndpoints.cs` and add a row to the table
  above.
- The release that brings `/api/v2` sets `ApiVersions.Version1Sunset` to version 1's end, at least twelve months
  after that release, and says so in the release notes and `docs/upgrading.md`.
