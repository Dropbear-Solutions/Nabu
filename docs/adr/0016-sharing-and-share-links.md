# 16. Sharing with people and share links

- Status: Accepted
- Date: 2026-12-06
- Requirement: SHR-01, SHR-02, ADM-02, SEC-11, SEC-15, PRV-02

## Context

Guides are private to their owner by default (ADR 0003). People need to share one with colleagues, either to read
or to edit (SHR-01), and to send a link: to workspace members, or to anyone at all (SHR-02). The default for a new
link is a workspace setting (ADM-02). A shared guide must still never reveal a blurred region (PRV-02), and links
open without the guide policy that guards every other guide route (ADR 0011).

## Decision

**Who shares.** Only people with Manage permission share a guide: its owner (if their role still lets them
record), and workspace owners and admins. People with a share, even an Edit share, cannot share further. The
share dialog is on the viewer and the editor, and only for them.

**Shares with people.** A share goes to a member of the guide's workspace, with View or Edit. The member's role
caps it: a Viewer can only be given View. The guide's owner and the workspace's admins and owners already have
the guide, so they are refused with a reason rather than given a share that changes nothing. A share is written
with one `MERGE` statement, so two people sharing at once cannot collide. Removing a member removes their shares
in that workspace, so someone who rejoins starts with none. Changing a role keeps shares: the role caps them when
they are read (ADR 0011). The dialog suggests members by name or email: at most 10, never anyone outside the
workspace, and the text is matched literally (EF Core escapes `LIKE` wildcards). No email is sent when a guide is
shared; notifications are COL-06 (v1). The guide shows up in the person's library as "Shared with you".

**One link per guide.** A guide has at most one active link, enforced by a filtered unique index
(`IX_ShareLinks_GuideId_Active`). So "Revoke" in the dialog really ends link access, and two clicks on "Create
link" cannot leave a second link behind: a request that loses the race returns the winner's link. The link's
access can be changed in place. A revoked link stays revoked; a new link gets a new token.

**Tokens.** A token is 32 random bytes in base64url (43 characters), the same scheme as invitations
(`SecretTokens`). Look-ups use its SHA-256 hash, so a copy of the database holds no working links. The token is
also stored encrypted with Data Protection (purpose `Nabu.ShareLinks.v1`), so people who manage the guide can copy
the link again. If the key ring is ever lost, the dialog says the link can no longer be shown, but it still works:
revoke it and create a new one. Links are built from `PublicBaseUrl` as `/s/{token}`.

**Opening a link.** `/s/{token}` is checked on every request. An "anyone" link opens without signing in. A
workspace link sends a visitor who is not signed in to the sign-in page and back. It opens for any member of the
guide's workspace, shared with or not, and answers 404 to everyone else. An unknown, malformed or revoked token,
or a deleted guide, all answer the same 404 page. The page reuses the viewer's content (ADR 0014) and is marked
`no-store`, with `noindex, nofollow` in a header and a meta tag. Its images use
`/s/{token}/steps/{stepId}/image`, which checks the link again. That address redirects to a `/media` URL signed
for the link's audience (ADR 0011), so revoking the link stops images already handed out. Images are always the
flattened ones with the blur burnt in: a link never reaches an original screenshot. A visitor who can also open
the guide in Nabu gets an "Open in Nabu" button.

**Keeping tokens out of the way.** `Referrer-Policy: same-origin` (already site-wide) keeps the token out of the
`Referer` header when a reader follows a link in a guide to another site. Request paths are not logged at the
default level (`Microsoft.AspNetCore: Warning`), and the service logs link IDs, never tokens; a test checks the
captured logs. Share-link pages and images are rate-limited per client address, or per user when signed in
(`RateLimiting:ShareLinkPermitLimit`, default 600 a minute). No sign-in stands in front of them, and a 256-bit
token cannot be guessed anyway.

**Draft guides.** The guide's status (Draft or Published) is informational in v0.1: shares and links work for
either. Review before publishing is COL-04 (v1).

## Consequences

- Anyone who has an "anyone" link can read the guide until it is revoked. The dialog says so next to the setting.
  Workspace admins can revoke any guide's link; a one-click "revoke all links" is SHR-11 (v1).
- A workspace link lets every member of the workspace read the guide, including members it is not shared with.
  That is the point of the setting, and the dialog says so.
- Losing the Data Protection key ring makes existing links impossible to copy again, but they keep working.
