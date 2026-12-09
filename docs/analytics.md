# Analytics: what Nabu records when someone reads a guide

Nabu counts how often guides are read so their owners know which ones are used. Everything is counted on your own
server: there are no scripts, cookies or third-party trackers, and nothing is sent anywhere
([ADR 0063](adr/0063-analytics-readings-privacy-modes-and-daily-counts.md)).

## Choosing what is recorded

Owners and admins choose, for their workspace, under **Administration** › **Settings** › **Analytics**:

| Setting | What is recorded |
|---|---|
| **Count views, without names** (the default) | How many times each guide is read, and by how many different people each day. Nobody is named, and nobody can be followed from one day to the next. |
| **Count views, and name the members who read each guide** | The same, and the people who manage a guide also see which members of the workspace read it, and when. People reading through a link anyone can open are never named. Tell your members before you choose this. |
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

A guide is read when its page opens: in Nabu, through its share link, or inside another site. These are not counted:

- the guide's owner reading it;
- the same person again within half an hour;
- link previews (Slack, Teams, mail scanners), search engines and scripts;
- pages a browser fetches ahead of time, and the editor.

Days run from midnight to midnight UTC. Someone who reads a guide on two days counts as a viewer on each day: Nabu
cannot tell that it is the same person, by design.

## Where to see it

- **A guide's views**: the **Views** button on the guide, for people who can edit it. Views and unique viewers over the
  last 7, 30 or 90 days, a chart of views per day (and the same figures as a table), and, when members are named, who
  read it (for the people who manage the guide).
- **The workspace**: **Administration** › **Analytics**, for owners and admins: views, unique viewers, the guides read,
  and the most and least read guides.
- **The library**: order by **Most viewed**.
- **The API**: `GET /api/v1/guides/{id}/analytics?days=30`.

## How long it is kept

Single readings are kept 90 days (`Analytics__ViewRetentionDays`), so "who read it" goes back that far. The number of
views and viewers on each day is kept as long as the guide.

People can download their own data from their profile; where members are named, its `personal-data.json` lists the
guides they read. Erasing
a person deletes their readings.
