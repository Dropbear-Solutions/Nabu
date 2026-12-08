# 13. The browser extension

- Status: Accepted
- Date: 2026-12-06

## Context

The brief asks for a Manifest V3 extension for Chrome and Edge from one codebase (CAP-18), written in TypeScript and
built with Vite, with no jQuery or other framework in content scripts. It must point at any self-hosted server
(CAP-25), sign in with OpenID Connect authorization code + PKCE through `chrome.identity.launchWebAuthFlow` and never
store a password (SEC-09), capture clicks with screenshots and element metadata, committed text, selects, checkboxes
and navigation (CAP-01 to CAP-06, CAP-10), never capture password values (PRV-01, CAP-05), survive service worker
restarts by keeping in-progress recordings in IndexedDB, and upload them to the API from ADR 0012 (CAP-08).

## Decision

**Layout.** `src/extension` holds three entry points: the service worker (`src/background`, an ES module), the
content script (`src/content`, built as one classic script because `chrome.scripting.executeScript` cannot load
modules), and the popup and options pages (`src/popup`, `src/options`, Bootstrap 5.3 bundled locally, no CDN).
`scripts/build.mjs` runs Vite three times and writes `manifest.json`; `dist/chrome` and `dist/edge` are the same
package, built as two folders and two `.zip` files so each store gets its own upload. The zips have fixed timestamps,
so a build is reproducible.

**Permissions.** `activeTab`, `scripting`, `storage`, `identity` and `tabs`, plus `optional_host_permissions`. Host
access is requested at run time: the server's origin when it is added in Settings, and access to all sites once,
from the popup, before the first recording (the person's answer to the brief's question). The all-sites request is
`<all_urls>`, not `http://*/*` and `https://*/*`: Chrome refuses `captureVisibleTab` unless the extension holds
`<all_urls>` or a fresh `activeTab` grant, and `activeTab` is lost when the process moves to another site. An
end-to-end test caught this; the patterns looked equivalent but screenshots silently stopped.

**Content script only while recording.** The recorder is injected with `chrome.scripting.executeScript` into the
recorded tab when recording starts, again after each page load in that tab, and into tabs it opens (CAP-06). It is
told to detach when recording stops. Nothing is declared in `content_scripts`, so no page runs Nabu code otherwise.
The script listens in the capture phase and ignores untrusted (script-dispatched) events.

**Capture.** A click is reported on `pointerdown` (a `click` without one, such as keyboard activation, is reported
on `click`), so the screenshot shows the page before it reacts. Typing is reported once when committed: on `change`,
on leaving the field, on Enter, or just before the next click, so steps stay in the order the person acted. The
target's metadata follows the brief: tag, ARIA role, accessible name (aria-labelledby, aria-label, label, text up to
80 characters, title, placeholder), a stable selector (stable id, test id, name, or a short structural path) and the
bounding box in CSS pixels with the device pixel ratio. Screenshots are PNGs from `captureVisibleTab`, queued so at
most about two are taken a second, with requests within 300 ms for the same tab sharing one, but never across a
page load or route change; the highlight is not drawn into the image (the server keeps it as a layer, IMG-08).
`captureVisibleTab` takes whatever tab is in front, so a screenshot is taken only while the recorded tab is the
active tab of a window that is not minimised, checked before and after the capture; otherwise the step is kept
without one (PRV-01). The end-to-end test found this: with the extension's page open in a second tab, early steps
carried pictures of that tab. It now checks that every screenshot shows the recorded page. Chrome cannot capture a
tab while it swaps one page for the next, which is when a click that submits a form asks for its screenshot (the
end-to-end test found this too, now and then). Such a click gets the tab's newest screenshot of the same page
instead: the page a moment before. It is never one from another page, from before recording started or resumed,
or from a capture refused because the tab was not showing. Navigations are recorded from `tabs.onUpdated`,
including SPA route changes, and a navigation within 10 seconds of a click gets no screenshot of its own because
the server merges it.

**Passwords (PRV-01).** A field is sensitive when it is `type=password`, was ever `type=password` (a "show password"
toggle), has `autocomplete` `current-password`, `new-password` or `one-time-code`, or has a name or id that says
password, PIN, OTP or CVV. The recorder never reads the value of a sensitive field, not even to compare it: the step
is sent with `masked: true` and no value. A unit test replaces the field's `value` getter with a counter and fails if
the recorder reads it; the end-to-end test types a sentinel password and searches the extension's storage, every
request body the server received, every text column, every stored file and the log for it. The server drops such
values too (ADR 0012).

**State.** The service worker can be stopped at any time, so it keeps no state in memory that matters. Settings and
tokens are in `chrome.storage`: the access token in `storage.session` (memory only), the refresh token in
`storage.local`. The recording and its events, screenshots included (as bytes), are in IndexedDB and are written
before anything else happens. Changes are applied one at a time in arrival order. When the worker starts it restores
the badge and resumes an interrupted upload.

**Upload.** On Stop the events are numbered 1..n in order (deleted steps leave no gaps) and uploaded one by one with
progress saved after each, so an interrupted upload resumes where it stopped. Network errors, 408, 429 and 5xx are
retried three times with back-off; a 401 refreshes the token once. `complete` sends `eventCount`, and missing
sequences are sent again. The local copy is deleted only when the server reports the guide, and the editor opens
only if its address is on the signed-in server. A failed upload stays local with Try again and Discard.

**Messages.** Only extension pages may send commands to the service worker (checked by sender URL), and only the top
frame of a recorded tab may report events. Web pages cannot message the extension (no `externally_connectable`).

**Tests.** Vitest unit tests (happy-dom for the content script, Node for the service worker code, fake-indexeddb)
and a Playwright end-to-end suite in .NET (`tests/Nabu.E2ETests`) that runs the server on HTTPS with Kestrel, loads
`dist/e2e` into Chromium, signs in through the real OpenID Connect flow, records a page and checks the guide. The
`dist/e2e` build adds a fixed public key (so the extension ID, and therefore the redirect URI, is known) and grants
host access at install. It is never distributed.

## Consequences

- People see one broad permission prompt ("read and change all your data on all websites") on their first
  recording. The documentation explains why, and the recorder still runs only in the recorded tab while recording.
- Each distribution channel gives the extension its own ID, so administrators add one redirect URI per channel.
- Firefox (CAP-19) needs a different identity flow and is left for v1.
- The recorder runs in the top frame only: clicks inside iframes are not recorded yet, and targets inside Shadow DOM
  are recorded as their host element (CAP-14, CAP-15, both v1).
