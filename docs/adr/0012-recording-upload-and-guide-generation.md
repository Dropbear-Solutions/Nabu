# 12. Recording upload and template-based guide generation

- Status: Accepted
- Date: 2026-12-06

## Context

The brief describes the upload (CAP-08): on Stop the extension creates a recording, uploads each step as
`multipart/form-data` (JSON + PNG), then completes it, and the server builds the guide in a job. Step text comes from
templates with no AI (GEN-02), noise is merged (GEN-03), the title is generated (GEN-04), and thumbnails are made in
the background (GEN-07). Password values must appear nowhere: not in the database, logs, exports or network payloads
(PRV-01). Uploads arrive over unreliable networks, so they must be safe to retry, and nobody but the recorder may see
an unfinished recording.

## Decision

**API.** Under `/api/v1/recordings`:

| Call | Result |
|---|---|
| `POST /` | 201 with the recording (`status: Uploading`). Current workspace from `X-Nabu-Workspace`; Editors and above. |
| `POST /{id}/steps` | 204. Form part `event`: the event JSON (as a field or a JSON file part); part `image`: PNG, JPEG or WebP, optional. Re-sending a sequence number replaces that event and its screenshot. |
| `POST /{id}/complete` | 202 (`status: Generating`). Optional JSON body `{ "eventCount": n }`: if any of sequences 1..n is missing, 409 with `missingSequences`, so a lost upload is re-sent instead of silently missing. Completing twice queues one job. |
| `GET /{id}` | `status` (`Uploading`, `Generating`, `Complete`, `Failed`), and when complete `guideId`, `guideUrl` and `editorUrl`; when failed, a `failureReason` written for the person. |

Every `{recordingId}` route uses the `RecordingOwner` policy: only the person who made the recording, while they are
still an Editor or above in its workspace. Anyone else gets 404 with the body of a recording that does not exist; the
IDOR suite enumerates these routes like the guide routes (ADR 0011). Cookie calls need the antiforgery header, bearer
calls do not. Calls are rate-limited per user (`RateLimiting:RecordingPermitLimit`, default 600 a minute); the rate
limiter now runs after authentication, so every per-user limit counts users rather than client addresses.

**Event format, version 1.** One JSON object per event: `version`, `sequence` (1..9999), `type` (`click`,
`doubleClick`, `input`, `select`, `check`, `navigate`), `timestamp`, `url`, `title`, `viewport` and
`devicePixelRatio`, `target` (`tag`, `role`, `label`, `text`, `selector`, `inputType`, `autocomplete`,
`boundingBox` in CSS pixels), and per type `value` (input), `masked` (input), `option` (select) or `checked` (check).
`input` is a committed value (change or blur), never keystrokes. The server re-serialises what it accepts, so unknown
properties are never stored, strings are trimmed, capped and stripped of control characters, and integers are not
accepted for `type`.

**PRV-01 on the server too.** The extension never sends password values (M7), but the server does not rely on it: for
an input whose `inputType` is `password`, whose `autocomplete` contains `current-password`, `new-password` or
`one-time-code`, or which the extension marked `masked`, the value and the element's text are dropped before
anything is stored or logged. The step reads "Enter your password in **Password**" (or "the one-time code"). An
integration test uploads a sentinel password through every one of these paths, then searches every text column of
every table, every stored file, the log and the API responses for it.

**Screenshots.** Uploaded images go through the image processor (signature check, pixel limit, decode and re-encode,
metadata stripped) and are stored losslessly as WebP under `recordings/{recordingId}/`, at most 25 MB and 8192 px a
side. A recording holds at most 1,000 events and a guide at most 500 steps.

**Generation is a job.** `complete` claims the `Uploading → Generating` transition and enqueues `GenerateGuideJob` in
one transaction. The job checks the recorder may still record, plans the steps (`GuidePlanner`, Core), copies each
screenshot to `guides/{guideId}/…`, and saves the guide, its steps, the recording's `Complete` state and a
`RenderStepImagesJob` in one transaction. **The guide takes the recording's id** and the copies take keys derived
from the upload keys, so a retried job overwrites rather than duplicating. Generated HTML goes through the rich text
sanitiser like any other instruction. Uploaded events and screenshots are deleted as soon as the guide exists, or as
soon as generation is refused. `RenderStepImagesJob` renders every step's 400 px thumbnail and flattened image
(GEN-07, ADR 0011), so neither the library nor viewers wait for rendering.

**Planning (GEN-01 to GEN-04).** Noise first: clicks on `body`/`html` or zero-size elements are dropped; a
`doubleClick`, or two clicks on the same element within 500 ms, is one "Double-click" step; a click into a text field
followed by input into it is one Type step (consecutive inputs keep the last value); a click followed by the select or
checkbox change it caused is one step; a navigation within 10 s of a click, or to the page the previous step was on,
is part of that step. Then templates: "Click the **Save** button" (button, link or tab when the role is known), "Type
"x" into **Email**", "Select **Travel** from **Category**", "Check **Remember me**", "Go to [Title](url)", and
"Click here" flagged `NeedsReview` when an element has no usable name. The highlight is the target's bounding box
scaled by `imageWidth / viewport.width` (else the device pixel ratio) and clamped to the image; navigation steps have
none. The title is "How to {verb phrase} in {Site}" from the last click whose label starts with a verb ("Submit
expense" → "submit expense"; "New invoice" → "create a new invoice"; a link or tab → "open …"), skipping generic
labels such as OK, Cancel or Next; the site is the registrable domain's name ("expenses.example.com" → "Example",
"www.contoso.co.uk" → "Contoso"). Otherwise it is "Guide for {domain} — {yyyy-MM-dd}".

**Housekeeping.** `RecordingCleanupTask` (hourly maintenance) deletes uploads not completed within 24 hours, fails
generations stuck for 6 hours (a worker that stopped on the final attempt), deletes leftover events of finished
recordings, and removes finished recording records after 30 days.

## Consequences

- The extension can retry any call safely, and learns about lost uploads before the guide is generated.
- Guide generation is deterministic and testable without a browser: the planner and templates are plain Core code
  with unit tests, and the HTTP flow is covered end to end by integration tests.
- A guide id equals its recording id. Nothing relies on this outside generation, and manual guides get fresh ids.
- Template text is English only for now; localisation of generated text can replace `IStepTextGenerator` later
  (GEN-09 and the AI options plug in at the same seam).

## Amendment (ADR 0080, 2026-12-10): the date in a generated title

L10N-06: "Guide for {domain} — {date}" ends with the recorder's day, in their time zone and culture, written as the
app writes dates ("6 Dec 2026" in English), not `yyyy-MM-dd`.

*Amended 2026-12-10:* (NFR-08) A generation that fails for good (every attempt failed, as opposed to one that is
refused) keeps the recording's uploaded events and screenshots for 7 days, so that it can be tried again: by an Owner
or Admin of the workspace (Try again on the dashboard) or by the operator (`jobs retry`). Trying again puts the
recording back to `Generating` and its job back in the queue; once the screenshots are gone it is refused, with a
message to record again. `RecordingCleanupTask` deletes them after the 7 days, and leaves alone a recording whose
generation job waits or runs.
