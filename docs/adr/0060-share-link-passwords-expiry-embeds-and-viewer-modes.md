# 60. Share-link passwords, expiry, embeds and viewer modes

- Status: Accepted
- Date: 2026-12-08
- Requirement: SHR-04, SHR-05, SHR-06, SHR-07, SHR-10, SHR-11
- Builds on: ADR 0014 (signed media addresses), ADR 0044 (sharing policies), ADR 0058 (what readers read)

## Context

A guide has at most one share link (SHR-02), open to its workspace's members or to anyone. Links that leave the
workspace need more control: a password for a link sent by email (SHR-04), a date after which it stops working
(SHR-05), and, when a link has reached the wrong people, a way for an admin to turn off every link at once (SHR-11).
Readers want a guide inside their intranet or help centre (SHR-06), one step at a time or as text only (SHR-07), and
on paper (SHR-10). Until now every Nabu page refused to be framed (`frame-ancestors 'self'`, `X-Frame-Options`).

## Decision

- **A password belongs to the link.** Setting one stores a PBKDF2 hash (ASP.NET Core Identity's password hasher, as
  for accounts) and a new random *stamp*; the password itself is never stored, logged, audited or shown again, and
  the share dialog only says whether the link has one. 8 to 128 characters.
- **Giving the password.** The link's page asks for it before it shows anything of the guide, its title included, and
  the link's image addresses answer 404 until then. For a workspace link the visitor signs in first; members give the
  password too. A right password sets a cookie for that link only (`HttpOnly`, `SameSite=Lax`), sealed with Data
  Protection for 12 hours and holding the link's ID and stamp: a new password (a new stamp) or a removed one ends
  every visitor's access at once, and the link is still checked on every request, so revoking it does too.
- **Guessing.** Every wrong password counts against the link and the client's address on that server (the address as
  the rate limits see it, an IPv6 client by its /64): after 10 from one address within 15 minutes, no password from
  that address is checked for that link until the 15 minutes have passed, while readers elsewhere can still open it.
  After 100 from all addresses together, no password is checked for that link from anyone for the rest of the 15
  minutes, so spreading the guesses over many addresses gets nowhere either. With the per-address limit on link
  requests and the hash's cost, guessing even an 8-character password takes far longer than any link should live.
  *Amended 2026-12-10:* the first version counted per link only, so one visitor's ten guesses kept every real reader
  out; the brief asks for attempts limited "per link and IP".
- **Expiry.** A link can have a time after which it stops working; the share dialog asks for a day and the link works
  to the end of that day in its owner's time zone (`expiresOn`; API clients can give an exact `expiresUtc`). Up to
  ten years ahead. An expired link answers exactly like a revoked one (404, images included), so a link's address says
  nothing about whether it ever existed; its owner sees in the share dialog that it expired, and can extend it.
- **Turning every link off (SHR-11).** The workspace settings page tells admins how many links work and how many anyone
  can open, and turns off, after a question, every link anyone can open or every link of the workspace
  (`POST /api/v1/workspace/share-links/revoke`, `sharing` scope). It is one audited event with the count; links turned
  off cannot be turned back on, and the guides' owners make new ones.
- **Audit.** `link.protection_changed` records that a password was set or removed and the expiry, never the password;
  `link.revoked_all` records the count and whether it was every link or the public ones.
- **Embeds (SHR-06).** Admins list the sites that may show the workspace's guides: origins only
  (`https://intranet.example.com`, `https://*.example.com` for every site under a domain of two labels or more; plain
  `http` only for the computer itself), at most 20, none by default. Only `/embed/{token}` can be framed, and only by
  those sites: its `frame-ancestors` names them and it sends no `X-Frame-Options`; every other page still refuses
  every frame. The embed page has its own small layout (no navigation, no account menu, no antiforgery token, the
  device's colour mode), uses nothing about the visitor, and shows a guide only through a link anyone can open without
  a password: sign-in and password cookies are not sent to a page inside another site (and browsers increasingly block
  such cookies), so for any other link it says the guide cannot be shown there and opens the link in a new tab. The
  share dialog gives the code (`<iframe src=".../embed/{token}" title="...">`) for such a link, and says when no site
  is listed yet. Revoking, expiring or protecting the link ends the embed with it.
- **Viewer modes (SHR-07).** The viewer, share links and embeds show a guide as every step in one list (the default),
  one step at a time, or its text only. The mode is in the address (`?mode=steps`, `?mode=text`), so a link can open
  in it and the switcher works as plain links. Text only sends no screenshot at all. Step by step shows each step and
  callout under its section's heading, with Previous and Next, the arrow and page keys, the position read out ("2 of
  7") and the step in the address (`#step-2`); without scripts every step shows.
- **Printing (SHR-10).** A Print button and a print style sheet: no navigation or buttons, no page break inside a step
  or callout, screenshots scaled to fit a page, every step printed whatever the mode, and lazily loaded screenshots
  loaded before printing. Exports to PDF stay for a file to keep or send.

## Consequences

- A link with a password cannot be opened by tools that only follow links (chat previews, crawlers): intended.
- The wrong-password count is per server process. Behind a load balancer with several servers, the lock is per server;
  the per-address limit still applies on each.
- Cookies are per link, so a visitor who opens many protected links keeps a cookie for each, for at most 12 hours.
- A listed site can show every guide of the workspace whose link anyone can open; listing a site is a workspace-wide
  decision. Guides meant for members only stay out of embeds whatever the list says.
- Browsers enforce the list (`frame-ancestors`); old browsers that only know `X-Frame-Options` let any site frame the
  embed page, which only ever shows what its link shows anyone anyway.
