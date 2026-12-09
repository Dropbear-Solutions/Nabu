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
- **Templates of the workspace (PAG-05).** An admin saves any page they can see as a template, with a name and a
  description. The template keeps a snapshot of the page's blocks as they are then (JSON in
  `WorkspacePageTemplates.Content`), so later changes to the page do not change it, and it shares the page's stored
  files rather than copying them: `WorkspacePageTemplateFiles` lists them, and the storage clean-up keeps a file while a
  template uses it (ADR 0027). Every Editor and above sees the workspace's templates after the six built-in ones in
  "New page" (and in `GET /api/v1/pages/templates`, where the key of a workspace template is its ID). A page made from
  one starts with a copy of its blocks, except a guide the person making it cannot see, which is left out (a pin to a
  version they may not read shows the guide live instead), and YouTube and Vimeo videos on a server that shows uploaded
  videos only. Admins delete templates on the workspace's Page templates page; pages made from one do not change. A
  workspace keeps at most 50.
- **One code path for guides and pages in the library (LIB-03 to LIB-09, USR-05, USR-06).** The commands that worked
  on a guide now take an `IItemAccess`, which a guide's access and a page's access both are: the item, its workspace,
  folder, owner and title, and what the person may do with it. Tags, favourites, moving between folders (with the same
  checks: Manage on the item and the right to add to the folder), access given on the item to people and teams, and
  ownership's grants are that one code; there is no page copy of any of it. Pages get the same API (`PUT
  /pages/{id}/tags`, `PUT` and `DELETE /pages/{id}/favourite`, `PUT /pages/{id}/folder`, `/pages/{id}/access`), the
  same tag box, favourite star and access dialog, the same drag and drop into folders, and the library's filters (tag,
  favourites, owner, dates, search) and paging apply to its list of pages as to its guides. A tag counts its pages
  apart from its guides on the Tags page.
- **Bulk actions take pages (LIB-09).** A bulk action names guides and pages (`guideIds`, `pageIds`; at most 500 in
  all). Its items keep their one `GuideId` column for the item's ID and gain an `ItemType` (guide by default, so
  existing rows stay guides); each page is moved, tagged, deleted, shared or unshared by the same commands as one
  page, which check the person's permission when the job reaches it. Bulk exports stay guides only: a page in one is
  skipped with a reason, until pages have their own export in the bulk export's zip.
- **Scopes of their own, without breaking tokens (SEC-08).** Page endpoints need `pages:read` or `pages:write`. Before
  this change the guide scopes reached pages, so a token holding `guides:read` still satisfies `pages:read`, and
  `guides:write` satisfies `pages:write`; the reverse is not true. A person choosing scopes for a new token sees the
  page scopes as their own. `apiMinorVersion` is 4.

## Consequences

- A workspace file with callouts or dividers keeps schema version 2: adding a kind of block adds values, not meaning.
  A Nabu from before this change cannot read the page entries that hold them, and notes each such page as unreadable
  on import, as it does any entry it cannot read.
- Templates of the workspace are not part of the workspace file (DEP-13): they are workspace settings made from
  pages, and the pages themselves travel.
- A token that has only the page scopes cannot start bulk actions, which need `guides:read` as before.
