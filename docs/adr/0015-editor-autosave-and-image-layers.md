# 15. The editor: autosave, concurrency, undoable deletes and image layers

- Status: Accepted; amended by ADR 0027 (a duplicated step shares its image), ADR 0028 (renditions stored by what they show) and ADR 0055 (annotations: view version 2)
- Date: 2026-12-06
- Requirement: EDT-01, EDT-02, EDT-03, EDT-04, EDT-05, IMG-01, IMG-02, IMG-03, IMG-08, PRV-02, NFR-02, NFR-14

## Context

A generated guide is rarely right first time. Editors change the text, reorder, delete, duplicate and add steps,
and adjust screenshots by moving the highlight, cropping and blurring. Changes save automatically and a status
shows when there are unsaved ones (EDT-05). Annotations are layers over a kept original (IMG-08). A blurred region
must never be recoverable by a reader (PRV-02, ADR 0011). The page runs under the strict CSP (no inline script or
style), and a guide with 50 steps must open in under 2 seconds (NFR-02).

## Decision

**One page, the public API.** `/guides/{guideId}/edit` needs the guide-edit permission. It embeds the guide as
JSON in the page and makes every change through `/api/v1/guides/{guideId}` and
`/api/v1/guides/{guideId}/steps/...` with the sign-in cookie and the antiforgery header. The editor therefore uses
exactly the API other clients use, and the IDOR suite covers every route it calls: 404 for a guide the person
cannot see, 403 for a guide they can see but not edit, and 404 for a step that belongs to another guide (409
when such a step is named as the place to insert after).

**Autosave.** Each field (title, description, each step's text) saves 800 ms after the last keystroke, and at once
when it loses focus, when the tab is hidden and before the View link navigates. Saves go through one queue, in
order, so a step change never overtakes an earlier one. Network failures, 429 and 5xx responses are retried with
backoff, honouring `Retry-After`. The status reads "All changes saved", "Unsaved changes", "Saving…", "Couldn’t
save. Retrying…" or "Not saved". The browser warns before leaving with unsaved changes.

**Optimistic concurrency, never last-write-wins.** Guide fields carry the guide's row version and each step its own.
Every step change also updates the guide's `UpdatedUtc` in the same transaction, which bumps the guide's row
version: the library's "last updated" stays true, and a stale editor cannot quietly undo someone else's reorder.
Because the editor's own step saves bump the guide version, every response returns the new guide row version and
the full ordered list of steps (id, number, row version), and the editor takes its versions from there. On a 409
the editor reloads the guide. If the field it was saving still holds the value it started from (only the version
moved), it retries with the new version. Otherwise it stops saving and asks the person to reload. Real-time
co-editing is a later idea (EDT-17).

**Delete with undo.** A delete sets `Step.DeletedUtc`. A global query filter hides deleted steps from every query:
pages, API, search, media and exports. Only the undo and purge paths ask for them, through `IgnoreQueryFilters`.
The editor shows "Step *n* deleted." with Undo for 10 seconds. The server accepts a restore for an hour, putting the
step back at its old position. A queued job then deletes the row, its renditions and the original image. The
original is kept if another step still points at it.

**Reorder and duplicate.** A reorder sends the complete list of step ids and is written in one statement. A list
that is not exactly the guide's steps is a conflict, not a partial reorder. A duplicate copies the screenshot to a
new blob, so deleting or replacing one copy never breaks the other.

**Manual steps and images.** "Add step" (at the end or below a step) creates a text-only step with action type
`Manual`. An image can be uploaded, dropped or pasted. It goes through the same pipeline as recorded screenshots
(ADR 0009, ADR 0012): size limits, type sniffing, re-encoding, metadata stripped. Replacing an image clears its
layers, since they belonged to the old picture.

**Rich text.** Quill 2 offers only the formats the server sanitiser keeps: bold, italic, underline, strike, links,
inline code, lists, quotes and code blocks. The server sanitises again (SEC-14) and derives the plain text that is
searched. Quill writes runs of spaces as `&nbsp;`; the editor turns them back into ordinary spaces before saving
so search and exports see normal words.

**Image layers (IMG-08).** The original screenshot is never changed. A step's view is stored as JSON
(`{version: 1, highlight, highlightVisible, crop, blurs}`) in image pixels. The server parses it, limits it to
50 blurs and clamps every rectangle to the image. The image editor is a Fabric.js canvas in a dialog, drawn over
the original:

- The highlight can be moved, resized or hidden (IMG-01).
- Crop and zoom are one rectangle (IMG-02). "Zoom to highlight" sets a crop around the highlight with padding,
  at the image's aspect ratio. Readers then see the cropped area at full width.
- Blurs are rectangles that can be added, moved, resized and removed (IMG-03, PRV-02).

**Who sees what.** Readers only ever get the flattened image, rendered on the server with the blur burnt in
(ADR 0011). Its source hash includes the view, so a stale rendition is never served after a change. Editors see the
original with the layers drawn by CSS (the blur preview uses `backdrop-filter`). They load it from
`/guides/{guideId}/steps/{stepId}/original`, which needs the edit permission and redirects to a freshly signed
`/media` URL. It is a stable address because the editor may stay open longer than a signed URL lives. Positions are
set through the CSSOM, so the CSP stays strict.

**Speed.** Step images load lazily and the page is built from the embedded JSON with no further requests. A
50-step guide opens in about 0.3 s in the end-to-end test, which fails above 2 s.

## Consequences

- When two people edit the same field at the same time, the second is asked to reload, and their unsaved text
  for that field is lost. Different fields and different steps merge without a prompt.
- Every step save also writes the guide's row: a small cost for a correct "last updated" and safe reorders.
- A deleted step's image stays on disk for up to an hour after the delete.
- The editor's blur is only a preview. It is not a security boundary, which is fine because only people who can
  edit the guide, and so can open the original anyway, see it. Readers' images are always flattened on the
  server.
