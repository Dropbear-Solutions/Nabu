# 63. Analytics: readings, privacy modes and daily counts

- Status: Accepted
- Date: 2026-12-08
- Requirement: ANL-01, ANL-02, ANL-03, ANL-06, LIB-06 (most viewed), ANL-07
- Builds on: ADR 0017 (no third-party trackers), ADR 0025 (permissions), ADR 0044 (people's data), ADR 0060 (links and embeds)

## Context

Owners of guides want to know whether they are read (ANL-01), by how many people and, for internal guides, by whom
(ANL-02); admins want the most and least read guides (ANL-03); and the library should sort by "most viewed" (LIB-06).
ANL-06 asks for a privacy setting: anonymous analytics only, or none at all. Nabu sends nothing to anyone else (ANL-07),
so the counting happens on the server, without cookies or scripts. Which employee read which document is personal data;
the GDPR asks for data protection by default (article 25), so the setting's default matters.

## Decision

**What counts as a reading.** The server records a reading when it serves a guide's page: the viewer, the share
link's page and the embed (SHR-02, SHR-06). Not counted: anything but a GET (HEAD, forms sent back), pages fetched
ahead of time (`Sec-Purpose: prefetch` and its older names), link previews, search engines and scripts (known names in
the `User-Agent`, or none at all), the guide's owner, and the same reader again within 30 minutes. API reads, the
editor and pages showing a guide are not readings. A failure to record is logged and never stops anyone reading.

**Telling readers apart, a day at a time.** A reader is a keyed hash (HMAC-SHA-256, cut to 16 bytes) of the
workspace and who they are: their account when signed in, otherwise their address and browser. The key is a random
salt made by the day's first reading and deleted once the day (UTC) is over. So unique viewers are counted per day,
someone coming back the next day counts again, and no one can be followed from one day to the next, nor their address
worked out from a hash. Nothing is stored in the browser.

**Three modes per workspace (ANL-06)**, on the workspace settings page, audited:

- **Anonymous** (the default, for new and upgraded workspaces): views and unique viewers are counted; nobody is named.
- **Named**: also keeps, with each reading, the account of a signed-in member of the workspace (never of someone
  from elsewhere reading a link), so the people who manage a guide see which members read it, and when (ANL-02).
- **Off**: nothing is recorded.

A change applies to what was recorded before: anonymous takes the names off past readings, off deletes them. The
daily counts stay in every case: they name no one.

**Stored.** `GuideViews` holds single readings (guide, workspace, time, reader hash, the member in named mode, where
it was read) for `Analytics:ViewRetentionDays` (90 by default), so "who read it" goes back that far. `GuideViewDays`
(views and unique viewers per guide per UTC day) and `GuideViewTotals` (views since the first reading, and the last)
are kept as long as the guide, and go with it when it is deleted for good. They are updated with the reading, in one
transaction, so reports are current. An hourly task deletes old readings and past days' salts. Readings are not in
the workspace file (EXP-08).

**Reports.** Over the last 7, 30 or 90 days (UTC days, today included):

- a guide's page, for the people who can edit it: views, unique viewers (each day's added up), views since the first
  reading, the last reading, a chart of views per day with the same figures in a table under it; and, in named mode,
  for the people who manage the guide, the members who read it with their last reading;
- the workspace's Analytics page, for Owners and Admins: views, unique viewers, guides read, the chart, and the ten
  most and ten least read guides (the trash left out; archived guides left out of the least read);
- `GET /api/v1/guides/{id}/analytics?days=` (Edit, `guides:read`), the same as the guide's page;
- the library's "Most viewed" order (`sort=mostviewed`), by views since the first reading.

The chart is Chart.js (MIT, served from the server like every library, ADR 0007): one series in the theme's primary
colour (checked at 3:1 or more on the light and dark backgrounds), thin columns on one baseline, a hairline grid, a
tooltip over each day, no animation for people who ask for reduced motion. It is described in words for screen
readers, and the table under it holds every figure.

**People's data (ADM-09).** A person's data includes the guides they read where readers are named; erasing them
deletes those readings.

## Consequences

- Counts start at the upgrade: nothing was recorded before.
- "Unique viewers" over a period is the sum of each day's: the honest number when readers cannot be followed across
  days. The reports say so.
- Anonymous counting still uses addresses for a moment, to make the day's hash; they are never stored.
- Readers behind one address with the same browser (an office behind one proxy) count as one viewer that day when
  they are not signed in; signed-in readers are told apart by their accounts.
- The robots list is a heuristic: a script that calls itself a browser is counted.
- Named mode is a decision for each workspace's admins, who should tell their members; the settings page says so.

## Amendment (ADR 0080, 2026-12-10): readings go through the outbox

Guide and page requests no longer write the reading, its day's count and the total. WP-1.2 says one dispatcher feeds
the audit log, notifications, webhooks and analytics from the outbox (ADR 0022), and nothing writes to those four
directly. Analytics was the one exception.

- **The request decides, the subscriber writes.** The request still filters prefetches, robots and the owner. It reads
  the workspace's mode (capped by `Analytics:MaxMode`) and, under Off, stops there: nothing is written anywhere. Then
  it makes the day's hash and skips a repeat already counted. It names the reader only in named mode, and only for a
  member. It then writes one small outbox row, `item.viewed`: the item, the time, the hash, the member (named mode
  only), where it was read and how a guide was shown.
- **Nothing about the request.** `item.viewed` is an `IAnonymousEvent`: its outbox row keeps no actor, address or
  browser, unlike other events. The address and browser are used for the hash in the request and never leave it.
- **One writer.** `AnalyticsSubscriber` writes the reading, the day and the total in one transaction, once. Each
  reading keeps its message's ID (`EventId`, unique where set), so a message delivered twice counts once. The same
  reader within 30 minutes either side counts once, whichever message is delivered first, under range locks, so two
  workers at once cannot both count it. The subscriber applies the workspace's mode as it is at delivery: a workspace
  that stopped naming readers gets the reading without the name; one that turned analytics off gets nothing.
- **Nothing left behind.** The hourly analytics clean-up deletes `item.viewed` messages once delivered; changing the
  mode to Anonymous or Off deletes the workspace's delivered ones at once. Undelivered messages are counted under the
  new mode when they are delivered.
- **Consequences.** Counts appear a moment after the read, when the job worker runs (at once on a normal server).
  Each counted reading adds one outbox row and one job until it is delivered. "Reports are current" in the original
  decision now means "current within seconds".
