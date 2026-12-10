# 49. The side panel: guides for the site you are on, and the library's search

- Status: Accepted; amended by ADR 0076 (the person may choose to send the page's address, without its query and
  fragment, so that guides with a step on that page come first); amended 2026-12-10 (the service worker's text is in
  messages too, L10N-01)
- Date: 2026-12-07
- Requirement: GUI-01, GUI-02 (with BRD-06 for its colours)
- Builds on: ADR 0013 (the browser extension), ADR 0029 (localisation), ADR 0030 (colour modes), ADR 0048 (Firefox)

## Context

People look for a guide while they work in the application it is about. Going to the Nabu library and searching there
takes them away from the page. GUI-01 asks for a panel beside the page that lists the workspace's guides for the site
in front of them, most relevant first; GUI-02 asks for the library's search in the same panel. Chrome and Edge have a
side panel API for extensions; Firefox has a sidebar. The extension had no text of its own outside English source
code, and no light or dark mode.

## Decision

**Where it lives.** One page, `sidepanel/sidepanel.html`, shown as Chrome's and Edge's side panel (`side_panel` and the
`sidePanel` permission) and as Firefox's sidebar (`sidebar_action`). **Guides for this site** in the popup opens it
(`chrome.sidePanel.open` for the window, or `sidebarAction.open` in Firefox; both need the person's click, which the
popup's button is). It also stays in the browser's own side panel and sidebar menus. Nothing opens it by itself.

**What it lists (GUI-01).** The guides of the workspace chosen in the extension that the person may see, for the site of
the tab in front of the window:

- The extension asks the library API (`GET /api/v1/guides?domain=…&pageSize=20`, with the extension's sign-in) for
  guides recorded on the tab's host, on the same host without (or with) `www.`, and on the domain one level up
  (`app.example.com` also shows guides recorded on `example.com`). The requests run at the same time.
- Guides are ranked by how close their site is (the tab's own host first), then published before in review before
  drafts, then the most recently updated first. Archived guides are left out by the library. At most 20 are shown,
  with the total.
- The list follows the person: another tab, another page in the same tab, or another window, a moment later (pages
  change in bursts).
- Only the host name goes to the server, only while the panel is open, and only to the person's own Nabu server. The
  panel does not read the page. Site lists (ADR 0046) do not apply: they stop recording, not help, so a blocked site
  still shows its guides.

**Searching (GUI-02).** The search box sends the words to the library's own search (`GET /api/v1/guides?q=…`, LIB-02),
which searches titles, descriptions and step text, and shows the results in the library's order above the site's
list. **Clear** or Esc in the box removes them.

**Opening a guide.** Each guide is a link to it on the server (`/guides/{id}`), opened in a new tab. The server checks
who may see it, as for any link, so the panel shows nothing a person could not open.

**Keyboard and screen readers.** The panel is ordinary HTML: a labelled search form, headings for each list, and lists
of links. Every control is reached with Tab and used with Enter. Each link is named "Open … in a new tab" and described
by the guide's status, steps, owner and date. The line above each list, which says how many guides there are or why
there are none, is a polite live region.

**The extension's own text (i18n).** All the extension's text is in `public/_locales/en/messages.json`, the
WebExtension i18n that Chrome, Edge and Firefox share, with English as the default locale. The manifest names its text
with `__MSG_…__`; the pages name theirs with `data-i18n` attributes (and `data-i18n-placeholder`, `-aria-label` and
`-title`), filled in when the page loads; scripts call `t(key, …)`. Placeholders are named (`$P1$`, `$P2$`), as every
browser reads them. A unit test checks that every key used has an English message and every message is used. Another
language is a `_locales/{language}/messages.json` of its own; the browser picks it. Some messages from the service
worker (errors from the recorder and the uploads) are still English in the code; they move to messages with L10N-03.

*Amended 2026-12-10:* they now have (L10N-01). Every word the extension shows is a message, including the countdown
and recording indicator in the recorded page (the content script calls `t()`: `chrome.i18n` works in content scripts
in every browser), the toolbar badge's REC and UP, the popup's last step ("Click “Save”", with key names such as Ctrl
translated, as the server's step text does), a workspace role in the settings, and the errors of "Capture for step N"
(EDT-10, ADR 0076), which the bridge passes on to the guide editor in the browser's language.

- **Text the background makes for a page crosses as a message, not as words.** A `Wording` is a message's key and its
  substitutions (`msg('errorHttpStatus', 502)`), or a string for words that came from elsewhere (what the server said,
  the browser's own error), kept as they are. The errors a person reads (`RecorderError`, `SignInError`, `ApiError`)
  extend `LocalisedError`, which carries its wording; the service worker answers a failed command with the wording
  and the words it used (`failure()` in `shared/messaging.ts`), and `send()` puts the wording into words in the page,
  in the browser's language. The last step, an account that could not be loaded, and why an upload failed (kept with
  the recording in IndexedDB) are wordings too, so they are put into words each time they are shown. Recordings kept
  before this have English strings, which are shown as they are.
- **Fallbacks.** A message a language lacks is the English one (the default locale). A message the page does not know
  gives the words the service worker used; an error that is not the extension's own (from the browser) shows its own
  words; anything else is "Something went wrong.".
- **Plurals** stay two messages ("1 step" and "$P1$ steps"): the WebExtension i18n has no plural forms.
- **Left in English, because no person reads them:** why a screenshot was skipped (`CaptureSkipped` now carries a
  reason such as `not-showing`, not text; the step is kept without a picture), errors that only say a page or the
  browser's storage did not answer, and the managed schema's titles, which are for administrators' tools and cannot
  name messages.
- **A unit test fails on English written where a person sees it** (`test/shared/text.test.ts`, like the server's
  `ScriptTextTests`): string literals given to the overlay's `element()` and `button()`, assigned to `textContent`,
  `title`, `placeholder` and the like, set as `aria-label` or another ARIA text attribute, passed to `confirm()` or a
  page's `showError()`, or given to an error's constructor, in every file of `src`; and text in the pages' HTML
  without `data-i18n`. It reads the code with the parser Vite already has, so it needs no new package.

**Light or dark, like the web app (BRD-06).** `GET /api/v1/me` returns the person's `colourMode` (`System`, `Light` or
`Dark`, ADR 0030). The popup, the options page and the side panel apply it with Bootstrap's `data-bs-theme`, and keep it
in the page's own storage so the next page opens in it at once. `System`, and a person not signed in, follow the
device's setting, and change with it.

## Consequences

- The workspace's guides are one click from the page they are about, in Chrome, Edge and Firefox.
- The panel shows a site's guides only when they were recorded there: a guide written by hand has no site, and is found
  with the search.
- The extension asks for one more permission in Chrome and Edge, `sidePanel`, which shows no prompt.
- While the panel is open, the server sees the host names of the pages the person views. This is the person's own
  server, and closing the panel stops it.
- Translating the extension is a matter of adding message files; the browser chooses the language, not the web app's
  setting.
