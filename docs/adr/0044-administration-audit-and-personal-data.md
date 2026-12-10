# 44. Administration: the audit log, the dashboard, sharing policies, and people's data

- Status: Accepted; amended 2026-12-10 (ADR 0084: entries about the person in their data; failed sign-ins that match
  no account)
- Date: 2026-12-07
- Requirement: ADM-01, ADM-03, ADM-04, ADM-09
- Builds on: ADR 0022 (domain events), ADR 0023 (the audit database), ADR 0025 (permission model), ADR 0035
  (deactivating members), ADR 0037 (tokens and scopes); gap report design change D10 and question Q4

## Context

Since M1 every audited event has been written to an audit database the application can only append to, with its
personal data (addresses, browsers, names) kept apart in the main database (ADR 0023). Nobody could read it yet.
M10 adds:

- the pages workspace owners and admins need: the log itself, exportable as CSV (ADM-04); a dashboard (ADM-01);
- workspace-wide policies against sharing outside the workspace (ADM-03);
- the tools to export and erase one person's data (ADM-09).

## Decision

### The audit log (ADM-04)

**Who sees what.**

- A workspace's log, at `/w/{slug}/audit`, is for its Owners and Admins. It holds what happened in the workspace.
- It also holds the account events of the people who are, or were, its members: signing in, failed sign-ins,
  password and two-factor changes, tokens. These have no workspace of their own; a workspace's admins need them to
  investigate.
- A person in two workspaces appears in both logs. Another workspace's events never appear.
- *Amended 2026-12-10 (ADR 0084):* failed sign-ins that match no account (an address no account has, an identity a
  sign-in provider vouched for but Nabu refused) have no workspace and no person, so no log showed them. The Owners of
  the server's workspace now read them on the page, in the CSV and through the API: the workspace `Audit:ServerWorkspace`
  names, or else the server's only workspace. With several workspaces and none named, nobody does. A refused provider
  identity now records the address the provider gave, as the entry's personal data.

**What an entry shows.**

- Time (in the reader's time zone), what happened (described in the reader's language, with the event's stable name),
  who, about what, details, and the address and browser.
- Names and emails are read from the main database when the log is shown. The target's name is the one it had then,
  from the entry's personal data.
- Someone who no longer exists, or whose data was erased, reads "Deleted user" with the start of their ID.

**Using it.**

- Filters: dates (whole days in the reader's time zone), person, and a kind of event (sign-in and accounts, members
  and teams, sharing, content, comments, exports, privacy, settings). Pages go by entry ID, newest first.
- CSV download with the same filter, read in batches, is UTF-8 with a byte order mark. Every cell is quoted, and a
  cell that a spreadsheet would run as a formula starts with an apostrophe: titles and names come from people. Each
  download is itself audited (`audit.exported`).
- Security tools read the log at `GET /api/v1/audit` and `/api/v1/audit/csv` with a new token scope, `audit:read`.
  The token's owner must be an Owner or Admin.

**Navigation.** The admin pages (dashboard, members, teams, API keys, tags, redaction, audit log, settings) move into
one Administration menu in the navbar, which would otherwise outgrow narrow screens.

### The dashboard (ADM-01)

- `/w/{slug}/dashboard` shows:
  - members by role (API keys apart), waiting invitations and deactivated members;
  - guides by status and in the trash;
  - the space screenshots take;
  - guides made and recordings in the last 30 days, and open comment threads;
  - who owns the most guides;
  - the latest audit entries.
- Screenshot space counts every stored file the workspace's steps show, kept originals and trashed guides included,
  each file once, as it is stored once (ADR 0027). Renditions and exports can be made again and are not counted.
- Breakdowns are label and number pairs, so no sentence depends on a language's plural rules.

### Sharing policies (ADM-03)

Two switches in the workspace settings, both on for new and upgraded workspaces, both audited.

**Links that anyone can open.**

- Turned off, such links work as links for the workspace's members: a visitor who is not signed in is asked to sign
  in. Images through the link behave the same.
- New links for anyone are refused, the share dialog no longer offers them, and a default of "anyone" becomes
  "members".
- The links are not changed. Turned back on, they work for anyone again.

**Guests** (people from outside, USR-07).

- Turned off, nobody can be invited as a Guest or accept an invitation as one.
- The workspace's Guests lose their access. A named query filter (`GuestsAllowed`) makes a Guest's membership count
  as none wherever memberships are read, as deactivation does (ADR 0035), so the permission service, the current
  workspace, the library, share candidates and every later reader follow without knowing about it.
- Their memberships and grants are kept. Turned back on, everything is as it was.

Exports are not sharing: a person who can read a guide can still export it.

### People's data (ADM-09)

**Export.**

- Anyone downloads their own data from their profile, as one JSON file (since ADR 0075, a zip of that JSON with their
  avatar and the screenshots of their recordings that never became guides):
  - their profile and settings;
  - workspaces and roles;
  - the guides they own (titles and dates; the guides themselves are exported as guides);
  - comments they wrote;
  - notifications and preferences;
  - signed-in devices, tokens (never the secrets) and linked sign-in providers;
  - the audit entries in which they acted, with their addresses and browsers.
  - *Amended 2026-12-10 (ADR 0084):* in a separate list (`auditEntriesAboutThem`), the entries about them that someone
    else or Nabu made (a role changed, removed, deactivated or signed out, two-factor sign-in reset, a sign-in refused on
    their account), saying only whether a workspace's Owner or Admin, someone else, or Nabu made each, never who, and
    without another person's address, browser or ID.
- Each download is audited (`user.data_exported`).

**Erasure: anonymising, not deleting.** The account row stays, because guides, grants, folders, links and the audit
log refer to it.

- The row: the name becomes "Deleted user" with the start of the ID; the email and user name become an address that
  cannot receive mail; the password, the security stamp, two-factor keys, recovery codes, sign-in providers, avatar,
  time zone and culture are cleared; and the account is locked for good.
- Everything that is only the person's is deleted:
  - sessions, tokens, extension authorisations;
  - memberships, team memberships and grants to them;
  - favourites, notifications and notification preferences;
  - recordings that never became guides;
  - invitations to their address.
- Their comments are cleared as a deletion clears them (ADR 0040), so threads still read. A mention of them in
  someone else's comment becomes plain text.
- The audit entries stay, since the audit database cannot be changed (ADR 0023). Their addresses, browsers and target
  names, kept in the main database, are cleared, for the entries in which the person acted and those about them.
  Outbox messages about them that were already delivered are deleted.
- The person's guides and folders must belong to someone else first: deactivation does that, with the admin choosing
  who receives them (ADR 0035). Erasure refuses while the person still owns any, and says so.

**Who erases.**

- A workspace's Owner erases a *deactivated* member who belongs to no other workspace, from the list of deactivated
  members, after typing the person's email to confirm.
- Anyone deletes their own account from their profile, once they own nothing and are not the only Owner of a
  workspace with other members.
- The server's operator erases anyone with `dotnet Nabu.Web.dll user erase <email>`.
- Each erasure is audited (`user.erased`), with no name in it.

### Amendment, December 2026 (WP-5, ADM-09): comments stay, admins download, and erasure in one step

The brief asks to anonymise an erased person's comments to "Deleted user #id", not to clear them. Reviewing ADM-09
against it changed four things.

- **Comments stay.** Erasure no longer clears the person's comments. They keep their text and show the account's new
  name, "Deleted user" with the start of the ID, so threads read as they did. Mentions of the person still become
  plain text, in everyone's comments, theirs included. What they wrote is the workspace's discussion, as their guides
  are its content; anything personal in it is for the workspace's admins to edit or delete, as for any comment.
- **Admins download a member's data.** An Owner or Admin downloads, from the Members page, the zip a member would
  download themselves, for an active or deactivated member they manage (an Admin never an Owner) who belongs to no
  other workspace, since the zip covers every workspace the person belongs to. It needs a recent sign-in, as the
  person's own download does. The operator's command does the rest.
- **The audit entry names who downloaded the data.** `user.data_exported` has the downloader as its actor (none for
  the operator), says by whom (`by`: `self`, `workspace_admin` or `operator`), and, for an admin's download, belongs to
  the workspace, so its log shows it.
- **Deactivate and erase in one step.** In the Deactivate dialog an Owner can also erase the member's data, typing
  their email address to confirm. Everything that would stop the erasure, other than what the deactivation hands
  over, is checked first, so a refusal changes nothing. Then the member is deactivated, their guides, pages and
  personal space go to the person chosen, and their data is erased. Should the erasure still fail after that, the
  member stays deactivated and the page says why.

### Amendment, December 2026 (WP-5, ADM-04): one action, and page templates

- **Filter by one action.** Besides the kind of event, the log is filtered by one action, by its stable name
  (`guide.deleted`): a list on the Audit page, grouped by kind, and `action` in `GET /api/v1/audit` and
  `/api/v1/audit/csv`. The list is read from the events that are audited, so a new audited event can be chosen without
  a list to keep up to date; a unit test checks that each has a description and a kind. A downloaded log records the
  action it was filtered by (`audit.exported`, detail `action`).
- **Page templates.** Saving a page as a workspace template and deleting a template are audited
  (`page_template.saved`, with the page's ID, and `page_template.deleted`), through the outbox in the same transaction
  as the change, like every other audited event.

## Consequences

- A workspace's admins see when its members sign in. That is the point, and the ADR names it so it is a decision.
- Turning guests off is instant and reversible, but every membership query carries one more condition. It is a small
  indexed lookup of the workspace row.
- An erased person still appears in old audit entries by ID, which is what makes an audit log worth having.
- "Deleted user" is stored in English while Nabu ships English only (Q6). A second language shows it as stored until
  names of erased people are displayed through the interface's resources.

*Amended 2026-12-10:* (NFR-08) The dashboard also lists the workspace's background work that failed for good in the
last 30 days (the newest 10): the kind of work in plain words, the guide, folder or recording it was for when the
person looking may see it, when it failed and how often it was tried, with Try again. Only jobs that carry the
workspace (`Jobs.WorkspaceId`: generation, screenshots, exports, automatic versions, publishing a folder's guides,
redaction reviews, event delivery and webhooks) are listed, never another workspace's; the server's own work is the
operator's (`jobs list`). Trying again checks that the person is an Owner or Admin of the workspace and is audited
(`job.retried`).
