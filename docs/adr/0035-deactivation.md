# 35. Deactivating a member: no access at once, their content to someone else

- Status: Accepted
- Date: 2026-12-07
- Requirement: USR-08 (with USR-03, USR-04, USR-05, USR-06, SEC-09, SEC-16, ADM-04, LIB-03, LIB-08, LIB-09, CAP-08)

## Context

USR-08: "A deactivated user's sessions and tokens are revoked at once. Their content is reassigned to a chosen user,
and the reassignment is logged."

Removing a member (USR-03) deletes the membership and, since ADR 0025, the person's grants and team memberships. It
leaves their guides owned by someone who can no longer reach them, their personal space with nobody to manage it but
the admins, their sessions alive until the next security stamp check (up to five minutes), and their extension tokens
working for other workspaces. A person who leaves an organisation needs more: everything of theirs handed to someone,
access ended everywhere at once, and the account closed when nothing is left. The M6 migration added
`WorkspaceMembers.DeactivatedUtc` and `AspNetUsers.DeactivatedUtc` for this (no other schema).

## Decision

**Who and how.** Owners and Admins deactivate a member from the members page: Deactivate opens a dialog to choose who
receives the content, any active member with the Editor role or above (they become the owner of guides, and a
Viewer's level is capped at Comment); the person deactivating is chosen by default. The rules of every member change
apply: nobody changes their own membership, an Admin never touches an Owner, and a workspace keeps at least one active
owner. The owner count takes a lock on the workspace's memberships until the transaction ends and counts active owners
only, so two owners deactivating each other at once leave one. Deactivated members are listed apart, with Reactivate.

**A deactivated membership is no membership.** An EF Core named query filter, `ActiveMembers`, leaves deactivated rows
out of every query of `WorkspaceMembers`. Every reader therefore treats a deactivated person as someone who is not a
member, without having to remember to, and so will every reader added later:

- the permission service (`IPermissionService`: no role, so no level on anything, whatever grants say), and with it
  the guide policies, the library and search, the folder tree, the trash, media URLs and exports (the export job and
  the download both check access, SEC-15);
- `CurrentWorkspace`, so every page, API call and hub request, by cookie or bearer token, with or without the
  `X-Nabu-Workspace` header, finds no workspace session there; a remembered current workspace falls back to another;
- workspace lists (`/api/v1/me`, the workspace switcher) and member lists;
- share candidates and targets, workspace share links (Workspace access opens for members only), bulk share targets;
- recordings: the upload API (CAP-08) and guide generation, which refuses a person who may no longer record.

Code that must see deactivated rows opts out explicitly with `IncludingDeactivated()`: deactivating and reactivating,
the list of deactivated members, and invitations. SQL written by hand is not filtered: the owner count says
`DeactivatedUtc IS NULL`, and the `INSERT … WHERE NOT EXISTS` of invitations and Microsoft joining (SEC-16) sees
deactivated rows, so neither adds the person again. An invitation sent before the deactivation cannot be accepted
("You were deactivated in this workspace"), and inviting a deactivated member's address is refused with a pointer to
Reactivate. A deactivated member cannot have their role changed or be removed (they are not a member), and Remove is
not offered for them: their content is already handed over, and the deactivated membership is what lets them, and an
account deactivated with it, come back.

**Their content goes to the receiver**, in the same transaction as the deactivation, which holds the workspace's folder
tree lock (ADR 0026):

- *Guides* they own in the workspace, those in the trash included, now belong to the receiver.
- *Their personal space* becomes an ordinary folder named after them, still Restricted, with no owner, and moves with
  everything in it into the receiver's personal space (`FolderService.MoveSubtreeAsync`, which rewrites paths and
  boundaries). Being Restricted, only grants on it or inside it count there, as before: nobody gains access to it
  except the receiver (and the admins, who had it). Grants others hold inside it keep working. Personal spaces are one
  per person and workspace, so the folder stops being one; a reactivated person gets a new, empty personal space on
  first use. If moving it would nest folders more than ten deep, it stays at the top level.
- *Grants that come with their content* go to the receiver, merged with the receiver's own (the higher level wins):
  grants on their personal space and on anything in it (so the receiver reaches Restricted folders inside it), and
  Manage grants on folders they made (ADR 0026: the folder's equivalent of owning a guide). The receiver also gets
  Manage on the moved space itself, whatever was there before.
- *Recordings* whose guide is still being generated pass to the receiver, so the guide is made for the receiver, in
  their personal space, rather than failing.

**What ends** (least privilege; reactivation does not bring it back):

- Every other grant they held there, shares from others included: deleted, as on removal (ADR 0025).
- Their team memberships in the workspace: deleted.
- Pending invitations they sent to the workspace: withdrawn (an invitation lets someone in on the inviter's authority;
  another admin can send it again), each with its `invitation.revoked` event.
- Bulk actions they started there and that are still queued or running: stopped, as the clean-up stops a stuck one
  (failed with the usual message; what was done stays done). They could do nothing more anyway: each guide is checked
  when the job reaches it.
- Exports they asked for are the requester's own files and are not reassigned: a queued one fails when its job checks
  access, a finished one can no longer be downloaded (the download checks access) and is deleted when it expires.
- An upload still in progress from the extension can no longer be completed (the recording API refuses them) and is
  deleted with abandoned uploads after a day.

**What stays**: their favourites (they grant nothing, and come back if the person does), and history: who created,
shared or deleted what, trash entries, share links they made (they keep working for whoever holds them, as before),
the audit log.

**The account.** When the person has no other active membership on the server, their account is deactivated too:

- No sign-in by any means. `NabuSignInManager.CanSignInAsync` refuses a deactivated account, and password sign-in,
  Microsoft sign-in and the extension's authorization and token endpoints all ask it. The sign-in page says why only to
  someone who typed the right password, as it does for an unconfirmed address, and wrong passwords still count towards
  the lockout (SEC-11), so the password cannot be guessed at leisure for when the account comes back. Microsoft sign-in
  says why, since Microsoft has just proved who it is. Refused sign-ins are audited with the reason `deactivated`.
- Sessions end at once. The sign-in cookie's validation checks the account on every request, before the five-minute
  security stamp check, and drops the cookie; pages, the API, media URLs and the SignalR hubs all use it. It costs one
  lookup by primary key per request that carries the cookie. The security stamp changes too, so a session from before
  never comes back after a reactivation: it is signed out at its next security stamp check, within five minutes.
- The extension stops at once. Every OpenIddict authorization and token of the person is revoked in the same
  transaction; authorization entries are checked on every bearer request (SEC-09), so access tokens stop at their next
  use, and refresh tokens are refused.

Someone still active in another workspace keeps their account, sessions and tokens: only this workspace is gone, at
once, through the query filter. (The brief's "sessions and tokens are revoked" is read as: all of them when the
account goes, and in the workspace when only the membership goes.)

**Reactivation** gives the membership back with the role it had, and the account if it was deactivated with it; the
person signs in again, and so does the extension. The content stays with the receiver, who can share it or move it
back; shares and teams do not come back. The same rules apply: Owners and Admins, never on themselves, and an Admin
cannot reactivate an Owner.

**The log.** `member.deactivated` is the reassignment's log: the person as target, who did it, the workspace, and the
details `role`, `receiverUserId`, `guides`, `personalSpaceId`, `folders`, `grantsTransferred`, `grantsRemoved`,
`teamsLeft`, `recordings`, `invitationsWithdrawn` and `account` (`deactivated` or `active`). It is one entry for the
whole reassignment rather than one per guide; the move of the personal space (`folder.moved`), withdrawn invitations
and stopped bulk actions have their own entries. `member.reactivated` records the role and `account` (`reactivated` or
`active`). Both are audited (ADR 0023) and go through the outbox with the change (ADR 0022).

### Amendment, December 2026 (USR-08, SEC-12): open hub connections close

The first version left an open SignalR connection alone (see Consequences). Since then the notification bell (ADR
0041) has a hub too, and a WebSocket can stay open for days. Now a connection closes when the sign-in it was opened
with ends.

- Each server keeps its open hub connections, with the person and the sign-in session (ADR 0038) each was opened
  with (`LiveConnections`).
- When someone's sign-ins end, the code that ended them says so once the change is saved (`ISignInsEnded`):
  deactivating the account, an admin signing them out of every browser, erasing the account, and the person ending
  sessions from their list or by changing their password or two-factor settings. The person's connections whose
  session is gone, or whose account is deactivated, close at once.
- Each minute a sweep checks every open connection the same way, for sign-ins that end otherwise: a session expires,
  or the operator signs someone out from the command line, in another process.
- A page whose connection closes falls back to polling, which is refused like any other request.
- The hubs have no groups and no methods to call: each message goes to one person, about their own exports, bulk
  actions or notifications. So there is no workspace group to check membership of when connecting.

## Consequences

- One indexed query more per request that carries the sign-in cookie.
- A SignalR connection that is already open is not cut: SignalR does not authenticate an open connection again. It
  only ever carries the person's own export and bulk action progress, which ends with the deactivation. (Changed in
  December 2026: open connections now close, see the amendment above.) When the
  account is deactivated, every new connection and every request a page makes is refused; the hubs are not tied to a
  workspace, so someone still active elsewhere can connect, and is told only about their own exports.
- New code that reads memberships is safe by default; code that must see deactivated rows opts out deliberately, and
  hand-written SQL must say `DeactivatedUtc IS NULL` itself.
- A guide's own history does not show its new owner: the `member.deactivated` entry does, with the receiver and counts.
- An account deactivated with its last workspace cannot accept an invitation to another workspace (it cannot sign in);
  reactivating it in a workspace it was deactivated from turns it back on.
- A guide generation already running at the very moment of the deactivation can still finish under the person's name,
  in a new personal space of theirs, where admins see it. Closing that narrow race would need a lock between generation
  and deactivation, which is not worth it.
- No schema change: the columns came with the M6 migration and are empty on upgrade, so nothing changes for anyone.

## Amendment (M7, 2026-12-07): sessions and access tokens

- **Sessions** are kept on the server since ADR 0038. Deactivating an account deletes its sessions in the same
  transaction, so every browser is signed out at once, without waiting for the security stamp check; the check of the
  account on every request stays, as a second line.
- **Personal access tokens** (ADR 0037) are revoked when it happens: those limited to the workspace when someone is
  deactivated in it, all of them when their account is deactivated (and those limited to a workspace when someone is
  removed from it). Like sessions and extension tokens, they do not come back with a reactivation. The details of
  `member.deactivated` gain `tokensRevoked`. Tokens are also refused at use whenever their account is deactivated or
  they are limited to a workspace their person is no longer an active member of.
- **Workspace API keys** belong to the workspace: deactivating the person who made one changes nothing. A key's service
  account is not a member that can be deactivated, reactivated or chosen to receive content.
