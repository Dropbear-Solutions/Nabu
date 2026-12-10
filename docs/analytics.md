# Analytics: what Nabu records when someone reads a guide or a page

Nabu counts how often guides and pages are read so their owners know which ones are used. Everything is counted on
your own server: there are no scripts, cookies or third-party trackers, and nothing is sent anywhere
([ADR 0063](adr/0063-analytics-readings-privacy-modes-and-daily-counts.md)). Pages are counted, kept and shown exactly
as guides are ([ADR 0074](adr/0074-pages-parity.md)); "guide" below means either.

## Choosing what is recorded

Owners and admins choose, for their workspace, under **Administration** › **Settings** › **Analytics**:

| Setting | What is recorded |
|---|---|
| **Count views, without names** (the default) | How many times each guide is read, and by how many different people each day. Nobody is named, and nobody can be followed from one day to the next. |
| **Count views, and name the members who read each guide or page** | The same, and the people who manage a guide also see which members of the workspace read it, and when. People reading through a link anyone can open are never named. Tell your members before you choose this. |
| **Record nothing** | Nothing. Readings recorded so far are deleted; the number of views on each day stays. |

Changing the setting applies to what was recorded before: choosing "without names" takes the names off past readings.

### The server's limit (ANL-06)

The operator can limit what any workspace on the server may record, with `Analytics:MaxMode` (environment variable
`Analytics__MaxMode`):

| Value | Workspaces may choose |
|---|---|
| `Identified` (the default) | any of the three settings |
| `Anonymous` | counts without names, or nothing |
| `Off` | nothing: no reading is recorded anywhere on the server |

A workspace that chose more than the limit runs under the limit, and its settings page shows the limit. What was
recorded beyond it goes at the next hourly clean-up: names come off past readings under `Anonymous`, and every single
reading is deleted under `Off` (the number of views on each day stays). Nabu refuses to start with any other value.

## What counts as a reading

A guide or a page is read when it opens: in Nabu, through its share link, or inside another site. These are not
counted:

- the guide's owner reading it;
- the same person again within half an hour;
- link previews (Slack, Teams, mail scanners), search engines and scripts;
- pages a browser fetches ahead of time, and the editor;
- a page that waits for approval, for someone who sees only that it waits.

Days run from midnight to midnight UTC. Someone who reads a guide on two days counts as a viewer on each day: Nabu
cannot tell that it is the same person, by design.

A reading is counted by the background worker, a moment after the guide or page opens (ADR 0080). Opening it only
writes one small row to the server's outbox. That row never holds the reader's address or browser, and holds their
name only where the workspace names its readers. If the setting changes before the reading is counted, the new
setting applies to it. Counted readings leave the outbox at the next hourly clean-up. A server that runs
`Jobs__WorkerEnabled=false` on every instance counts nothing until a worker runs again; the readings wait in the
outbox.

## Where to see it

- **A guide's or a page's views**: the **Views** button on the guide or page, for people who can edit it. Views and
  unique viewers over the last 7, 30 or 90 days, a chart of views per day (and the same figures as a table), and, when
  members are named, who read it (for the people who manage the guide). For a guide, also how it was shown when it
  was opened: all steps, step by step, or text only (ADR 0080). That count comes from the single readings, so it goes
  back as far as they are kept (below); a reader who switches to another way of showing it within half an hour is not
  counted again.
- **The workspace**: **Administration** › **Analytics**, for owners and admins: views, unique viewers, the guides and
  the pages read, and the most and least read guides and pages, in one list (pages are marked **Page**).
- **The library**: order by **Most viewed**.
- **The API**: `GET /api/v1/guides/{id}/analytics?days=30`, and `GET /api/v1/pages/{id}/analytics?days=30`. A
  guide's answer has `viewerModes`: the views of each way of showing it (`List`, `Slideshow`, `Text`); a page's has
  none.

## How long it is kept

Single readings are kept 90 days (`Analytics__ViewRetentionDays`), so "who read it" goes back that far. The number of
views and viewers on each day is kept as long as the guide.

People can download their own data from their profile; where members are named, its `personal-data.json` lists the
guides (`guidesRead`) and the pages (`pagesRead`) they read. Erasing a person deletes their readings.
