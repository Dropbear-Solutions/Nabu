# 84. Security and administration gaps (2): scopes as the brief names them, the trash in the API, live messages checked again, what others did to a person in their data, failed sign-ins that match no account

- Status: Accepted
- Date: 2026-12-10
- Requirement: SEC-08, LIB-08, WP-1 (permissions through one service), ADM-09, ADM-04
- Amends: ADR 0037 (the scopes), ADR 0074 (the guide scopes no longer reach pages), ADR 0031 (the trash in the API),
  ADR 0044 (entries about the person in their data; who reads failed sign-ins that match no account), ADR 0022 (the
  address a sign-in provider gave is recorded)

## Context

An audit of Nabu against its v1 brief found gaps in security and administration. This record collects the decisions
taken to close them, one section each.

**Scopes (SEC-08).** The brief lists the scopes `guides:read`, `guides:write`, `pages:read`, `pages:write` and `admin`.
Nabu called the last one `workspace:admin`. And when pages got scopes of their own (ADR 0074), the guide scopes kept
reaching pages (`ApiScopes.Satisfies`), so that tokens made before then kept working. A person who made a token with
only `guides:read` for a script that reads guides could therefore read every page they can open as well, which is not
what the checkbox says.

**The trash in the API (LIB-08).** Restoring and deleting forever were only handlers of the Trash page; the library's
"Undo" posts to them. Deleting a page or folder through the API answered with a trash entry "which restores it", but no
call took one. Deleting a guide answered 204 with no entry at all.

**Live messages (WP-1).** Every permission check goes through `IPermissionService`. The SignalR hubs push to one
person only, and the export, bulk action and notification jobs check access when they run. But the export hub's message
was built from the export alone: an export that finished after its requester lost the guide (unshared, removed from a
team, the guide deleted) still pushed its file name, which is the guide's title, and its download address.

**People's data (ADM-09).** The download of a person's data held the audit entries in which they acted. The entries
about them that someone else made (an admin changed their role, removed, deactivated or signed them out, the operator
reset their two-factor sign-in, a sign-in on their account was refused) were left out, though erasing them already
covers both kinds.

**Failed sign-ins that match no account (ADM-04).** A password tried with an address no account has, and an identity
that Microsoft or another provider vouched for but Nabu refused (no invitation, an organisation or domain not allowed, an
unverified address), are recorded with no workspace and no person. A workspace's log shows an entry without a workspace
only when its actor or target is one of the workspace's members (ADR 0044), so nobody ever read these: not on the page,
in the CSV or through the API. Yet they are what a password-guessing run against unknown addresses, or a stream of
refused people from one organisation, looks like. And the refused identity was recorded without the address the
provider gave, so even a reader would not have known whom to invite.

## Decision

### Scopes (SEC-08)

- **`admin` is the scope's name.** It is the name listed on the token pages, declared by the endpoints, stored with new
  tokens, named in `WWW-Authenticate` and in the OpenAPI document. `workspace:admin` stays a synonym: a token made with
  it (a script that fills the form, a test) gets `admin`, and a stored value that still holds it reads as `admin`
  (`ApiScopes.Normalize`), so nothing that names the old scope stops working.
- **Each scope reaches only its own calls.** `ApiScopes.Satisfies` is gone: a token has a scope or it does not. The
  guide scopes reach no pages, as the page scopes already reached no guides. Starting a bulk export that names pages now
  needs `pages:read` as well, since exporting reads them.
- **Existing tokens keep what they had, through a data migration.** The forward-only migration
  `AdminScopeAndPageScopesForGuideTokens` rewrites the stored scopes once: `workspace:admin` becomes `admin`, and a
  token with `guides:read` or `guides:write` is given `pages:read` or `pages:write`. Nothing is removed. The table is
  small (one row per token), so it runs inside the migration rather than as a background job. Down puts the old name
  back and leaves the page scopes, which older versions know.
- **The OpenAPI document names each call's scope** as the role name of its bearer security requirement (OpenAPI 3.1
  allows role names for any scheme), and the bearer scheme's description lists every scope with what it allows.

Keeping the synonym only, without the migration, was the other choice for the name. It would have left two spellings
in the database for good, and every place that reads scopes would have to know both. The migration makes the stored
data say what the pages show; the synonym only protects callers. Keeping `Satisfies` for old tokens only (a flag per
token) was the other choice for the guide scopes; giving them the page scopes outright says the same thing in the one
place every check already reads, and a person who wants a token without pages can now untick them.

This tightens what a scope allows, which ADR 0064's versioning policy keeps for a new major version. It is a security
fix, which the policy allows within version 1, and no existing token loses anything: only tokens made after the
upgrade with the guide scopes alone reach less than they would have.

### The trash in the API (LIB-08)

- **`/api/v1/trash`** lists the entries (`GET`, 50 at a time with a cursor, as the page), restores one
  (`POST /{entryId}/restore`) and deletes one forever (`DELETE /{entryId}`). It calls the same `TrashService` methods as
  the page, so the rule is the same: the caller manages the item as if it were not deleted (Owners and Admins: every
  entry). Anything else is 404, as an entry that does not exist. The group needs `LibraryReader`, so Guests get 404
  (USR-07), and the page's restore and "delete forever" handlers now refuse Guests too.
- **Entries of the request's workspace only.** The service's check looked at the item's permission alone, which was
  enough for the page; the API acts in one workspace (`X-Nabu-Workspace`, or the token's own), so a token limited to one
  workspace must not restore an entry of another. Restore and delete now take the workspace and answer 404 for an entry
  of another; the page passes its own.
- **Scopes.** Listing needs `guides:read`, restoring and deleting `guides:write`, as deleting guides and folders does.
  Entries of pages need the page scopes as well: without `pages:read` they are left out of the list, and without
  `pages:write` restoring or deleting one answers 403 with `insufficient_scope`. An endpoint declares one scope, so the
  page scope is checked in the handler, as bulk actions do.
- **Deleting a guide keeps answering 204.** Pages and folders answer `{"trashEntryId"}` with 200; changing a guide's
  204 to 200 with a body changes an answer clients may test for, which ADR 0064 keeps for version 2. A client that wants
  the entry sends `Prefer: return=representation` (RFC 7240) and gets the same body as for pages and folders, with
  `Preference-Applied`. Version 2 can make it the default.
- **"Undo" in the library stays a form post to the page's handler.** It already works without JavaScript and keeps its
  status message and return address; the API would add nothing for it.
- `apiMinorVersion` is 6.

### Live messages checked again (WP-1)

- **The export hub checks access before each message.** `SignalRExportNotifier` asks `IPermissionService` whether the
  requester can still open the guide or page (`FindGuideAsync` and `FindPageAsync`, as the export job and the export
  endpoints do). If not, it pushes only that the export failed, with the job's own words ("You can no longer open this
  guide."), and no file name, download address or expiry. The export's and item's IDs stay, since the page that asked
  matches messages by them and the person already knows them. The stored export is not changed: the endpoints already
  answer 404 to someone without access.
- **The bulk action and notification hubs need no change.** Their messages name no item: a bulk action sends counts,
  what the person chose (folder, tag, person, format) and a dated zip name, and its job checks each item when it reaches
  it; the skipped items' titles come only from the endpoint, which shows a title only while the person can see the
  item. The notification hub sends the unread count, from the same filter as the list.

### What others did to a person, in their data (ADM-09)

- **A list of its own, `auditEntriesAboutThem`,** beside `auditEntries`, which is unchanged: entries whose target is
  the person and whose actor is someone else or nobody. Each has when, the action, the workspace (ID and name) and the
  details. The format stays version 1: a new list is a new field, which readers ignore if they do not know it.
- **Nothing of the other person.** `by` says only `workspace_admin` (someone acting in a workspace, which for actions on
  a member is its Owners and Admins), `someone_else` (outside any workspace) or `nabu` (no one: Nabu itself, the
  operator's commands, a refused sign-in). The actor's ID, name, address and browser are left out; so are details that
  name another person (`receiverUserId` on a deactivation: every key ending in `UserId`). An entry with no actor, such as
  a sign-in refused on their account, has its address and browser, which are of the attempt on their account.
- A failed password on their own account stays in `auditEntries`, where it has always been: it is recorded with them as
  the actor.

### Failed sign-ins that match no account (ADM-04)

- **The Owners of the server's workspace read them.** Such an attempt belongs to no organisation, so it goes to the
  people who run the server. The new setting `Audit:ServerWorkspace` (`Audit__ServerWorkspace`) names their workspace
  by its slug. Left empty, it is the server's only workspace; on a server with several workspaces and none named, nobody
  reads them. This is how a provider's `Workspace` setting already picks the workspace people join (SEC-04).
- **Owners only, not Admins.** These entries hold the client addresses and browsers of people outside the workspace.
  Owners already decide who may run the server's workspace; Admins manage members, not the server.
- **On the page, in the CSV and through the API alike.** `AuditLogService.SeesUnmatchedSignInsAsync` decides, from the
  reader's role in the workspace, and the filter (`AuditFilter.UnmatchedSignIns`) adds the entries with action
  `user.sign_in_failed`, no workspace, no actor and no target. The action, category, date and person filters apply as to
  any entry: the action filter's "Sign-in failed" (`user.sign_in_failed`) shows them with the members' failed sign-ins.
  The page says why they are there; "Who" reads "Someone not signed in" and "About" reads "No account". The dashboard's
  latest entries are unchanged.
- **The address a provider gave is recorded; the address typed still is not.** `UserSignInFailed` gains
  `ProviderEmail`, set when a provider's identity is refused. Nobody typed it, it cannot be a password typed in the
  wrong box, and it tells the Owners whom to invite. It is stored as the entry's target name, which is personal data
  kept in the main database (ADR 0023), never in the audit database. A password tried with an unknown address keeps
  recording only the client address and browser, as ADR 0022 decided: recording the address would help account
  enumeration and could store a password.
- **The provider's address is the person's data.** When someone with that address later has an account, the refused
  attempts under it are in the download of their data (`auditEntriesAboutThem`, `by` `nabu`), and erasing them clears
  the address, client address and browser of those entries, as it does for their other entries.
- **Append-only stays.** Nothing is written to the audit database that was not before, and nothing in it changes; only
  which entries a reader is shown changes.

Showing the attempts to every workspace's Owners was the other choice; on a server that several organisations share,
each would learn of the others' visitors and their addresses. Recording a workspace on each attempt (the provider's
workspace, the tenant's) was also considered: it suits a provider bound to one workspace but not an unknown address
typed at the shared sign-in page, so one rule for all of them is simpler to explain.

## Consequences

- A token made with only the guide scopes reaches no pages. Scripts that make tokens through the form and then read
  pages must tick the page scopes.
- Every token made before the upgrade has the page scopes if it had the guide scopes. The upgrade test
  (`UpgradeFromV05Tests`) holds a v0.5 token and checks it still reads and makes pages and reaches the members API.
- `docs/api.md` and `docs/upgrading.md` describe the scopes; the token pages list `admin`.
- Scripts can empty or restore the trash. A trash entry ID from a deletion is now useful to every client.
- Each export message costs one permission lookup. Exports send about twenty, so this is small beside the export.
- A person learns from their data that an admin acted on them and when, not which admin. The audit log, for its Owners
  and Admins, still says who.
- On a server with one workspace, its Owners now see attempts to sign in from anywhere. A server with several
  workspaces must set `Audit__ServerWorkspace` for anyone to see them; `docs/install.md` says so.
- Erasing a person, or downloading their data, now looks for their address among the target names of the audit
  entries' personal data, which has no index on it. Both are rare, so one scan of that table is acceptable.
