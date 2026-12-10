# 74. Pages parity: the guides' features on pages, through code that works on items

- Status: Accepted; amended 2026-12-09 (EDT-12: page versions are compared as guide versions are); amended 2026-12-10
  (PAG-04: the table of contents in share links, embeds and exports; EXP-02: pages exported as Markdown; ADR 0084: the
  guide scopes no longer reach pages)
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
  page, which check the person's permission when the job reaches it. A bulk export holds pages too when it is PDF,
  Word or HTML (see Exports); in Markdown or the guide file a page is skipped with a reason. *Amended 2026-12-10:
  Markdown holds pages too; only the guide file skips them.*
- **Scopes of their own, without breaking tokens (SEC-08).** Page endpoints need `pages:read` or `pages:write`. Before
  this change the guide scopes reached pages, so a token holding `guides:read` still satisfies `pages:read`, and
  `guides:write` satisfies `pages:write`; the reverse is not true. A person choosing scopes for a new token sees the
  page scopes as their own. `apiMinorVersion` is 4. *Amended 2026-12-10 (ADR 0084):* the guide scopes no longer
  satisfy the page scopes. The migration `AdminScopeAndPageScopesForGuideTokens` gave every token with `guides:read` or
  `guides:write` the matching page scope instead, so no existing token lost access, and a new token reaches pages only
  with the page scopes ticked.
- **Status and versions (EDT-12, ADR 0057).** A page has the guides' status (Draft, In review, Published, Archived),
  shown in the editor and the library and filtered as theirs is; a new page is a draft. A page keeps versions as a guide
  does: one after ten quiet minutes of editing (the same schedule and job, which now name the kind of item), one when
  someone saves it by name, one when it is published, and one before and one after a restore; the same kinds, names and
  retention rules apply (`VersionRetentionTask` prunes both kinds of version). A version is the page's title and blocks
  as gzip JSON in `PageVersions`, with each block's ID, so a restore changes the blocks still there, brings back the
  ones removed with their IDs, and removes the ones added since; the page as it was is kept first. Versions share the
  page's stored files rather than copying them: `PageVersionFiles` lists them and the storage clean-up keeps a file
  while a version uses it (ADR 0027). Page versions have their own tables, with keys to `Pages`, rather than a shared
  table keyed by item type: the code that schedules, keeps, prunes and names versions is shared; the rows stay where a
  foreign key protects them. People who can edit a page list, save, rename and restore its versions in a panel of the
  page editor and through `/api/v1/pages/{id}/versions`. *Amended 2026-12-09: they compare them there too; see the
  amendment below.*
- **Readers get the published version (COL-04, ADR 0058).** In a folder that requires approvals, people who can edit a
  page read the page itself and everyone else reads the version published last (`Pages.PublishedVersionNumber`), on
  every path: the viewer, the API, the page's files and the library, which shows them the published title and date. A
  page never published shows its readers a note that it waits for approval, and is left out of their library. The rule is `ApprovalPolicy`'s, as for guides, so a folder that
  starts requiring approvals has `PublishExistingGuidesJob` keep its published pages as their readers saw them, and the
  status cannot be set to Published or In review there; going back to Draft takes the page from its readers. Elsewhere
  everyone reads the page itself, as before.
- **Reviews (COL-04, ADR 0058).** In such a folder a review publishes a page, as it does a guide: the same routes under
  `/api/v1/pages/{id}/reviews`, the same panel in the page editor, the same rules (reviewers who can edit the page, at
  least as many as the folder requires, a newer request replacing the open one, one request for changes closing it)
  and the same notifications to reviewers and to the person who asked. It is one `ReviewService`: a review and a
  reviewer are `ItemReview` and `ItemReviewer`, kept for guides in `GuideReviews` and `GuideReviewers` as before and for
  pages in the new `PageReviews` and `PageReviewers`, each with a key to its items; what differs by kind (the version a
  review keeps, with blurs drawn in for a guide; the item's status row; its events `page.review_requested`,
  `page.review_decided` and `page.review_withdrawn`; its texts) is given to the shared code by the kind. A page sent for
  review must hold a block.
- **Comments (COL-01 to COL-03, USR-07, ADR 0040).** A page has the guides' comments: the same `Comments` rows (they
  already name their item's kind), the same `CommentService` through `IItemAccess`, the same routes under
  `/api/v1/pages/{id}/comments` with a new `PageComment` policy, and the same panel in the page viewer. A thread may be
  on one of the page's blocks, as on a guide's step; the viewer offers threads on the page as a whole, because a page
  shows the steps of the guides it embeds, and a comment there belongs to the guide. Mentions notify only people who
  can see the page, the mention box offers only them, and a Guest is offered nobody. The comments go when the page is
  deleted forever.
- **Ownership (COL-05, ADR 0041).** A page is given away as a guide is, by the same `OwnershipService` (until now
  `GuideOwnershipService`) through `IItemAccess`, at `POST /api/v1/pages/{id}/owner` with its `/candidates`: its owner
  and the workspace's owners and admins may; the new owner is an active editor or above; a page in the previous
  owner's personal space moves to the new owner's (`page.moved`); the previous owner keeps Edit. The page's viewer now
  has the guides' share dialog (`_ShareDialog.cshtml`, which takes `IItemAccess` and the item's API address), so
  people and teams, and the transfer, are the same code for both.
- **Share links and embeds (SHR-02 to SHR-07, SHR-11, ADR 0060).** A page has the guides' link: one active link,
  for members or anyone, with a password and an expiry, shown in other sites the workspace or the link lists, under
  the workspace's rules for links (both ADR 0075), turned off with every other link by "turn off every link". It is the same `ShareLinks`
  row and the same `SharingService` (until now `GuideSharingService`), through `IItemAccess`, at
  `/api/v1/pages/{id}/link`; the link opens at `/s/{token}` and `/embed/{token}` like a guide's. A link is to a
  guide or to a page: `ShareLinks` gains `PageId`, `GuideId` may be empty, and a check keeps exactly one of them.
  SQL Server allows one cascade path from a workspace to a link, so the link's key to its page does not cascade and
  the trash's purge deletes a page's links with it. A page link opens the page as a reader reads it (the published
  version in a folder that requires approvals), its files from addresses under the link (`/s/{token}/blocks/...`),
  checked on every request like a guide's images. **A link shares the page, not the guides on it**: a guide on the
  page shows to a signed-in visitor who can read it in Nabu, and to anyone else as "not available", as in the page
  viewer, because each guide has its own sharing and a page's manager may not be allowed to share it. A page shown
  in another site therefore shows none of its guides. The link events (`link.changed`, `link.protection_changed`,
  `link.revoked`) name the page as `pageId` where they name a guide as `guideId`.
- **Exports (EXP-02 to EXP-04, ADR 0061).** A page is exported as PDF, Word or HTML by the guides' export job, at
  `/api/v1/pages/{id}/exports` (with the page's View policy and `pages:read`), with the same rules: the export belongs
  to the person who asked, it is built by a job that checks their permission again, it is kept for a day, its progress
  is pushed over the same hub. It is the same `ExportFiles` row (it gains `PageId`, `GuideId` may be empty, a check
  keeps exactly one; the key to the page does not cascade, and the trash's purge deletes a page's exports with it),
  the same `ExportService` (until now `GuideExportService`), the same exporters, print view and branding: a page
  becomes the rows the exporters already write. Its headings are section headings (a level 3 heading is one level
  down: `h3`, Word's Heading 2), a callout is a callout, and its text, images and dividers are rows without a number;
  a video is named, with its address for YouTube and Vimeo where the server shows them, and a file is named. **Each
  guide on it is exported as its steps**: a heading with the guide's title, then its rows, its steps numbered from 1
  with their flattened screenshots (PRV-02), as the person exporting reads that guide now (or the pinned version), and
  only if they can read it in Nabu; otherwise its place says so, as in the viewer. Markdown and the Nabu guide file
  stay guides only: they carry one guide's steps to other tools, and a page is not one guide. The page's viewer has
  the guides' Export menu with the three formats; `export.requested` names the page as `pageId`. *Amended 2026-12-10:
  pages are exported as Markdown too, and every format starts with the page's table of contents; the guide file stays
  guides only. See the amendments below.*
- **Webhooks (EXT-03, ADR 0065).** Pages have the guides' four events, as events of their own (`page.created`,
  `page.updated`, `page.published`, `page.deleted`), so a webhook made before pages existed does not start receiving
  them; `page.updated` says what changed as `guide.updated` does (`title`, `tags`, `status`, `folder`, `restored`, and
  `blocks` once editing has paused). `comment.added` stays one event for every comment: a webhook that asked for
  comments gets those on pages too, which name the `page` (and the comment's `blockId`) where a guide's name the
  `guide`. The same `WebhookPayloads` builds both, from an item's kind and ID.
- **Analytics (ANL-01 to ANL-03, ANL-06, LIB-06; ADR 0063).** A page is counted when it opens in the viewer, through
  its link or inside another site, by the same recorder, rules and privacy modes as a guide: its owner, repeats within
  half an hour, robots, prefetches and a page that only says it waits for approval are not counted. Its readings have
  tables of their own (`PageViews`, `PageViewDays`, `PageViewTotals`) rather than an item column on the guides', so
  they go with the page by a cascade like a guide's, and the guides' tables and their keys stay as they are; the
  readings share their columns through base classes, and the recorder, the reports, the clean-up, the privacy setting
  and people's data treat both kinds the same. A page's report is the guide's (`/pages/{id}/analytics`, and the
  API's); the workspace's report counts pages read and ranks guides and pages in one list, pages marked as such; the
  library orders pages by views too.
- **Responsive images (GEN-07, NFR-04; ADR 0028).** A page's image blocks get the steps' renditions: `srcset` with a
  candidate per size narrower than the image, from the block's own address with `?w=` (the page's, or the share
  link's, which check access each time and stream the rendition as pinned screenshots are), and the image itself at
  its own width. `GuideMediaService` renders them as a step without layers, so they are stored by what they show in
  `ImageRenditions`; `PageBlocks.ImageSourceHash`, computed by the database like `Steps.ImageSourceHash`, lets the
  clean-up keep them while a block shows the image. They are made when first asked for, not ahead of time. The guide
  editor's step cards get a `srcset` of smaller copies of the editors' image (every blur drawn in, no crop; stored as
  negative sizes); the image editor itself still opens the full image, as ADR 0028 decided, since it draws over exact
  pixels.
- **Notifications about pages (COL-06, ADR 0041).** Comments, access given, ownership and reviews notify about pages as
  about guides: notifications name the page and link to it (or to its editor's review panel), and nobody is told about
  a page they cannot open.
- **One permission matrix (WP-3, ADR 0025).** The integration test that checks every surface against
  `PermissionRules` puts a page, with an image, beside each of its guides and gives it the same grant. The page's API,
  viewer, editor, image and its renditions, versions, access, share link, comments and exports must agree with the
  rule, as must the folder tree, the library and its search for both kinds, and comments on guides. A Viewer without
  a grant finds nothing of a Restricted folder's pages anywhere, nor of its guides through a page they can read or
  that page's share link.

## Consequences

- A workspace file with callouts or dividers keeps schema version 2: adding a kind of block adds values, not meaning.
  A Nabu from before this change cannot read the page entries that hold them, and notes each such page as unreadable
  on import, as it does any entry it cannot read.
- Templates of the workspace are not part of the workspace file (DEP-13): they are workspace settings made from
  pages, and the pages themselves travel.
- A token that has only the page scopes cannot start bulk actions, which need `guides:read` as before.
- Pages made before they had a status are Published: everyone could read them. Pages were not in a release before this
  change, so no install has pages in a folder that requires approvals made before it; on a test install that does,
  readers get the waiting-for-approval note for such pages until the folder's approvals are turned off and on again or
  a review publishes them.

## Amendment (2026-12-09): page versions are compared as guide versions are

**One History panel for both.** The page editor now uses the guides' History panel (`_HistoryPanel.cshtml`) and its
script (`versions.js`); `page-history.js` is gone. The panel reads the item's API address and kind from its markup,
so listing, saving (a name is optional, ADR 0057 amended), naming, comparing and restoring are the same code. What
differs is said by the kind: blocks instead of steps, the names of the kinds of block, and the texts of the restore.

**Comparing.** `GET /api/v1/pages/{id}/versions/{number}/diff?with={other}` compares a version with another, or with
the page now when `with` is left out. It needs `pages:read` and the page's Edit permission, like the other version
routes. The answer has the shape of a guide's comparison: `number`, `with`, `changed`, `title` (words) and
`description` (always empty: a page has none), then `rows`, one per block in the newer order with the blocks that went
where they were. Each row has `id`, `change` (Same, Changed, Added, Removed or Moved, as for guides), `kind` (the kind
of block), `text` (words), `formattingChanged`, `beforeStyle` and `afterStyle` (callouts), and two flags of its own:
`fileChanged` (an image, video or file block holds another file) and `contentChanged` (another kind, heading level,
guide, guide version or video). An image block that was added, removed or given another picture links to the picture
as each side showed it, as `beforeImage` and `afterImage`; a version's picture is at
`/pages/{id}/versions/{number}/blocks/{blockId}/image?w=`, for the page's editors only.

**Shared code.** Blocks are matched as rows are: by ID, with the longest run of blocks in the same order kept in
place (`VersionComparer.Match`, which the guides' comparison now calls too). Texts are compared word by word by the
same `VersionComparer`. `PageComparer` adds what only blocks have. Page versions keep their own tables (above);
only the matching and the word diffs are shared, because a block and a step hold different things.

## Amendment (2026-12-09): an export of a page is served only while its guides are readable

WP-1.1 and SEC-15 serve an export only while its requester can still read what is in it. A page's export also holds
the steps of the guides on it that the requester could read when it was made. The export job now records those guides
with the file (`ExportFiles.EmbeddedGuideIds`, and `BulkActionItems.EmbeddedGuideIds` for a page in a bulk export;
migration `ExportEmbeddedGuides`). The file, or the bulk zip, is served only while the requester can still read the
page and every one of those guides, and every guide and page in a bulk zip. A guide that showed as "not available"
when the file was made is not in it and does not count. Losing a guide therefore takes it out of every export, as it
does from the page.

## Amendment (2026-12-10): a page's table of contents goes where the page goes

**Share links and embeds (PAG-04).** The viewer's table of contents (its headings, and the title of each guide on it
that the reader can read, from two entries) is now one partial, `Pages/_PageContents.cshtml`, that the viewer, the
share link (`Links/Guide.cshtml`) and the embed (`Links/Embed.cshtml`) all render from the same `PageContent`. The
viewer and the share link show it as a `nav` labelled "Contents", sticky beside the page on wide screens and above it
on narrow ones; an embed has little room in another site's frame, so it shows the list folded (`details`) under the
page's title. The links point to the ids the page's headings and guides already carry (`h-{blockId}`,
`g1-guide-title`). A guide a visitor cannot read is not on the list, as it is not on the page.

**Exports.** The exports start with the same list. Each heading and guide title of a page is an export row with an
`Anchor` (the viewer's id); `ExportDocument.Contents` is those rows. PDF and HTML put a `nav` with links to the
headings, which carry the same ids, after the title. Word puts a "Contents" heading and one paragraph per entry, each
an internal hyperlink to a bookmark on its heading; not a TOC field, which shows nothing until Word updates it.

## Amendment (2026-12-10): pages are exported as Markdown; the guide file stays guides only

**Markdown for pages (EXP-02).** The guides' Markdown exporter writes a page as `page.md` with its images in `images/`
(PNG, as for guides): headings at level 2 and 3, rich text as Markdown, a callout as a guide's callout (a quote
starting with its label), a divider as a rule, an image linked from `images/`, a video and a file as the other formats
name them, and each guide on it, as the requester reads it (the published or pinned version, only if they can read it
in Nabu), under a level-2 heading with its steps one level down. The page's table of contents (PAG-04) is a plain
list under a "Contents" heading, without links, because each Markdown viewer makes its own ids for headings. No
branding, as for a guide's Markdown. The viewer's Export menu has Markdown, `POST /api/v1/pages/{id}/exports` accepts
it, and a bulk export in Markdown now holds the pages it names, each as a folder with its `page.md`.

**The Nabu guide file stays guides only.** Its schema is one guide: its steps, their actions and their images, which a
Nabu import turns back into a guide (EXP-04). A page is blocks of other kinds, and its guide blocks are live references
to other guides, which a guide file cannot hold, and which an import into another workspace could not resolve. Pages
already travel in the workspace file (ADR 0051), which carries pages with their blocks and the guides they show. So a
page asked for as a guide file is still refused ("Choose PDF, Word, HTML or Markdown."), and a bulk export as guide
files leaves the pages out with a reason.
