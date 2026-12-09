# 45. Recording API v1.1: client step ids, chunked screenshots and the offline queue

- Status: Accepted
- Date: 2026-12-07
- Requirement: CAP-09, NFR-06, NFR-07 (with CAP-11, CAP-12, CAP-13, CAP-17 and CAP-26, which the new format carries)
- Builds on: ADR 0012 (recording upload and generation), ADR 0013 (the browser extension)
- Design change: D8 of the v1 gap report

## Context

The v0.1 extension numbers a recording's events 1..n when it uploads them, and the server is idempotent per
`(recording, sequence)` (ADR 0012). That is enough to resume one upload, but not for v1: a recording must survive any
network failure, wait on the computer for as long as it takes, and upload by itself when the server is back (CAP-09,
NFR-06); large screenshots must go up in pieces that resume (NFR-07); and the Windows desktop recorder of v1.0 (WP-18)
will upload through the same API. The new kinds of step (key presses, tab switches, screenshots taken on request) do
not exist in event format 1. And extensions update themselves from the store while self-hosted servers do not: a new
extension must still upload to a v0.1 server, and a v0.1 extension to a new one.

## Decision

**Versioning.** Addresses stay under `/api/v1`. `GET /api/v1/server-info` keeps `apiVersion: 1` (the major version in
the address) and adds `apiMinorVersion`, which counts additions to v1: `1` is recording API v1.1. Servers before it do
not send it, which clients read as 0. Every v0.1 call is unchanged and keeps working for v0.1 extensions.

**Client step ids, and the order sent explicitly.** A step gets a UUID when it is captured, kept with it in IndexedDB.

| Call | Result |
|---|---|
| `POST /recordings` | Optional JSON body `{ "source": "browser", "clientId": "…" }`. 201 for a new recording; 200 with the same recording when this person already started one with that `clientId` (the answer was lost), 409 if that was in another workspace. `source` is `browser` (the default); `desktop` is for the desktop recorder, refused (400) unless the server's `Features:DesktopUpload` is on (ADR 0068); anything else is 400. The response adds `source`. |
| `PUT /recordings/{id}/steps/{stepId}` | `multipart/form-data`: `event` (format version 2) and either `image` (the screenshot, up to 25 MB as before) or `imageBytes` (the size of a screenshot that follows in chunks). 200 with `{ id, order, hasImage, imageBytes, receivedBytes }`. Idempotent per `stepId`: sending the step again replaces its event; a new `image` replaces the screenshot; the same `imageBytes` keeps what arrived of it; neither removes it. A step keeps its order (409 otherwise) and an order belongs to one step (409). |
| `PUT /recordings/{id}/steps/{stepId}/image` | NFR-07: raw bytes with `Content-Range: bytes start-end/total`, at most 4 MB a request, `total` as announced. A chunk must start where the received bytes end: 200 with `{ receivedBytes, totalBytes, complete }`; a chunk that arrived already is accepted again and not stored; a gap is 409 with `receivedBytes`, where the client continues. A step that did not announce this size is 409 (send the step first). |
| `POST /recordings/{id}/complete` | JSON `{ "stepIds": [...] }` (v1.1) or `{ "eventCount": n }` (v0.1), not both. With step ids: steps that have not arrived and screenshots still arriving are 409 with `missingStepIds` and `missingImageStepIds`; steps the server holds that are not listed are left out of the guide and deleted. |

The event's place is its `order` (1 to 999,999; the extension sends the sequence it captured the step at, so deleted
steps leave gaps), stored in the existing `Sequence` column; generation orders by it as before. The new routes use the
`RecordingOwner` policy and are in the IDOR suite; PUTs now count against the recording rate limit like POSTs.

**Chunks.** Each chunk is stored as a blob under `recordings/{recordingId}/parts/{stepId}/{start}` (encrypted at rest
like every blob), and the row records the announced size and the bytes received, which a conditional update advances,
so two copies of the same request cannot both move it. When the last byte arrives the chunks are joined in order and
checked exactly as an image sent whole (signature, pixel limit, decoding and re-encoding with SkiaSharp, metadata
stripped); then the chunks are deleted. Chunks that do not join up, or are not an image, start the screenshot again
from byte 0 (the second case is 400). Chunks of an abandoned upload go with it (`RecordingCleanupTask`, after 24 hours);
the storage sweep removes any left over a day later, as for any unreferenced file under `recordings/`.

**Event format version 2.** Version 1 stays exactly what v0.1 extensions send to `POST …/steps`. Version 2 is taken only
by `PUT …/steps/{stepId}`: `order` instead of `sequence`, and three more kinds of event, each of which the planner turns
into a step with template text.

| Type | Fields | Step |
|---|---|---|
| `keyPress` (CAP-26) | `keys: { key, ctrl, alt, shift, meta }`, `platform` | "Press **Ctrl+S**" (on a Mac Cmd and Option), "Press **Tab** 3 times" |
| `switchTab` (CAP-11) | the page moved to: `url`, `title` | "Switch to tab: **Q4 report**" |
| `screenshot` (CAP-12) | the page: `url`, `title` | "Look at **Q4 report**", flagged for review: only the person knows why they took it |

The server keeps a key only when it is a letter or digit, a punctuation key or a named key from a list, with Ctrl, Alt
or Meta, or Enter, Escape or Tab on their own. PRV-01: nothing pressed in a password, one-time-code or masked field is
kept, whatever the client sends; a tab switch or a screenshot keeps no element. The planner drops Enter, Escape and Tab
in a text field (Enter there commits the typing, as before), counts a key pressed again within 3 s, merges Enter on a
button into the click it causes and a navigation within 10 s of a key press into it, collapses tab switches with
nothing done in between, and drops a switch to the page the previous step was on or opened. `StepActionType` gains
`KeyPress = 5`, `SwitchTab = 6` and `Screenshot = 7`; the guide file names them `keyPress`, `switchTab` and
`screenshot`, which older readers treat as `manual`.

**Migration** (`RecordingApiV11`, forward only). `Recordings` gains `Source` (0, browser, for every existing row) and a
nullable `ClientId`, unique per person; `RecordingEvents` gains a nullable `ClientId`, unique per recording, and the
chunk progress `ImageUploadBytes` and `ImageReceivedBytes`. Existing rows keep their sequence numbers and have no client
ids; an upload a v0.1 extension started before the upgrade completes with the v0.1 calls.

**The offline queue (extension).** Recordings stay in IndexedDB until the server reports the guide, and several can
wait; starting a new recording does not wait for them.

- One upload at a time, oldest first. Progress is saved after every step and every chunk, and an upload interrupted by
  a stopped service worker continues when the worker starts again.
- A transient failure (network, 408, 429, 5xx, a token that cannot be refreshed) puts the recording back in the queue:
  the next attempt is after 30 s, doubling to an hour, ±20 %, and never sooner than a `Retry-After`. A `chrome.alarms`
  alarm wakes the service worker for it, also after the browser restarts, and the browser going back online retries
  every waiting recording at once.
- A refusal (400, 403, a generation the server failed) waits for the person: Retry now, or Discard. An upload refused
  because the sign-in expired continues by itself once the person signs in to that server again. A recording the
  server no longer has (an upload abandoned for a day is deleted) is started again there.
- The protocol is chosen once per server recording from `apiMinorVersion`: v1.1 servers get the calls above, with
  screenshots over 2 MB in 1 MB chunks; v0.1 servers get the v0.1 calls without the step kinds they do not know (a
  recording made only of those is refused with a message to upgrade the server). Recordings from before this version
  get their step ids before anything is sent, so every retry sends the same ones.
- The popup lists pending uploads with their progress, the reason of the last failure and when the next attempt is,
  with Retry now and Discard (which asks first, and stops an upload that is running). A guide that finishes more than
  five minutes after the recording stopped opens in a background tab.
- The extension asks for two more permissions, neither of which shows a prompt: `alarms`, and `unlimitedStorage` so a
  queue of recordings with screenshots does not hit the storage quota.

**The rest of the extension's v1 capture** (amends ADR 0013).

- CAP-11: the recording follows the person to any tab or window of the same browser that shows a page Nabu may record
  (one function, `isRecordable`, decides it, and is where the site lists of CAP-16 will go), with a "Switch to tab"
  step and a screenshot of that tab. The browser's pages, the extension's pages, protected sites and tabs of the other
  kind (private or not) are not followed, and nothing in them is captured: screenshots now also check the tab's
  address. A tab a recorded page opened and the browser shows at once is not a switch: its page load is merged into the
  click, as before.
- CAP-12 and CAP-17: `chrome.commands` with Alt+Shift+R (start with the countdown, or stop), Alt+Shift+S (a screenshot
  step) and Alt+Shift+Z (delete the last step: Chrome allows no Backspace in shortcuts), changeable at
  `chrome://extensions/shortcuts` and shown in the popup. A screenshot taken on request is always taken fresh.
- CAP-13: a 3-2-1 countdown, which Esc cancels, and a small indicator with Pause or Resume and Stop, which can be
  dragged aside. Both live in a closed shadow root on a host styled inline with `!important`, so the page can neither
  read nor restyle them, and the recorder ignores events on them. Before every capture the service worker asks the
  page to hide them, and the page answers once a frame without them has been painted (two animation frames); a page
  that does not answer within 1.5 s is not captured.
- CAP-26: the content script reports key combinations with Ctrl, Meta or Alt, and Enter, Escape and Tab outside text
  fields, never in a sensitive field and without reading it; editing shortcuts in text fields, Alt alone in a text
  field, AltGr, held keys and composition are left out.

## Consequences

- A lost answer, a dead network or a restarted browser no longer loses a recording or duplicates a step: every call can
  be repeated, and the server's answer says where to continue.
- A new extension uploads to a v0.1 server, without key presses, tab switches and screenshots on request; a v0.1
  extension uploads to a new server as before. Removing the v0.1 calls is for the deprecation policy of EXT-02.
- The desktop recorder (v1.0) starts recordings with `source: desktop` and adds its app, control, capture and point
  details to format 2 (ADR 0068, `apiMinorVersion` 4); the server refuses it unless `Features:DesktopUpload` is on.
- Recordings waiting on a computer are only as safe as that computer's browser profile: clearing the extension's data
  or uninstalling it deletes them. The popup says they are kept on this computer.
- Generated text for the new steps is English, like the other templates (L10N-03 comes with M21).
- Frames (CAP-14), Shadow DOM targets (CAP-15), site lists (CAP-16), managed configuration (ADM-08), Firefox (CAP-19) and
  the side panel are not part of this; the content script, `isRecordable` and the command handlers are where they plug
  in.
