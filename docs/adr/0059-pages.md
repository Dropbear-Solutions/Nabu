# 59. Pages: blocks, live guides, templates and video

- Status: Accepted; amended 2026-12-10 (unlisted Vimeo videos)
- Date: 2026-12-08
- Requirement: PAG-01 to PAG-05; conflict C11 of the gap report
- Builds on: ADR 0020 (feature flags), ADR 0024 to 0026 (permissions, folders), ADR 0027 (files stored by content),
  ADR 0031 (trash), ADR 0058 (approvals and published versions)

## Context

A page puts several guides together with rich text between them (PAG-01): an SOP, an onboarding checklist, a training
manual, a runbook or the reply to a common ticket (PAG-05). It shows videos, images and files (PAG-02), the guides it
shows stay up to date with their source (PAG-03), and a table of contents is made from its headings (PAG-04). Pages
must reuse what guides have: folders, permissions, the trash and the audit log (decision D1 of the gap report), and the
`Features:Pages` flag has hidden them while they were built (ADR 0020).

## Decision

- **A page is an item like a guide.** `Pages` has a workspace, a folder, an owner, a title and the trash columns of
  ADR 0031; permissions are those of guides (`ItemType.Page`, ADR 0024): the owner manages it, and everyone else gets
  their level from the page's folder and the folders above it, so a page in a Restricted folder is as private as a
  guide there, and a page in a personal space is for its owner and the admins. Every route with a `{pageId}` checks
  the level (404 for a page someone cannot see, 403 for one they can only read), and the routes are covered by an IDOR
  suite like the guides'. Pages go to the trash alone or with their folder, are restored and purged like guides, and
  are audited (`page.deleted`, `page.restored`, `page.purged`). A deactivated member's pages go to whoever receives
  their guides (ADR 0035); a person who still owns pages cannot be erased (ADM-09), and their data download lists them.
- **A page is a list of blocks**, at most 200: a heading (level 2 or 3), rich text (sanitised like steps, SEC-14), a
  guide, a video, an image or a file. Each block has its own row version, so two editors of one page only conflict on
  the same block; every change touches the page, and the answer carries the page's new row version. The editor saves
  each change as it is made, through `/api/v1/pages/{id}/blocks`, as the guide editor does.
- **Guides are shown live (PAG-03).** A guide block stores only the guide's ID; there is no copy and no foreign key, so
  a guide can be deleted for good without touching pages. Each reader gets the guide as they may read it now, through
  the rule of ADR 0058 (`GuideReaders`): the draft for people who can edit it, the published version for its readers
  in a folder that requires approvals (C11: without such a folder, the guide as it is), and nothing for someone who
  cannot see it or a guide in the trash: one note, "The guide shown here is not available to you.", which names
  nothing. A guide never published in an approvals folder says it is waiting for approval. Only a guide of the same
  workspace that the person adding it can see may be added.
- **The table of contents (PAG-04)** lists the page's headings and the title of each guide the reader can read, in
  order, linking to them; guides on a page have their headings one level down and their element IDs prefixed, so
  several guides on one page never clash.
- **Videos (PAG-02).** A YouTube or Vimeo address is reduced to the provider and the video's ID (only their own address
  forms are accepted, and the ID is checked), and the page embeds the provider's player for that ID, never an address
  someone typed: `youtube-nocookie.com` and Vimeo with `dnt=1` (*amended 2026-12-10: an unlisted Vimeo video keeps
  its hash too; see the amendment below*). Nothing is loaded from either site until the reader
  presses the video's button; only the responses of pages that show such a video allow those two players in
  `frame-src`. Uploaded videos must be MP4 (checked by the file's first box) and play from the page's own address, with
  range requests for seeking.
- **Images and files (PAG-02).** Images are decoded and encoded again as WebP (no metadata, nothing but pixels); any
  other file is kept as it is and only ever served for download, as `application/octet-stream` with its cleaned name,
  `nosniff` and a sandboxing CSP. Files are stored by content (ADR 0027): the storage clean-up counts them as used
  while a block shows them, so a file stays until the page is purged. Every file is served from the page's own address,
  which checks the reader's level on each request. Sizes are limited by `Pages:MaxFileMegabytes` (25) and
  `Pages:MaxVideoMegabytes` (90, under Cloudflare's 100 MB request limit); `web.config` and the proxy guides allow
  100 MB requests.
- **Templates (PAG-05)** are code, not data: blank, standard operating procedure, onboarding checklist, training
  manual, runbook and IT ticket response, each a list of headings and text to replace, written in the language of the
  person who makes the page. "New page" in the library starts from one, in the open folder.
- **Where pages show.** The library lists the pages of the open view above its guides, matching the search by their
  titles and the owner and date filters; filters pages do not have (tags, app, status, favourites) leave them out.
- **The workspace file (ADR 0051) holds pages** from schema version 2: one `pages/NNNNN.json` per page, with its blocks
  and their files in `files/`. On import every block is checked as the editor checks it, a guide block shows the
  imported guide under its new ID (or is left out when the guide is not in the file), and a page's owner is matched
  as a guide's is. Version 1 files are still read; an older Nabu refuses version 2 files rather than lose their pages.
- **The flag goes.** With the feature finished, `Features:Pages` is removed (ADR 0020).

## Consequences

- Pages have no comments, versions, approvals, share links or exports of their own yet; their guides keep theirs.
  Each can be added later on the same `ItemType.Page` without changing what is stored.
- A page shows a guide as the reader may read it, so two readers of one page can see different content, and a page's
  editor cannot tell what each reader sees except through the note readers get.
- Search finds pages only by their titles; their text is not in the full-text index yet.
- A video's player comes from YouTube or Vimeo once the reader asks for it: that request leaves the server's network,
  as the reader's own choice. Servers on networks with no route out should use uploaded videos.

## Amendment (2026-12-10): unlisted Vimeo videos

An unlisted Vimeo video plays only with the hash in its address, and the parser refused both forms that carry it:
`https://vimeo.com/{id}/{hash}` and the player's `https://player.vimeo.com/video/{id}?h={hash}` (the second was
accepted, but its hash dropped, so the video would not play). Both are now accepted (PAG-02). The block keeps
`{id}/{hash}` as its video ID (32 characters at most, as before: the hash is 6 to 19 hexadecimal characters, the ID
up to 12 digits), the page embeds `https://player.vimeo.com/video/{id}?h={hash}&dnt=1`, and the address to watch it on
Vimeo is `https://vimeo.com/{id}/{hash}`. Anything else in the address (other query values, a third path segment, a
hash with other characters) is still refused, and a workspace file's video is checked by the same parser.
