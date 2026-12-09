# 64. Public API: the people of a workspace, a reference page, versioning and deprecation

- Status: Accepted; amended 2026-12-09 (`Sunset` once version 1 has an end; `docs/api-versioning.md`)
- Date: 2026-12-08
- Requirement: EXT-01, EXT-02
- Builds on: ADR 0025 (permissions and access), ADR 0035 (deactivation), ADR 0037 (tokens, keys and scopes), ADR 0045
  (recording API v1.1)

## Context

EXT-01 asks for a public REST API, documented with OpenAPI, covering guides, steps, folders, users and sharing; EXT-02
for a versioning and deprecation policy. By v0.5, `/api/v1` covered guides, steps, folders, tags, pages, access,
comments, reviews, exports, recordings and the audit log, with personal access tokens and workspace API keys (ADR 0037)
and an OpenAPI document at `/openapi/v1.json`. Missing were the people of a workspace (members, invitations, teams), a
page to read the document on, and any rule for changing the API without breaking its clients: the browser extension,
which reads `apiMinorVersion` from `/api/v1/server-info` (CAP-25, ADR 0045), and scripts people write.

The four v0.1 sharing calls, `/api/v1/guides/{guideId}/shares`, were replaced by `/access` (ADR 0025) in v0.5 and kept,
so clients written for v0.1 still work. Nothing said what happens to them next.

## Decision

**The people of a workspace (EXT-01).** `/api/v1/workspace/members` lists the members with their role and the
deactivated members; `PUT /{userId}/role` changes a role; `POST /{userId}/deactivate` with `{receiverId}` deactivates
someone and hands over what was theirs (USR-08, ADR 0035), answering what went; `POST /{userId}/reactivate` gives them
their access back. `/api/v1/workspace/invitations` lists, sends (201) and revokes invitations; `/api/v1/workspace/teams`
lists teams with their people, makes (201), renames and deletes them, and adds and removes people. They are for Owners
and Admins, as the Members and Teams pages are, and tokens need the `workspace:admin` scope. API keys cannot use them:
a key's service account is a Viewer or an Editor (ADR 0037). The calls use the services the pages use, so the rules
are the same (only Owners make Owners, a workspace keeps an Owner, nobody changes their own membership) and so is the
audit log. Someone, an invitation or a team of another workspace answers 404, never 403, so ids cannot be probed.
Refusals are Problem Details (RFC 9457) with an error for the field (`errors.role`, `errors.email`, `errors.name`,
`errors.receiverId`).

**A reference page.** `/developers/api` draws the OpenAPI document with Swagger UI, the viewer Swashbuckle serves,
taken from its `swagger-ui-dist` package (Apache-2.0, maintainer's answer Q10): one script and one stylesheet, restored
by LibMan into `wwwroot/lib` and served by Nabu like Bootstrap. Nabu does not need Swashbuckle itself, because ASP.NET
Core writes the document. The page is open to anyone, as the document already was: it lists the calls, not data. Swagger
UI runs under the site's Content Security Policy (`script-src 'self'` with a nonce, no `unsafe-eval`, `style-src
'self'`) without changes. Its online validator is off, because it would send the document to validator.swagger.io; so
Swagger UI fetches nothing but the document. "Try it out" sends requests to this server only, with a token the reader
types in, which is not kept (`persistAuthorization: false`). Swagger UI has light colours only, so it sits on a light
panel in dark mode. The token pages link to it.

The document describes the API: its title, its versioning policy, the bearer scheme for tokens and keys (and that every
call needs one unless it says otherwise), and every call in a group (an OpenAPI tag), checked by a test.

**Versioning (EXT-02).** The major version is in the address, `/api/v1`. Version 1 only grows: new calls, new optional
fields in requests, new fields in answers, and new values of enums. A client must ignore fields it does not know and
allow for enum values it has not seen. Anything else (removing or renaming a field or a call, changing a field's type or
meaning, making an optional field required, a stricter rule for an existing call) waits for version 2, at `/api/v2`,
which will run beside version 1 for at least twelve months from the release that brings it; the release notes and
`docs/upgrading.md` will say when version 1 ends. Security fixes are the exception: a call that leaks data is fixed in
place.

`apiMinorVersion` in `/api/v1/server-info` counts what version 1 has gained, so a client can check before it calls
something new: 1 is recording API v1.1 (ADR 0045); 2 the recording policy and the colour mode in `/me` (ADR 0047, ADR
0049); 3 is v1.0's additions (pages, versions, reviews, analytics, Word and HTML exports, link passwords, expiry and
embeds, members, invitations and teams, webhooks). A server older than the field sends none: read it as 0.

**Deprecation.** A call that has a replacement is marked `deprecated` in the document, with the replacement in its
description, and every answer to it carries `Deprecation: @<time>` (RFC 9745, the day it was deprecated, as a Unix
time) and `Link: <replacement>; rel="successor-version"` (RFC 8288), the replacement's address for the same item. It
keeps working for as long as version 1 does; no `Sunset` header is sent, because no end is set within version 1. The
first deprecated calls are the four `/shares` calls, since 2026-12-08, in favour of `/access`. An endpoint is marked
with `.Deprecated(since, replacement)`, which adds the headers and the document's marks together.

## Consequences

- Admin scripts (provisioning people, leavers, team sync) no longer need the pages. A token's owner must be an Owner or
  an Admin, and the token must have been given `workspace:admin`, which already guards redaction settings and will
  guard webhooks (ADR 0065).
- Swagger UI adds about 2 MB of script, loaded only by the reference page. Its bundled code (React, DOMPurify and
  others) is under MIT, BSD-3-Clause and Apache-2.0 or MPL-2.0 licences, listed in its own licence file shipped next to
  it.
- The policy binds this project: a change that breaks a version 1 client is a bug. Reviewers check new fields are
  optional in requests and only added in answers. The webhooks' payloads (ADR 0065) follow the same rules.
- Clients find out about deprecations from the headers, the document and the upgrading notes; nothing stops working
  until version 2.

## Amendment (2026-12-09): `Sunset`, and `docs/api-versioning.md`

The brief's EXT-02 asks for `docs/api-versioning.md` (no breaking changes within v1, at least six months of
deprecation before a new version) and for `Deprecation` and `Sunset` headers. The policy above meets the first two
(twelve months is more than six) and now has a page of its own, `docs/api-versioning.md`, which `docs/api.md` links
to.

The decision that nothing ends within version 1 stands, so a `Sunset` date for a version 1 call can only be version
1's end. Nabu now sends `Sunset` (RFC 8594, an HTTP date) once there is one: `.Deprecated()` takes an end, which is
`ApiVersions.Version1Sunset` unless given, and while it is set every answer to the call carries `Sunset` and a
`Link` to the policy with `rel="sunset"` (the reference page, `/developers/api`), and the document says from which day
the call may stop working. `Version1Sunset` is empty until the release that brings `/api/v2` sets it, at least twelve
months later; until then no call sends `Sunset`, rather than a date nobody has decided. A unit test checks the header
for a call with an end, and the integration test checks that the `/shares` calls send none while version 1 has no end.
