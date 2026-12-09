# 46. Frames, Shadow DOM, and the sites the extension may record

- Status: Accepted; amended by ADR 0076 (the recorder is also registered for every frame while recording; clicks into
  frames it cannot reach are noted steps; recording pauses on a blocked site)
- Date: 2026-12-07
- Requirement: CAP-14, CAP-15, CAP-16
- Builds on: ADR 0013 (the browser extension), ADR 0045 (recording API v1.1, where `isRecordable` was introduced)
- Related: ADR 0047 (strict mode, the recording policy and managed configuration)

## Context

The v1 recorder runs only in the page itself. Business applications often embed other pages in frames: a payment form
from a payment provider, a report from a reporting server, a help desk widget. Clicks there were lost. Modern web apps
are also built from web components, whose content lives in shadow roots. A listener on the page sees an event from a
shadow root as if it happened on the component's host element, so the step said "Click **my-date-picker**" instead of
"Click **15 March**". Finally, organisations need to say where the extension must never record (a bank, an HR system),
or where only it may record. Each of these touches the same places: where the content script runs, which events count,
and which screenshots may be taken.

## Decision

**Frames (CAP-14).** The content script runs in every frame of a recorded tab that shows a page Nabu may record,
including frames from other sites. The service worker lists the frames with `chrome.webNavigation.getAllFrames` and
injects with `chrome.scripting.executeScript` and `frameIds`, parents before children. A frame that loads later
(`webNavigation.onCompleted`) gets the recorder too. This needs the `webNavigation` permission; its warning in Chrome and
Edge is the one `tabs` already shows ("Read your browsing history"), so people see no new prompt. Frames are injected at
run time, never declared in the manifest, so a page that is not being recorded never runs Nabu's code.

- **Coordinates.** Each frame reports its events in its own viewport. The recorder in each parent frame measures the
  content box of every frame element in it (inside border and padding, scaled when a CSS transform draws it at another
  size). The service worker walks from the frame up to the page and moves the box through each level, cutting it to
  what each frame shows. The event then carries the top page's address, title and viewport, because a guide is about
  the page the person sees. A frame that cannot be placed keeps its step, without a highlight or a selector.
- **Which frame element is which.** Firefox gives content scripts `runtime.getFrameId(element)`. Chrome and Edge do not.
  So, when the service worker injects a frame, it first runs a small function there that posts the frame's id to its
  parent window (`{ __nabuFrame: id }`); the parent's recorder links the id to the window that sent it, which is the
  frame element's `contentWindow`, and stops the message from reaching the page's own listeners. A frame element whose
  frame never said who it is gets the id -1. In strict mode it is blurred whole (ADR 0047).
- **Selectors.** An element in a frame gets the frame elements' selectors first, joined with ` >>> `, for example
  `#checkout >>> #pay`. This is the "deep" combinator Puppeteer and Chrome's own recorder read. Only the server and the
  editor read these selectors; nothing runs them as CSS.
- **Screenshots** stay screenshots of the whole tab, taken once (`captureVisibleTab`). What must be blurred in a frame
  is measured in the frame and moved out the same way (ADR 0047).
- A frame's page can lie about its id, as it can draw its text as an image. Nabu protects data from being captured by
  accident. It does not protect data from a page that wants it seen.

**Open Shadow DOM (CAP-15).** The recorder reads `event.composedPath()`, whose first element is the element the event
happened on, inside any open shadow roots. Events that do not cross a shadow boundary (`change`) are also listened to on
each open shadow root the person works in. Labels and `aria-labelledby` are looked up in the element's own shadow
root, and the search for the interactive element goes on from a shadow root to its host, so an icon in a web component
inside a link is about the link. An element in a shadow root gets its host's selector, then ` >>> `, then its selector
inside the root. A **closed** shadow root cannot be looked into: the browser leaves it out of the composed path, and its
host is what is recorded (should a closed root ever be in the path, its host stands in for it). Nabu's own countdown and
indicator are in a closed shadow root, which the recorder ignores.

**Site lists (CAP-16).** A site is written as a host (`intranet.example`, that host only) or as `*.` and a host
(`*.bank.example`, that host and every host under it, as the browsers' own match patterns read it). A scheme and path
may be typed and are ignored. Hosts are compared in lower case and in their ASCII form (`xn--…`). IP addresses are
allowed, without a wildcard. The server (`Nabu.Core.Privacy.SitePatterns`) and the extension (`shared/sites.ts`) parse
and match sites the same way, and their tests use the same cases.

- **Where the lists come from.** The person's own lists in the extension's options; the workspace's rules (kinds
  *Blocked site* and *Allowed site*, managed by owners and admins on the Redaction page, ADR 0042); and the
  organisation's managed configuration (ADM-08, ADR 0047). The default is no list at all: Nabu records anywhere on the
  web, as before.
- **How they combine.** A site blocked by any source is blocked: blocking wins over everything. Each source's list of
  allowed sites, when it has one, narrows where Nabu records: a page must be on every non-empty allowed list. No source
  can allow a site another source blocks, or widen another source's allowed list.
- **One place decides.** `isRecordable(url, rules)` decides every time: starting a recording (refused, with the reason),
  injecting into a tab or a frame, following the person to another tab (CAP-11), and checking the tab before and after
  each screenshot. A frame whose page is blocked, or which is inside a blocked frame, is never injected, and is blurred
  whole in every screenshot of the page around it. A frame with no address of its own (`about:blank`, `about:srcdoc`)
  belongs to the page around it. A tab that goes on to a blocked site is left; the recording carries on in other tabs.
- **Rules that change while recording.** A recording keeps the rules it started with, and follows the person's and the
  organisation's new settings at once: frames no longer allowed stop recording, and events from a page whose site was
  blocked are dropped. The workspace's lists are read again when the next recording starts.
- **On the server**, sites are rules like the others: `RedactionRuleKind.BlockedSite = 3` and `AllowedSite = 4`, stored in
  the existing `RedactionRules` table, normalised when saved, and counted in the same limit of 100 rules. No migration.

## Consequences

- Steps in embedded payment forms, reports and web components are recorded, with highlights in the right place.
- A recording asks more of the browser: every frame of a recorded tab runs the content script, and each screenshot of a
  page with frames asks each frame where things are. Pages without frames and without rules are not measured at all.
- Cross-origin frames are recorded only because the extension already asks for access to every site (ADR 0013); a
  browser that refuses a frame (an extension store, another extension's page) leaves it out, and it is blurred whole.
- Steps keep the address of the top page, not the frame's. A guide can show where a payment form is, not its own URL.
- Selectors with ` >>> ` are not plain CSS: anything that runs them must split them first.
- Exports of a workspace with site rules cannot be imported into a server older than this version, which does not know
  the two new kinds.
- A blocked site is still shown in the side panel's list of guides for a site (ADR 0049): it blocks recording, not help.
