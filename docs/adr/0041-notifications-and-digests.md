# 41. Notifications, email preferences and daily digests; transferring a guide

- Status: Accepted
- Date: 2026-12-07
- Requirement: COL-06, COL-05, NFR-08 (jobs at a time of day), with COL-01, COL-02, USR-06, USR-08, SEC-08, SEC-15, ADM-04, L10N-01, L10N-06
- Amends: ADR 0037 (the endpoints any token may call)

## Context

COL-06: "an in-app bell (SignalR), plus email that is either immediate or a daily digest, chosen per user and per
notification type. Every email has a 'manage notifications' link. Email goes through the job queue and the existing
IEmailSender (Graph or SMTP)." NFR-08 adds jobs that run at a time of day, such as daily digests in each person's
time zone. COL-05: "Transfer ownership: owner or Admin only; logged."

The schema came first (commit 9feefd4): `Notifications` (one row per person told, with a unique index on the event,
the person and the type) and `NotificationPreferences` (a person's choice for one type; no row means the type's
default). Events already flow through the outbox (ADR 0022); comments and mentions are ADR 0040.

## Decision

**From events to notifications.** A subscriber of the outbox (`NotificationSubscriber`, after the audit log) turns
events into notifications:

| Event | Who is told | Type |
|---|---|---|
| `comment.added` | the people it mentions | Mention |
| | the people in its thread (who started it and who replied in it, deleted comments left out) | Reply |
| | the item's owner (a guide's `OwnerId`) | CommentOnYourItem |
| `comment.edited` | the people it newly mentions | Mention |
| `access.granted` | a person given access they did not have (`PreviousLevel` empty) | AccessGranted |
| `item.ownership_transferred` | the new owner | OwnershipTransferred |

- Each person is told once per event, as the most specific type: a mention before a reply, a reply before a comment
  on their item (`NotificationRules`, pure code with unit tests).
- Nobody is told about what they did themselves. Only people are told: never a deactivated account or an API key's
  service account. A person is told only if they can open the item at that moment (`IPermissionService`, View or
  more); a mention never gives access.
- A team given access is not told, and neither are its members: a team can be large, and its members did not ask.
  A change of level is not told either.
- When an owner or admin gives someone else's guide away, the previous owner gets the Edit access below, and so is
  told "X gave you access to …". When they gave it away themselves, they are told nothing.
- A delivery repeated after a failure makes no second notification: the subscriber skips what the unique index
  already holds, and a second delivery at the same moment fails on the index and looks again.
- A notification stores IDs only (person, workspace, item, comment, who did it). Names, titles and comment text are
  read when it is shown, so they follow renames and nothing personal is copied.

**What a person sees.** Only their own notifications, and only those of workspaces they are an active member of: the
query filters on memberships apply (a deactivated membership is none, ADR 0035; a token limited to one workspace sees
that workspace's, ADR 0037). A workspace that requires two-factor sign-in shows its notifications only once the person
has set it up, as it shows its guides (SEC-03, ADR 0036); the check is part of the same query. Another person's
notification answers 404, as one that does not exist. A notification
about an item the person can no longer open (deleted, or access taken away) stays, but without the item's name, the
comment's text or a link: "Dan mentioned you in a comment on a guide you can no longer open". Links go to
`/guides/{guideId}#comment-{commentId}` for comments (the viewer opens the comment), `/guides/{guideId}` otherwise,
and `/w/{slug}?folder={folderId}` for folders, the folder's address in the library.

**The bell.** In the navbar of every page, outside the collapsing menu so it shows on phones too:

- The unread count is in the page (one counting query per page), with text for screen readers in the button ("3 unread
  notifications"), and changes are read out through a polite live region.
- `/hubs/notifications` (signed-in people only; addressed by user ID like the other hubs) pushes
  `notificationsChanged` with the new count when a notification is made for the person or some are marked read in
  another tab. A page that cannot connect asks for the count every minute, as bulk actions poll. SignalR's script is
  loaded only on pages that have not loaded it for another hub.
- The menu loads the latest 10 when it opens: who did what, on which item, how long ago, unread ones marked, "Mark
  all as read", and a link to the notifications page. Opening one marks it read (a request sent with `keepalive` while
  the browser follows the link) and goes to its item.

**The API** (`/api/v1/notifications`): the list (newest first, `unread=true`, `page` and `pageSize` up to 50), the
unread count, `POST {id}/read`, `POST read-all`, and `GET`/`PUT preferences`. Text is in the person's language.
Notifications are about the person, not a workspace, so any token may call these, as `/me` (`AllowAnyApiScope`); this
amends ADR 0037, which listed `/me` and `/server-info` only.

**The page** `/Account/Notifications` (in the user menu, and linked from every email) lists the notifications a page
of 20 at a time, all or unread only, with "Mark all as read", and the email choices.

**Email choices.** For each type: Immediately, Daily digest or Never, with a sentence saying when it happens.
Mentions and guides given to you are emailed at once by default, the rest in the daily digest. Choosing a type's
default removes the person's own choice, so "no choice" and "the default" are one thing.

**Email at once.** When a notification is made and its type is set to Immediately, a `notification.email` job is
queued in the same transaction. The job looks again before sending: nothing is sent if the notification was emailed
already, if the person can no longer be emailed (an active account with a confirmed address, never a service
account), or if the type is no longer set to Immediately (the digest takes it, or nobody does). A notification about
an item the person can no longer open is not sent. Otherwise one transaction marks it emailed (`EmailedUtc`, only if
still empty) and queues the email through `IEmailQueue`, so `IEmailSender` (Graph or SMTP) sends it with the queue's
retries. Two jobs reaching one notification together send it once.

**The daily digest (NFR-08).** The hourly maintenance runs `NotificationDigestTask`. For each person with
notifications waiting for the digest (not emailed, type set to Daily digest now, from the last 7 days), it works out
where they are (`DigestSchedule`, pure code with unit tests): the digest of a day goes out once `Notifications:DigestHour`
(8 by default) has come on that day in the person's time zone (an hour skipped by a clock change moves to the first
time that exists), and holds what came before that moment. Something that comes later waits for the next day's.
The task queues one `notification.digest` job per person and local day; its ID is a hash of the person and the day,
as the Entra notice does (ADR 0039), so several servers, or several runs in an hour, queue it once. The job lists the
notifications oldest first (at most 50, then "and 3 more"), with each one's time in the person's time zone (the zone
named once), marks them all emailed and queues one email, in one transaction. Ones about items the person can no
longer open are left out of the email but marked too, so they are not looked at every day. Nothing is sent when
nothing is left. Notifications set to Never are never emailed: their `EmailedUtc` stays empty, and the digest never
takes them while their type is set to Never.

**Every email** is rendered in the person's language and time zone, HTML-encoded like the other emails, with a
comment's text as plain text (`MarkdownLite.ToPlainText`, 200 characters, mentions as `@Name`) and a "Manage
notifications" link to `PublicBaseUrl` + `/Account/Notifications`.

**Transferring a guide (COL-05).** `POST /api/v1/guides/{guideId}/owner` with `{ userId }`, and "Transfer ownership"
on the owner's row of the guide's share dialog (a person search limited to who can own it):

- The guide policy (Manage) lets in everyone who manages the guide; the service then allows only its owner and the
  workspace's owners and admins (403 for anyone else; 404 for a guide the caller cannot see, as everywhere). The check
  is made again under the lock, so someone who has just given the guide away cannot give it away again.
- The new owner must be an active member with the Editor role or above: never a Viewer, a Guest, an API key's service
  account or someone deactivated. Giving a guide to its owner changes nothing and succeeds, so a retried request is
  harmless.
- A guide in the previous owner's personal space, or in a folder inside it, moves to the top of the new owner's
  personal space: there, nobody but the previous owner and the admins could see it. A guide anywhere else stays in
  its folder, with the access that comes from it.
- The previous owner keeps Edit through a grant on the guide (no more than their role allows: Comment for a Viewer),
  unless they are an owner or admin of the workspace, who manage everything anyway, or no longer an active member. It
  is written by `GrantService`, so the rules and the `access.granted` event are those of any grant. A grant the new
  owner had on the guide is removed (`access.removed`): an owner needs none, and the share dialog gives none to an
  owner.
- All of it is one transaction under the workspace's folder-tree lock (ADR 0026), with `item.ownership_transferred`
  (audited, with the previous and new owner) and `guide.moved` when the guide moved. The new owner is told, at once by
  email by default. Ownership decides who manages a guide, so a token needs the `sharing` scope. Both routes are in
  the guide IDOR suite.

## Consequences

- Every page of a signed-in person costs one more indexed query (the unread count).
- Notifications are kept until a retention rule or GDPR erasure (ADM-09) removes them. Purging an item from the trash
  does not delete its notifications yet: they then show the item as one the person can no longer open. The purge,
  which owns the item tables (ADR 0024, ADR 0031), should delete them with the item's other rows.
- A digest goes out in the hour after the digest hour, because the maintenance runs hourly. A server that was down at
  the digest hour sends it later that day.
- A change of email choice applies from then on. Switching a type from Never to the daily digest puts the last
  7 days of it in the next digest; switching from the digest to Immediately leaves what was waiting in the bell only.
- People without a confirmed email address, such as some accounts from other sign-in providers, see their
  notifications in the bell and on the page only.
- Email is not held back by a workspace's two-factor requirement: it goes to the person's confirmed address, which
  is a channel of its own.
- Like the other hubs, `/hubs/notifications` is not tied to a workspace: the count it pushes covers every workspace
  the person is an active member of.
- Comment notifications depend on the comment service raising `comment.added` and `comment.edited` with the
  mentioned people (ADR 0040); the subscriber reads the `Comments` table for threads and excerpts.
