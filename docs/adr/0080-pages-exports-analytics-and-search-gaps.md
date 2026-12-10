# 80. Pages, exports, analytics and search: closing the v1.0 gaps

- Status: Accepted
- Date: 2026-12-10
- Requirement: LIB-02, NFR-03, PAG-02, PAG-03, DEP-12, BRD-04, SHR-10, L10N-06, ANL-01, ANL-02, ANL-06, SEC-15
- Builds on: ADR 0012 (generated titles), ADR 0022 (the outbox), ADR 0058 (published versions), ADR 0063 (analytics),
  ADR 0066 ("Made with Nabu"), ADR 0070 (search at 100,000 guides), ADR 0074 (pages parity)
- Amends: ADR 0012 (the date in a generated title), ADR 0063 (readings go through the outbox; see its amendment)

## Context

An audit of the brief against the code found gaps in pages, exports, analytics and search:

- A page's blocks were searched with `LIKE`, block by block. That is too slow for NFR-03's 500 ms.
- A guide shown on a page showed editors the guide's draft, and in a folder that needs approvals it could show
  readers a version nobody approved (PAG-03).
- A page's images, videos and files came from the page's own addresses, not from short-lived signed URLs as guide
  images do. Smaller copies of page images were made on first request (PAG-02).
- The air-gapped install still offered YouTube and Vimeo videos on pages.
- Exports did not carry "Made with Nabu" (BRD-04, v1.0 acceptance criterion 13).
- The viewer's Print button printed the viewer with `@media print`, not the layout of the PDF (SHR-10).
- Exports, the AI allowance message and generated titles wrote dates in ISO form or in the server's culture
  (L10N-06).
- A reading did not say how the guide was shown (ANL-01).
- Readings were written by the request, beside the outbox. The brief says the outbox feeds analytics and nothing
  writes to it directly.
- The library API paged by number only. NFR-03 asks for keyset paging.

## Decision

**Every word of a page in one indexed table (LIB-02, NFR-03).** `PageSearchTexts` holds a page's title and the text
of its blocks: headings, rich text, callouts, captions, alternative text and file names. Two triggers keep it up to
date, as `Guides.SearchText` is kept (ADR 0070), whatever writes the rows. It is a table of its own, not a column of
`Pages`: block edits then never change the page's row, so they never change its `rowVersion` and cause a 409 for
someone editing the title. A full-text index on it is made at start-up, and each searched word is looked up once
into a temporary table, as for guides. Without Full-Text Search, simple matching applies the same rule.

**A page shows the version of a guide its readers read (PAG-03).** A guide on a page shows, to everyone, the version
the page's readers get: the approved version in a folder that needs approvals, the guide itself elsewhere. Editors see
the same, with a note and a link to the draft. A guide never approved shows that it waits for approval, and editors
get the link. Page exports follow the viewer.

**Page files through signed media URLs (PAG-02, SEC-15).** A page's images, videos and files come from the signed
`/media` URLs guide images use. The URL names the page and its audience. On every request the media endpoint checks
that the person, or the link, can still read the page, and that the file is still on it. The old page addresses and
those under a share link check access and redirect, so links already handed out keep working. An expired share link
now stops its image URLs at once, as a revoked one does, for guides and pages. Readers of a guide's published version
may now get the smaller copies of its images, as editors could. Smaller copies of page images are made in the
background when an image is uploaded.

**The air-gapped install offers uploaded videos only (DEP-12).** Its Compose overlay sets
`Pages__AllowExternalVideos=false`.

**"Made with Nabu" in exports (BRD-04).** PDF, Word and HTML exports carry the credit when the workspace's setting is
on (the default, ADR 0066): in the PDF footer, on its own line in the Word footer, and at the end of the HTML page.
Markdown and the guide file stay plain.

**Print is the PDF's layout (SHR-10).** Print in the viewer, a share link or an embed opens `/guides/{id}/print` or
`/s/{token}/print` in a new tab. That page is the guide laid out by the PDF's print view, for the person reading it,
under the viewer's rules: permission, the link's password, sign-in and expiry, and the published version for
readers. Its images are the reader's own image addresses. Its style carries a nonce, and its one script prints the
page once it has loaded. The page sends its own strict Content Security Policy. The browser's own Print still prints
the viewer, through `@media print`.

**Dates in the person's culture and time zone (L10N-06).** Exports and the print view write "updated" as the day in
the requester's time zone and culture. The AI allowance message names the day AI comes back in the person's time zone.
A generated title without a clear purpose ends with the recorder's day in their culture ("6 Dec 2026" in English),
not `yyyy-MM-dd`: this replaces ADR 0012's format. The medium date pattern moves to `Nabu.Core` (`LocalDates`), so
background jobs and pages share it.

**How a guide was shown (ANL-01).** A reading of a guide keeps its viewer mode (all steps, step by step, or text only)
in the nullable `GuideViews.Mode`. The guide's report and `GET /api/v1/guides/{id}/analytics` (`viewerModes`) count
the period's readings each way. Readings from before have none.

**Readings through the outbox (ANL-01, ANL-06, WP-1.2).** The request decides whether a reading counts and writes one
small `item.viewed` outbox row. A subscriber writes the reading, its day and the total, once. The details, and what
stays in the request so that no personal data reaches the outbox under Anonymous or Off, are in ADR 0063's amendment.

**Keyset paging for the library API (NFR-03).** `GET /api/v1/guides` answers `nextCursor`, and `GET /api/v1/pages` the
`X-Next-Cursor` header. Sent back as `cursor`, it asks for the items after the last one received. A cursor is the
order and the last item's place in it: its date or title, and its ID. It is base64url and opaque to callers. The next
page is found by the order's index however deep, and an item that leaves the list meanwhile does not shift it.
`page` and `pageSize` stay. "Most viewed", and guides on a site's page first (GUI-01), page by number only: their
order depends on figures that change between requests. A cursor from another order, or for those, is refused (400).
The library pages in the browser keep their page numbers. Amended in the third gap check: the library's "Next" link (and the number of the next page) also carries `after`, the next page's cursor, so paging on in the browser finds each page by the index however deep. A cursor that does not fit the order is ignored and the number is used; numbers further away, and "Previous", go by number. `apiMinorVersion` 5 covers `viewerModes` and cursors.

## Consequences

- Upgrading fills `PageSearchTexts` for every page; the full-text index is populated in the background after the
  next start, so a search may miss pages for a few minutes.
- Three migrations: `PageSearchText`, `GuideViewMode` and `ViewEventId`. All are additive.
- Old page file addresses keep working, but each request now redirects once.
- Exports of a workspace that keeps the default setting gain a line of text in their footers.
- A printed guide opens a new tab. People who print from the browser's menu still get the viewer's print style.
- Generated titles and dates in exports read differently from before; nothing stored changes.
- Counts appear a moment after a guide is read, once the job worker delivers the outbox row. A server with no job
  worker counts nothing until one runs.
- Clients that page by number keep working. Clients that follow cursors stop paying for deep pages.
