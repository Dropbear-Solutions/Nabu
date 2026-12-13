# 57. Versions of a guide: when they are kept, what they hold, comparing and restoring them

- Status: Accepted; amended 2026-12-09 (EDT-12: versions on publishing; a version needs no name; old and new text
  side by side)
- Date: 2026-12-08
- Requirement: EDT-12; v1.0 acceptance criterion 4
- Builds on: ADR 0015 (the editor saves every change at once), ADR 0022 (domain events and the outbox), ADR 0027
  (content-addressed images and their clean-up), ADR 0028 (renditions), ADR 0033 (headings are rows), ADR 0043
  (originals and the redaction review), ADR 0055 (annotations are layers), ADR 0056 (undo lasts as long as the page)

## Context

EDT-12 asks for a version history with a comparison and a restore. Acceptance criterion 4 of v1.0: *restoring an older
version works and creates a new version; the diff shows the text and image changes; versions share images rather than
copying them.* The editor has no moment of saving: every change is saved as it is made (ADR 0015), and its undo lasts
only as long as the page (ADR 0056). Screenshots can hold personal data that a review blurs and then draws in for good;
a workspace may keep no originals at all (PRV-07, ADR 0043).

## Decision

- **A version is a snapshot.** A row of `GuideVersions` with a number within the guide (1, 2, 3…), its kind, an
  optional name, who made it, when, and the title and step count for the list. The snapshot is the guide's title and
  description and every row (step, heading or callout) with its id, kind, action, text (HTML and plain), callout
  style, page address and title, typed value, target, review flag, and the stored screenshot's key, size and layers
  (`StepView` JSON) with where it stood in the redaction review. It is written as JSON (format `nabu.version`, schema 1),
  gzip-compressed; the SHA-256 of the JSON tells equal content apart. Originals are never in a version. Comments,
  tags, folder, sharing, owner and status are about the guide, not its content, and are not versioned.
- **When Nabu keeps one.**
  - *Automatically*, once editing has been quiet for ten minutes. Every change (a row added, edited, deleted,
    restored or moved; the title or description) pushes the guide's next version back. An outbox subscriber keeps one
    row per guide in `GuideSnapshotSchedules` (a table of its own, so the guide's row version, which an open editor
    holds, never changes) and queues one job per guide; when the job finds the guide quiet it keeps a version, unless
    the latest version already has the same content.
  - *Before the first change* of a guide that has no version: one made before this release, or generated, or
    imported. The guide as stored is kept first, in a unit of work of its own, so the history starts where the guide
    did.
  - *By name*: "Save this version" in the History panel. Naming an automatic version makes it a named one.
  - *When published*, with COL-04 (ADR 0058). *Amended 2026-12-09 (EDT-12): a guide published in a folder without
    approvals gets a version too, of kind Published, by the person who published it, with what is blurred drawn in
    as an approval keeps it. It is history only: readers there still read the guide as it is, and only a folder
    that requires approvals pins a version for them. Publishing again without leaving Published keeps nothing
    new; a failure to keep the version is logged and does not undo the publishing.*
  - *Around a restore*: before it (unless the latest version already holds the guide as it is) and after it.
- **Retention.** The hourly maintenance thins out automatic versions: all of the last day; the last of each day for 30
  days; the last of each week for a year; older ones go. Named, published and restore versions stay, and so does the
  newest version of every guide. A guide's versions go with it when it is purged from the trash.
- **Images are shared, not copied.** `GuideVersionImages` lists each screenshot a version shows, by its content key
  and by the hash of the key with its layers. The storage clean-up counts these as uses (ADR 0027), so a file stays as
  long as a version shows it. No renditions are kept for versions: the version image address renders one when it is
  asked for, from the stored file (ADR 0028), and the media endpoint serves a rendition whose source a version of the
  guide shows, only to the guide's editors (renditions have every blur drawn in).
- **Blurs drawn in stay drawn in (PRV-07).** A screenshot whose blurs are still in review is listed in a version but not
  kept alive by it: the workspace's originals policy decides what becomes of it, as for any original. When blurs are
  drawn into a screenshot, every version of the guide that shows the screenshot as it was marks it *redacted*, in the
  same transaction: the version no longer shows it (its address answers 404, even one signed before), no longer keeps
  its file, and a restore does not bring it back. So a workspace that keeps no originals keeps none in its versions
  either, and only its Owners and Admins can see an original that a workspace keeps.
- **Comparing.** Two versions, or a version with the guide now. Rows are matched by id, so a step that was moved and
  edited is one row; rows in both whose order changed are found with the longest run of rows in the same order (a
  diff of the id sequences); texts are compared word by word. Both with DiffPlex (Apache-2.0, approved in Q10). A row
  also shows a change of formatting only, of callout style, and of screenshot: another file, or only its layers
  (highlight, crop, blurs, annotations). Removed rows are shown where they were, ahead of rows added there. The
  comparison links to the screenshots that changed, as each side showed them.
- **Restoring.** The guide gets the version's title, description and rows in its order. Deleted rows come back
  (purged ones are made again with the same id; their comments went with them and do not); rows the version did not
  have are deleted, restorable for an hour like any delete. Each row gets its text, kind, style, screenshot and layers.
  All of this, and the version kept before, is one transaction: a change someone else made since the editor read the
  guide fails the restore, and nothing is saved. Once screenshots are as they stay, the restore keeps a version of its
  own, so the restored state is in the history at once. For each screenshot:
  - the same file: only its layers change, and its place in the review stays;
  - the step shows the drawn-in form of the version's file (it is the step's original): the step keeps it, with the
    version's other layers;
  - the version's file is redacted or gone: the step keeps the screenshot it has, and the editor says how many did;
  - otherwise the version's file and layers come back; if it has blurs and the step is not in review, they are drawn in
    at once, because the review of what it showed has ended.

  Not restored: status, comments, sharing and tags.
- **Who.** Versions are for the people who can edit the guide: listing, comparing, saving, naming and restoring.
  Viewers and share links never see them. Restores are audited (`guide.version_restored`).
- **API.** `/api/v1/guides/{id}/versions`: `GET` (newest first), `POST {name}`, `PATCH /{number} {name}`,
  `GET /{number}/diff?with={other}` (the guide now without `with`) and `POST /{number}/restore`; the screenshot a
  version showed is at `/guides/{id}/versions/{number}/rows/{rowId}/image?w=`, for the browser.

## Alternatives considered

- **Storing changes instead of snapshots.** Smaller, but every read replays a chain, and thinning out versions means
  rewriting it. A 50-step guide's snapshot is a few kilobytes compressed; the screenshots, which are the bulk, are
  shared either way.
- **System-versioned (temporal) tables in SQL Server.** They keep every write of every row, not the moments a person
  would recognise, cannot be thinned per guide, and do not know about the redaction review.
- **Copying screenshots into each version.** The criterion rules it out, and it would keep personal data that a review
  removed.
- **A version at every save.** The editor saves at every keystroke pause; the history would be noise. The quiet period
  and the named versions give the moments people look for.

## Consequences

- A new field of a row must be added to the snapshot, or a restore leaves it as it is; a change of what a field
  means needs a new schema number, and `GuideSnapshots.Read` refuses snapshots of a schema it does not know.
- A file shown only by a named version stays for good; versions cannot be deleted one by one in v1.0, only with their
  guide.
- The workspace file (ADR 0051) does not carry versions: an imported guide's history starts at its first change.
- A comparison says that a screenshot changed and shows both, side by side; it does not mark which pixels changed.

## Amendment (2026-12-09): a version needs no name; old and new text side by side

**A name is optional (EDT-12).** "Save this version" keeps a version with the name box empty. It is a named version
all the same (kind Named): it stays for good, and the list shows it as "Saved without a name". `POST …/versions`
takes `{}` or a blank name. Renaming with `PATCH …/versions/{number}` still needs a name, because naming is all it
does. The `guide.version_saved` and `page.version_saved` events then carry a `name` of `null`.

**Old and new text side by side.** A row that changed shows two columns: on the left the older side ("Version 3"),
on the right the newer side ("Now" or "Version 5"). The left column has the removed words marked, the right column
the added words, and each marked word still says "removed:" or "added:" to a screen reader. Each column has a
visible label, read before its text. A row that was added or removed says "Not there." on the side that lacks it. On
a narrow screen the columns stack, older first. Screenshots were already side by side. The API is unchanged: the
browser splits the same list of words in two.

**Pages are compared as guides are.** See ADR 0074, amended the same day: the History panel, its script and the
comparison of rows are now shared by guides and pages.
