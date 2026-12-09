# 74. Pages parity: the guides' features on pages, through code that works on items

- Status: Accepted
- Date: 2026-12-09
- Requirement: PAG-01 to PAG-05, and for pages: LIB-03 to LIB-09, USR-06, EDT-12, COL-01 to COL-05, SHR-01 to SHR-07,
  SHR-11, EXP-02 to EXP-04, EXT-01, EXT-03, SEC-08, ANL-01 to ANL-03, ANL-06, GEN-07
- Builds on: ADR 0024 (items), ADR 0025 (permissions), ADR 0057 (versions), ADR 0058 (approvals), ADR 0059 (pages),
  ADR 0060 (share links), ADR 0061 (exports), ADR 0063 (analytics)

## Context

ADR 0059 made pages items like guides (folders, permissions, the trash, the audit log) and left comments, versions,
approvals, share links and exports of pages for later. The brief asks that pages use the same folders, tags,
permissions, trash, versions, approvals, comments, sharing and exports as guides, and that this code is shared, not
copied. It also asks for two more kinds of block (callouts and dividers), guides pinned to a version, video blocks that
an air-gapped server refuses, and templates that admins save from their own pages.

## Decision

- **Callouts and dividers (PAG-01).** A page has two more kinds of block. A callout is rich text with one of the
  guides' four styles (tip, note, warning, danger; EDT-07), stored in the block's new `CalloutStyle` column, which a
  check constraint requires for callouts and forbids for every other kind. It is shown by the same partial as a guide's
  callouts, so both say what they are in words as well as in colour. A divider holds nothing and is shown as a line.
  The workspace file carries both (`callout` with its `calloutStyle`, `divider`); a callout without a style is imported
  as a tip, as a guide's callout is.
- **Pinned guides (PAG-03).** A guide block is live by default: each reader gets the guide as they may read it now
  (ADR 0059). It can instead be pinned to one of the guide's versions (EDT-12, ADR 0057), kept in the block's new
  `GuideVersionNumber`; a pinned block shows that version and never follows the guide. What a reader gets is still
  decided by their level on the guide: nothing without View; any version for people who can edit the guide; and in a
  folder that requires approvals (COL-04), only a version that was published to its readers (the current published
  version, one made when the folder started to require approvals, or one a review approved), with a note otherwise.
  The same rule decides who may pin: someone who can edit the guide pins any version, someone who can only read it
  pins only a published one, so a page never shows a version its editor could not read. The screenshots of a pinned
  version are served from the page's own address (`/pages/{id}/blocks/{blockId}/rows/{rowId}/image`), which checks
  the page and the guide on every request and never serves a screenshot blurs were flattened into since (PRV-07). The
  workspace file carries guides without their versions, so a pinned block is imported live.
- **Uploaded videos only, on servers with no route out (PAG-02, DEP-12).** Air-gapped operation has no switch of its
  own (ADR 0054): a server is air-gapped because of its network, and each feature that would reach out has its own
  setting. Video blocks get one: `Pages:AllowExternalVideos` (true by default). Set to false, the page editor offers
  uploaded MP4 files only, the API refuses YouTube and Vimeo addresses, and a page that already holds such a video (made
  before, or imported) shows a note in its place and does not allow the two players in its `frame-src`.

## Consequences

- A workspace file with callouts or dividers keeps schema version 2: adding a kind of block adds values, not meaning.
  A Nabu from before this change cannot read the page entries that hold them, and notes each such page as unreadable
  on import, as it does any entry it cannot read.
