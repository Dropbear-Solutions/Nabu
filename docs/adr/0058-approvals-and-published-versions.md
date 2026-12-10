# 58. Approvals and published versions

- Status: Accepted; amended 2026-12-10 (asking for changes needs a comment; readers search the published version)
- Date: 2026-12-08
- Requirement: COL-04; LIB-10 (statuses); v1.0 acceptance criterion 5; conflict C11 of the gap report
- Builds on: ADR 0020 (feature flags), ADR 0024 to 0026 (permissions, folders), ADR 0041 (notifications), ADR 0043
  (originals and the redaction review), ADR 0057 (versions)

## Context

COL-04 asks for a review and approval workflow before publishing: reviewers are assigned, and approve or reject.
Acceptance criterion 5 of v1.0: *in a folder requiring 2 approvals, viewers keep seeing the published version while
the draft is reviewed; the second approval publishes it.* Until now a guide's status was only a label (LIB-10): everyone
who could open a guide read it as it was, whatever its status. Folders have carried a `RequiredApprovals` column since
M2, unused, and the `Features:Approvals` flag has kept this feature hidden while it was built (ADR 0020).

## Decision

- **The policy belongs to folders.** A folder requires a number of approvals (0, none, by default; up to 10; the
  library offers 0 to 5) before readers get a change to a guide in it or in a folder below it. A guide needs the most
  that any folder from the top level down to its own requires, so a folder below cannot ask for fewer. People who
  manage the folder set it (`PUT /api/v1/folders/{id}/approvals`; a token also needs the `sharing` scope, as for
  Restricted folders); a personal space never requires approvals. Audited as `folder.approvals_changed`.
- **Who reads what.** In a folder that requires approvals, people who can edit a guide (Edit or Manage) work on the
  guide as it is, the draft. Everyone else (its readers, share links, and the exports they make) reads the version
  approved last, and nothing at all while none has been: the viewer says "Not published yet", the API and share links
  answer 404, and the library leaves the guide out for them. Outside such folders nothing changes: everyone reads the
  guide as it is (as C11 decided for pages). The rule is in one place (`GuideReaders`), used by the viewer, the share
  link page, `GET /api/v1/guides/{id}`, the three step image addresses, the thumbnail, exports and the library's
  titles; the media endpoint checks it again for every image a reader asks for (only renditions of the published
  version, never of the draft).
- **A review is of a version.** Someone who edits the guide sends it for review to people who can edit it too (at
  least as many as the folder requires approvals; not themselves), with an optional message. The guide as it is at that
  moment becomes a version of kind Review (ADR 0057), and that is what is approved, whatever happens to the draft
  meanwhile. Sending again replaces an open review (its approvals were for another version). The guide's status
  becomes In review.
- **Deciding.** Each named reviewer approves or asks for changes, with an optional comment, in the editor's Review
  panel (a notification opens it). *Amended 2026-12-10: the comment is optional only with an approval; see the
  amendment below.* The approval that brings the count to what the review needs publishes its version:
  the guide's `PublishedVersionNumber` and `PublishedUtc` are set and its status becomes Published, in the same
  transaction, under a lock on the review, so two last approvals at once publish once. One request for changes closes
  the review; so does withdrawing it. Then the status goes back to Published if an earlier version is published, or
  Draft. Publishing ends the redaction review of the draft's screenshots, as it always has (ADR 0043).
- **What is approved has its blurs drawn in.** The Review version's screenshots that have something blurred are stored
  as copies with the blurs drawn in (the editor's image, as when steps are copied between guides, EDT-11), and their
  other layers stay layers. So what reviewers approve is exactly what readers get; a published version never depends
  on a redaction review still going on, nor on an original kept for Admins; and drawing blurs into the draft later
  (which retires the unblurred screenshot from versions, ADR 0057) cannot take a published screenshot away.
- **Statuses with approvals.** Published and In review are set by reviews only: choosing them in the editor is
  refused. Going back to Draft takes the published version away from readers (they read nothing again); Archived keeps
  it.
- **When a folder starts to require approvals**, guides below it that readers could see (Published or Archived, and
  under no other folder requiring approvals) keep what readers saw: their current state, with blurs drawn in, becomes
  their published version (kind Published), in a background job, a batch at a time. Drafts and guides moved into such a
  folder later are not: they need a review before readers get them.
- **Reviewers are people who can edit the guide.** They see the draft anyway, compare the version under review with
  the published one in the History compare view, and the API needs no new kind of access. A reviewer-only level may
  come later.
- **Notifications** (ADR 0041): reviewers are told they were asked (`review.requested`); the person who asked is told
  of each approval and request for changes (`review.approved`, `review.changes_requested`). All three are emailed at
  once by default. Audit: `guide.review_requested`, `guide.review_decided`, `guide.review_withdrawn`, and the status
  changes as `guide.status_changed`.
- **The flag goes.** With the feature finished, `Features:Approvals` is removed (ADR 0020): the folder setting, 0 by
  default, is what administrators use. Existing installs change nothing until someone sets it.

## Consequences

- Search matches the draft's words for everyone who can see the guide, readers included, though readers then get the
  published version; a reader can tell that a guide's draft contains a word. Searching published text separately is
  left for later. *Amended 2026-12-10: readers now search the published version's words; see the amendment below.*
- The library sorts readers' lists by the draft's title, and readers who comment on a step that the draft no longer
  has cannot add to it.
- Every reader request in a folder that requires approvals reads the published snapshot; it is small, and the images
  are renditions made once.

## Amendment (2026-12-10): asking for changes needs a comment

COL-04 says reviewers "approve, or reject with a comment", and a request for changes that does not say what should
change leaves the person who sent the item guessing. So asking for changes now needs a comment: without one (or with
only spaces) `POST …/reviews/{id}/request-changes` answers 400 with a validation problem on the `comment` field ("Say
what should change before you ask for changes."), and the review stays open. Approving still takes an optional
comment. The rule is in `ReviewService`, which guides and pages share (ADR 0074), so it holds for both. The Review
panel says the comment is required to ask for changes, and marks the field invalid, with the message under it, before
sending a request without one. Reviews closed before this change may have a request for changes without a comment.

## Amendment (2026-12-10): readers search the published version

COL-04 gives readers of a guide in a folder that requires approvals its published version only, so search must not
tell them what its draft says. Search now matches each guide against the words of the version the person reads: the
published one for its readers there, the guide as it is for the people who can edit it (and for everyone elsewhere).
Pages, which share approvals (ADR 0074), do the same.

**The words of published versions.** A version is compressed JSON, which SQL cannot read, so its words cannot come
from a trigger as the draft's do (ADR 0070). They are kept in two tables beside the drafts' words, one row per guide
(`GuidePublishedSearchTexts`) or page (`PagePublishedSearchTexts`) that has a published version: the version's number
and the same words `SearchText` holds for a draft (the title, the description, every row's text; for a page its blocks'
text and file names). Each has a full-text index of its own, made at start-up with the others; Full-Text Search counts
as available only when all five indexes are. `PublishedSearchTexts` writes the row when a version is published (an
approval, or a folder starting to require approvals), right after the version's number is set, and only while that
version is still the published one. A trigger on `Guides` (and one on `Pages`) drops the row once its version is no longer the published
one, whatever changes the column, so a reader never matches words of a version they no longer read.

**Versions published before.** The migration `PublishedSearchTextCol04` makes the tables and triggers, and filtered
indexes on `PublishedVersionNumber` that keep finding the few published items cheap; it computes nothing. At start-up,
and hourly, `PublishedSearchTextScheduler` queues `PublishedSearchTextJob` when a published version has no words; the
job writes them a batch of 100 guides and 100 pages at a time, each batch queueing the next with its cursors, so it
survives restarts. Until a version's words are written, its readers do not find that item by search; they never find
it by its draft's words. A version this server cannot read gets empty words and a warning in the log.

**Who reads which version, in SQL.** The folders under one that requires approvals are found first, as before
(ADR 0070); with none, or for an Admin, search is unchanged. Otherwise each word also fills a second temporary table,
from the published words' index, and a guide matches when either its draft matches and the person reads the draft (it
is outside those folders, or in `EditableGuideIds`), or its published version matches and the person reads that. Pages
use the new `IPermissionService.EditablePageIds`, the same rule for pages. Without Full-Text Search, simple matching
(ADR 0014) follows the same rule with `LIKE` on the published words. There is no snippet or highlight in the library to
keep in step.
