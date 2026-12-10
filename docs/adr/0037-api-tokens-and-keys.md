# 37. Personal access tokens and workspace API keys

- Status: Accepted; amended 2026-12-10 (ADR 0084: the scopes as the brief names them)
- Date: 2026-12-07
- Requirement: SEC-08 (with SEC-11, USR-03, USR-08, ADM-04, EXT-01)
- Amends: ADR 0010 (the policy scheme that routes `/api` bearer calls), ADR 0025 (who can be given access), ADR 0035
  (what deactivation ends)

## Context

SEC-08 asks for personal access tokens and API keys with scopes. Until now the only bearer tokens were the browser
extension's (OpenIddict, ADR 0010), which act as their person with everything the person can do, live 15 minutes and
need an interactive sign-in. Scripts, integrations and other systems need long-lived credentials that can be limited
to what they are for, listed, and revoked; and an organisation needs credentials that belong to a workspace and keep
working when the person who made them leaves. The schema came first (commit 60a6357): `ApiTokens` (kind, user,
optional workspace, name, prefix, SHA-256 hash, scopes, dates) and `AspNetUsers.IsServiceAccount`.

## Decision

**Tokens.** A token is `nabu_pat_` (personal) or `nabu_key_` (workspace key) followed by 43 base64url characters
from 32 random bytes. The prefix lets secret scanners find leaked tokens and lets people tell the two apart. Only the
SHA-256 of the whole token is stored (a unique index finds it); `Prefix` keeps its first 13 characters
(`nabu_pat_AbCd`) for lists. A token is shown once, in the page that answers the form that made it, with a copy
button; that page is never cached (`no-store`), and the token is never put in an address, in `TempData`, in a log or
in the audit log.

**Scopes**, one list (`ApiScopes`) for the pages, the checks and the endpoints:

| Scope | Allows |
|---|---|
| `guides:read` | the library and search, folders and tags, guides with their steps and images, exports, the status of bulk actions |
| `guides:write` | creating and changing guides, steps, folders, tags and favourites; moving them, and to the trash |
| `sharing` | who can open a guide or folder (the `/shares` and `/access` routes), share links, making a folder Restricted or open |
| `recordings:write` | the recording upload API the extension uses |

Every endpoint under `/api` declares the scope a token needs (`RequireApiScope`), or that any token may call it
(`AllowAnyApiScope`: `/me` and `/server-info` only). A middleware after authentication and the rate limits, before
authorisation, answers 403 with `WWW-Authenticate: Bearer error="insufficient_scope"` when a token lacks the scope,
and also when an endpoint declares none, so a forgotten declaration fails closed; a test enumerates every `/api`
endpoint and fails when one declares nothing. Two endpoints need more for part of what they do, and check it
themselves: starting a bulk action needs `guides:write` to move, tag or delete and `sharing` to share or unshare
(exporting only reads); changing whether a folder is Restricted needs `sharing`. Scopes only narrow: a token never does
more than its person (or its key's role and access) may. The sign-in cookie and the extension's tokens are not limited
by scopes.

*Amended 2026-12-10 (ADR 0084):* the scopes are those the brief lists, each reaching only its own calls. Pages have
`pages:read` and `pages:write` (ADR 0074), which the guide scopes no longer reach, and the workspace's administration
scope is `admin` (it was `workspace:admin`, still accepted as a synonym). A data migration gave existing tokens the page
scopes where they had the guide scopes, and renamed the stored admin scope. The OpenAPI document names each call's scope.

**Images.** The image addresses in a guide (`/media/…`, ADR 0027) are signed for a person and open only with that
person's sign-in cookie, and tokens do not open them (below). API clients read a step's image from
`GET /api/v1/guides/{guideId}/steps/{stepId}/image?w=…` instead (`guides:read`, guide View): the flattened rendition,
blur baked in (PRV-02), streamed, never cached by shared caches. It is in the guide IDOR suite.

**Authentication.** A scheme of its own (`ApiToken`). The default policy scheme (ADR 0010) sends a request to it when
the path is under `/api` and its bearer token starts with `nabu_pat_` or `nabu_key_`; other bearer tokens still go to
OpenIddict validation, everything else to the cookie. So tokens never open pages, hubs or `/media`: there they are not
even read, and the request is a visitor's. One query by hash finds the token with its account and, for a token limited
to a workspace, whether the account is an active member there. It is refused (401, `error="invalid_token"`) when it is
malformed or unknown, revoked, expired, its account is deactivated (`DeactivatedUtc`), its kind and account do not
match (a key's account must be a service account, a personal token's must not), or it is limited to a workspace its
account is no longer an active member of (a key always is: a key whose service account has no active membership is
refused). The reason is logged with the token's ID, never the token. `LastUsedUtc` is written at most once a minute
per token, by one conditional update, so several requests at once write it once. Calls with a token need no
antiforgery token: they carry no ambient credentials (SEC-14).

**One workspace.** A personal token can be limited to one workspace; a key always is. The handler limits the request's
database context to that workspace (`NabuDbContext.LimitMembershipsTo`), and a named query filter on
`WorkspaceMembers` (`TokenWorkspace`, next to `ActiveMembers` of ADR 0035) leaves every other workspace's memberships
out of every query of the request. The current workspace, the permission service, recordings and `/me` then treat the
person as a member of that workspace only, without each having to remember: a request naming another workspace gets
403 (`X-Nabu-Workspace`), an item of another workspace does not exist (404, as SEC-15 requires).

**Personal access tokens** act as their person. People make them on `/Account/Tokens` (in the user menu) with a name,
scopes, a lifetime of 30, 90, 180 or 365 days and optionally one of their workspaces, list them (name, prefix, scopes,
workspace, created, expires, last used, state) and revoke them. A person has at most 20 working tokens, counted under
a lock so two requests at once cannot both pass. Another person's token, or a key, answers 404. A password change does
not revoke them: a token is a credential of its own, listed and revoked on its page.

**Workspace API keys** belong to a workspace. Owners and admins make them on `/w/{slug}/apikeys` (in the navbar next
to Teams) with a name, a role (Viewer or Editor), scopes and a lifetime or none, and revoke or delete them; the person
who made one leaving changes nothing. Each key has its own **service account**: a `NabuUser` with `IsServiceAccount`,
the key's name as display name, a user name that is not an email address (`nabu-api-key-{id}`), no email, password or
external login, the creator's culture and time zone, and a membership of the key's workspace with the role chosen. The
key authenticates as that account, so roles, grants, ownership of what it makes and the audit log work as for anyone.
A guide it makes without naming a folder goes to its own personal space, which only it and the admins see (ADR 0025).

- *Never signs in*: `NabuSignInManager.CanSignInAsync` refuses service accounts, so no sign-in page, Microsoft
  sign-in or extension sign-in accepts one, whatever else is true of it.
- *Never emailed*: it has no email address. Every query that picks recipients needs a confirmed address (password
  reset, the credential-expiry notice) or uses one somebody typed (invitations); password reset also skips service
  accounts by name.
- *Never an owner, never a person*: its role is Viewer or Editor, fixed at creation. It is left out of the members
  list (and so of who can receive a deactivated member's content), of the deactivated members, and of the Teams page's
  people; changing its role, removing or deactivating it from the members page, or adding it to a team, is refused as
  for someone who is not a member. It cannot be invited: invitations are by email address.
- *Can be given access*, so a key can read a Restricted folder: the share dialogs' people search (`GrantService`)
  offers it and the access lists show it, both marked as an API key (`isApiKey`; the dialog shows a key icon and
  "API key · Viewer"). The older `/shares` routes and bulk sharing stay for people and do not offer it.
- *Revoking* a key stops it at once; its membership and access stay, and it is listed as revoked. *Deleting* it removes
  the key, its membership, the access it was given and any team membership, in one transaction. The service account
  stays, without a membership, so what the key made keeps an owner and its history: owners and admins manage it, as
  they do a removed member's.

**Deactivation and leaving (USR-08, USR-03).** Tokens are both revoked when it happens and refused at use. Deactivating
someone in a workspace revokes their personal tokens limited to it; when that deactivates their account, all their
personal tokens; removing a member revokes their tokens limited to the workspace. Revoked, they show as such on the
person's page and never work again, even after a reactivation or a new invitation: like the extension's tokens and the
sessions (ADR 0035 and 0038), what deactivation ends does not come back. The checks at use (account deactivated, no
active membership of the token's workspace) are the second line, and cover anything changed another way.
`member.deactivated` records how many were revoked (`tokensRevoked`). Keys belong to the workspace and are not touched.

**Audit (ADM-04).** `token.created` (scopes, expiry day; the event's workspace is the one the token is limited to),
`token.revoked`, `api_key.created` (service account, role, scopes, expiry or `never`), `api_key.revoked` and
`api_key.deleted` (service account). The target's name is the token's name (personal data, kept outside the audit
database, ADR 0023); no event holds a token or any part of one.

**Rate limit (SEC-11).** The rate limiter's global limiter counts every request made with a token or key, of any
method, per token: `RateLimiting:ApiTokenPermitLimit` (600) per `RateLimiting:ApiTokenWindow` (one minute), then 429
with `Retry-After`. The endpoints' own policies (uploads, exports, bulk actions, recording) apply as well. Requests
with the cookie or the extension's tokens are not counted per token.

## Amendment (2026-12-09): Admin keys

A key could only be a Viewer or an Editor, so the `workspace:admin` and `audit:read` scopes, which need an Owner or an
Admin, never worked for a key: a security tool could not collect the audit log without a person's token. Owners and
Admins can now make a key with the role **Admin** too, never Owner and never above their own role. The scopes still
decide what it reaches: an Admin key with only `guides:read` reads guides, nothing more. Hiding the admin scopes for
keys was the other choice; it would have left integrations such as audit collection tied to a person. An Admin key is
still never a person: it is left out of the members list, cannot make Owners (only an Owner can), and the audit log
names it as the actor. The rest of this record stands; where it says a key's role is "Viewer or Editor", read "Viewer,
Editor or Admin".

## Consequences

- API clients send `Authorization: Bearer nabu_pat_…` or `nabu_key_…` to `/api`; a copy of the database reveals no
  working token.
- A request with a token costs one indexed query, and one update at most once a minute.
- The audit log names the person, or the key's service account, as the actor; it does not say which of their tokens
  was used. The outbox keeps the client's address and user agent with each event, as for every request.
- A key that never expires keeps working until it is revoked; the keys page shows when each was last used.
- Rate limits are counted in memory on each server, like the other limits: several servers allow that many times the
  limit.
- A new `/api` endpoint must declare its scope, or tokens are refused on it and the scope test fails.
- Deleted keys leave service accounts with no membership, which nothing lists; GDPR tooling (ADM-09) can treat them as
  it treats removed members.
