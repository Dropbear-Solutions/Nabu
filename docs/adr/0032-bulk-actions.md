# 32. Bulk actions as jobs with live progress

- Status: Accepted
- Date: 2026-12-07
- Requirement: LIB-09 (with LIB-03, LIB-04, LIB-08, SHR-01, EXP-01, EXP-02, EXP-09, ADM-04, L10N-01, SEC-11, SEC-15)

## Context

LIB-09 asks for bulk actions in the library: move, tag, delete, change permissions and export many guides at once. A
loop inside a web request is not enough:

- A selection can hold hundreds of guides. Moving them takes longer than a request should, and an export takes
  seconds per guide (a PDF is printed with Chromium).
- The work can stop part-way (a deploy, a crash). It must then neither do a guide twice nor leave one out.
- Permissions can change between asking and doing, and a selection can include guides the person may only read. The
  outcome must say what was skipped and why, without revealing anything about guides the person cannot see.
- Every change must be audited as the single action is (ADR 0022, ADR 0023).

## Decision

**One request, one job.** `POST /api/v1/bulk-actions` takes the action, what it needs and up to 500 guide IDs. It
stores a `BulkActions` row and one `BulkActionItems` row per guide, in the order given (repeats dropped), queues a
`library.bulk-action` job and answers 202 with the status address. What the action is given is checked at once, so a
mistake is reported immediately rather than as 500 skipped guides: the folder (one the person sees and may add guides
to), the tag (a valid name; Viewers cannot make new tags), the person to share with (a member of the workspace) and
the format (PDF only when the server prints PDFs).

**The same commands, checked when the job gets there.** The job does each guide in a dependency-injection scope of its
own, as the person who asked, with the commands the single actions use: `FolderCommands.MoveGuideAsync`,
`TagService.AddGuideTagAsync`, `TrashService.DeleteGuideAsync`, `GuideSharingService.ShareAsync` and `UnshareAsync`,
and the export job's `WriteFileAsync`. The guide and the person's level on it are loaded with
`IPermissionService.FindGuideAsync` when the guide's turn comes, never when the action was asked for: someone who lost
access in between gets nothing done, and someone who gained it gets it done. A guide in another workspace, or one the
person cannot see, is "not found". Each command raises its own events, as if the person had done it by hand
(`guide.moved`, `guide.deleted`, `share.created`, `share.removed`, `guide.updated`); each guide in a bulk export is
audited as `export.requested`, with the bulk action's ID as the export ID. An unexpected error on one guide skips that
guide, so one bad guide does not hold up the others.

**Batches and a cursor.** A run does at most 50 guides or works for two minutes, whichever comes first (and always at
least one guide). It then queues the next run and stops, so no run outlives the job's lease (ten minutes) and other
jobs get their turn. The cursor is `BulkActions.Position`. Each guide's outcome is saved with the cursor, in one
transaction, as soon as its command returns, even while the job is being stopped. A run stopped part-way is claimed
again once its lease runs out and resumes after the last guide it finished. The payload carries the cursor the run was
queued with, and only the run whose cursor is the action's `BatchStart` may work on it: a run delivered again after it
had queued its successor does nothing, so two runs never work on one action.

A command and the saving of its outcome are two transactions, because the commands commit on their own. If the server
dies between the two, that one guide is done again when the job resumes. The commands are idempotent: moving a guide
into the folder it is in, adding a tag it has, sharing at the level it has and removing a share it lacks change
nothing. A deleted guide is in the trash, so it would be "not found": a guide the person moved to the trash since the
action started counts as done. At worst, one guide's export is written twice.

**The report.** `GET /api/v1/bulk-actions/{id}` gives the status, the counts (`total`, `processed`, `done`, `skipped`)
and every guide skipped so far, in the order asked, with why. The reason is the command's own refusal, written in the
person's language when the guide was processed: the commands answer with finished sentences, some naming a person,
which cannot be translated later. A guide's title is shown only while the person can still see the guide, checked
when the report is read. A guide they cannot see (any more) is shown as "not found", in the reader's language, with no
title, whatever happened to it. So the report never tells anyone anything about a guide they cannot see.

**Progress.** The job pushes `bulkActionUpdated` messages through a hub of its own, `/hubs/bulk-actions`: when it
starts, after each guide (about one per percent for large actions, so at most about 100), and when it finishes. They go
only to the person who asked, on every page they have open, in their profile's language, as export progress does (ADR
0017). A message is the status without the skipped guides: a page fetches the report once the action finishes, and
polls the status when it cannot connect. `GET /api/v1/bulk-actions` lists the person's bulk actions of the last day,
so a page opened while one runs can pick up its progress. The hub is separate from `/hubs/exports` so that the export menu keeps working
unchanged and the library page needs to know nothing about single exports. A generic job-progress hub can replace both
later.

**Bulk export.** Each guide's export is written as a single export would be, by the same exporters, with flattened
images only (PRV-02), and stored as a part under `exports/bulk/{id}/`. When every guide is done, a run of its own packs
the parts into one zip, in the order asked:

- Markdown: each guide's export unpacked into a folder of its own (`Title/guide.md`, `Title/images/step-001.png`), so
  every guide reads correctly once the zip is unpacked.
- Nabu guide file: each guide as `Title.nabu.zip`, unchanged, ready to import.
- PDF: each guide as `Title.pdf`. PDFs are printed one guide at a time by the same exporter, within its limit of
  concurrent PDFs and its timeout. A server that cannot print fails the whole bulk action with the single export's
  message.

Names come from titles, as single exports' do, and are made unique whatever their case (`Title (2)`). The zip is
named after the day and the format (`Guides 2026-12-07 (Markdown).zip`) and is kept like an export: for a day, and
downloaded (`GET .../file`, `Cache-Control: no-store`, sandboxed) only by the person who asked. As for a single export
(SEC-15), it is served only while they can still read every guide in it; otherwise the download answers 404 and the
status offers none. The parts are deleted once the zip is made.

**Only the requester.** A bulk action belongs to the person who started it, in the workspace they started it in. Every
route with a `{bulkActionId}` answers 404 to anyone else, workspace owners and admins included, exactly as for a bulk
action that does not exist (`BulkActionIdorTests`). An admin needs nothing from it: the audit log has every change.

**Limits.**

- At most 500 guides per bulk action (`BulkAction.MaxGuides`).
- One bulk action waiting or running per person. A filtered unique index keeps it, so two requests at the same moment
  cannot both start one; the second gets 429.
- At most 20 bulk actions started per person in 10 minutes (rate limiter `bulk-action`:
  `RateLimiting:BulkActionPermitLimit` and `RateLimiting:BulkActionWindow`).
- A run does at most 50 guides, or works for two minutes.

**Finishing and housekeeping.** A finished bulk action, completed or failed, raises one audited `bulk.finished` event
in the transaction that finishes it, with its action, status and counts, and what it was given without names
(`folderId`, `userId`, `teamId`, `permission`, `level`, `format`). The bulk action, its report and its zip are kept for a day
(`BulkAction.Lifetime`, as exports). The hourly `BulkActionCleanupTask` then deletes them. It also fails bulk actions
that have made no progress for an hour (their job died without saying why), which frees the person to start another,
and deletes the parts they left. The storage sweep treats the zip and the parts as in use while a row names them.

**"Change permissions" in this release.** A bulk permission change shares the selected guides with one person, with
View or Edit, or stops sharing them with that person. The share dialog's rules apply (SHR-01): only guides the person
manages; a Viewer gets View at most; a guide's owner and workspace admins cannot be given a share. Grants to teams and
permissions on folders (ADR 0025) get their screens in a later milestone; they will become further kinds of bulk
action on the same job.

**Amendment, December 2026 (LIB-09, USR-05, USR-06): access for people and teams, on guides, pages and folders.** Two
further kinds of bulk action do what the access dialog does, item by item, on the same job:

- `GiveAccess` gives one person (`userId`) or one team (`teamId`) a level (`level`: View, Comment, Edit or Manage) on
  each item, or changes the level they were given there. `RemoveAccess` takes away what they were given there; access
  reaching them from elsewhere stays.
- They take guides, pages and folders (`folderIds`, after the pages). No other action takes folders: a request that
  names folders for another action is refused.
- Each item goes through `GrantService`, as the access dialog does. So each needs Manage when its turn comes; one the
  person can only see is skipped with "You need Manage access to change who can open this.", and one they cannot see,
  or of another workspace, is "not found". Personal spaces are not shared this way (ADR 0025), so they are "not found"
  too.
- What the action is given is checked once, when it is asked for: the team must be in the workspace; the person must
  be an active member below Admin, and the level must be within their role's cap (Viewers and Guests: Comment).
- The bulk action stores the team (`TargetTeamId`) and the level (`Level`); `bulk.finished` adds `teamId` and `level`
  to what it records. A folder is stored as an item with `ItemType` Folder: the item's type column now always gets its
  value from the application, since Folder is 0.
- `GET /api/v1/access-candidates?q=` lists the workspace's teams and people (not owners, admins or the person asking)
  for the dialog. The library's "Access" button opens it; folders shown in the open folder can be selected for it when
  the person manages them.

`Share` and `Unshare` stay in the API, with their rules, for the clients that use them.

## Consequences

- A bulk action does exactly what the person could have done guide by guide, checked at the moment it is done. The
  audit log reads as if they had, plus one `bulk.finished` entry.
- The library page starts a bulk action, follows its progress and shows its report; no request waits for the work.
- A guide done just before a crash may be done again when the job resumes. That is harmless for every action, and the
  report stays right.
- A bulk PDF export of many guides takes a while, because Chromium prints one guide at a time.
- A zip stops being served as soon as its requester can no longer read one of its guides, for example after moving it
  to the trash: a page should offer the download before anything else.
- Bulk actions add two tables, a job type, a maintenance task and a hub. Nothing else changes, except that the export
  job writes its file through one method that bulk exports share.
