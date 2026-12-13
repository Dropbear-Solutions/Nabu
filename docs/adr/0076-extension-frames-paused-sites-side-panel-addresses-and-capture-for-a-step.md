# 76. The extension: every frame while recording, frames it cannot reach, pausing on blocked sites, what the side panel sends, and "Capture for step N"

- Status: Accepted
- Date: 2026-12-09
- Requirement: CAP-14, CAP-16, CAP-26, GUI-01, EDT-10
- Builds on: ADR 0013 (the browser extension), ADR 0045 (recording API v1.1), ADR 0046 (frames, Shadow DOM and site
  lists), ADR 0047 (strict mode and the recording policy), ADR 0049 (the side panel)
- Amends: ADR 0046 (how the recorder gets into frames), ADR 0049 (what the side panel sends)

## Context

ADR 0046 put the recorder into a recorded tab's frames from the service worker: it lists the frames
(`webNavigation.getAllFrames`) and injects into each (`scripting.executeScript`), and again into a frame that finishes
loading later. Three things were left. A frame that loads during the recording gets the recorder only once it has
loaded, so a click while it loads is lost. A frame whose page has no address of its own (`blob:` and `data:` frames a
page makes) cannot be injected at all: only a content script the browser loads can follow the page that made it
(`match_origin_as_fallback`). And a click into a frame the extension cannot get into (the browser keeps extensions out
of a few sites, other extensions' pages, and sites an organisation blocks for extensions) was simply lost: the page
around a frame never hears about clicks inside it, and the step vanished without a word.

ADR 0046 also left a tab that went on to a blocked site (CAP-16) and carried on recording elsewhere. Nothing in the
page said so, and the recording went on running while the person worked on a site it must not record.

The side panel (GUI-01, ADR 0049) sends the server only the host name of the page in front, so it can list the guides
recorded on the site but not the ones about the page the person is on.

The brief asks for the manifest's `all_frames` and `match_origin_as_fallback`, for recording to pause itself on a
blocked site with a banner in the page, and for a setting that chooses whether the side panel sends the full address
or only the host name, with a server that works with either.

## Decision

### Every frame, while recording (CAP-14)

While a recording runs, the service worker **registers** the recorder as a content script for every page and frame
(`scripting.registerContentScripts` with `allFrames`, `matchOriginAsFallback`, `runAt: document_start` and
`persistAcrossSessions: false`), and unregisters it when the recording stops, is discarded or ends with its countdown.
After a restart of the service worker it registers or unregisters it to match the recording. A browser that does not
know `matchOriginAsFallback` (Chrome before 119) gets the script without it. The injection of ADR 0046 stays: it puts
the recorder into the pages and frames that were already open when recording started, and serves as a fallback.

The content script is **not declared in the manifest**, although the brief asks for that. In Chrome and Edge a declared
content script's `matches` are host permissions granted at install, with the "Read and change all your data on all
websites" warning: the extension would have access to every site from the start, while it asks for it only when the
person starts their first recording (CAP-25, ADR 0013), and every page the person visits would run Nabu's code,
recording or not. Registered at run time, the script has the same `all_frames` and `match_origin_as_fallback` behaviour,
within the access the person granted, and only while a recording runs.

A content script the browser loads cannot know whether its tab is being recorded. It has no settings, so it asks the
service worker (`nabu/frame-hello`): the service worker answers with the recording's settings and the frame's id when
the frame belongs to a recorded tab and the site lists allow it (CAP-16), and with "no" otherwise, after which the
script does nothing at all: no listeners, nothing shown. So while recording, a page loading in another tab costs one
message. A frame that starts before the frame around it says its id again when its parent asks (`__nabuWho`), so the
parent can still tell which frame element shows it (ADR 0046).

### A frame the recorder cannot reach (CAP-14)

The page around a frame does not see clicks inside it, but its window loses the focus when the person clicks into it.
When that happens and the focus is on a frame element, the recorder there reports a click on the frame element, with
what it knows of the frame (its id, if known, and its address). Focus moved there with Tab is not a click, and is left
out. The service worker then decides:

- a frame of a site never recorded (CAP-16) is left out: nothing about it is a step;
- a frame whose recorder answers (`nabu/measure`, frames only, within 500 ms) reports its own clicks, and the frame
  element's click is dropped;
- any other frame was not reached: the click on the frame element is kept, with its highlight and selector, as a step
  marked `frameNotReached`.

Recording API v1.1 events carry `frameNotReached` on a click. The server keeps it in the step's recorded target
(`Step.TargetJson`, as `"frameNotReached": true`), which versions, copies and workspace files already carry, so no
column is added, and marks the step for review. The guide API returns `frameNotReached` on each step, and the editor
shows the step's review note in a form of its own: "Check this step: it happened inside a frame from another site that
the extension could not reach, so what was done there was not recorded." It goes when the step's text is edited, as
the review note does. Readers never see it.

### Pausing on a blocked site (CAP-16)

While the person is on a page of a site the lists keep Nabu off (ADR 0046), because the recorded tab went there or
they moved to a tab of one, the recording **pauses itself**. It is paused like a pause the person chose, and marked as
paused for that site, with the tab (`pausedOnSite`).

- **Nothing is captured while paused.** Events are dropped as before. The screenshot of a click is no longer asked for
  before the recorder looks at the phase: it is asked for only while recording, so a paused recording takes no
  screenshot at all, for a pause the person chose too. **Take screenshot** says the site is never recorded.
- **The banner.** Once the page has loaded, the service worker adds a banner at the top of it: "Nabu paused recording",
  why (the site is on a list of sites Nabu never records, or is not on a list of the only sites it records), and how to
  carry on (go back to the page being recorded or on to another site; stop with the toolbar button), with **Hide**. The
  recorder is never put into the page: the banner is a function of its own (`scripting.executeScript`) that adds a
  closed shadow root, reads nothing of the page and listens only to its own button. It is first in the page for the
  keyboard, a polite live region for screen readers, and follows the light or dark colour scheme. It does not say which
  list blocks the site: a recording's rules hold the lists combined (ADR 0047), and the extension's Settings show all
  three.
- **The popup** shows "Paused on a blocked site", with no Resume button. Resume asked for in another way (the indicator
  in another recorded page) says why it cannot while the person is on the blocked site.
- **Leaving resumes.** When the tab goes on to a site Nabu may record, recording resumes and follows that tab (a tab of a
  blocked site the person moved to becomes a recorded tab), and the page is a navigation step. When the person moves
  to another tab, recording resumes, and that tab is followed as before (CAP-11), with a "Switch to tab" step when it is
  a page Nabu may record. The banner is removed.
- **A pause the person chose stays theirs.** A blocked site does not mark it, and leaving does not resume it. Pressing
  Pause while paused on a blocked site makes the pause theirs, and the banner, which says recording carries on by
  itself, goes.
- **Rules that change while recording** (ADR 0046): new rules that block the page the person is on pause the recording
  there; rules that allow it again resume it.

### What the side panel sends (GUI-01)

The extension's settings (under Privacy) choose what the side panel sends to find a page's guides: **only the site's
name** (the default, as in ADR 0049) or **the page's address**. The address is sent without its query and fragment:
they often hold search words, record ids or tokens, they change from visit to visit, and the server would ignore them.
The brief's "full URL" is read as this.

The library API takes a new parameter, `site` on `GET /api/v1/guides`: a host name or a web page's address
(`http` or `https`; a pattern, another scheme or an address with a user name is refused with 400). Either way the list
is narrowed to guides recorded on its host, like `domain`. With an address, guides with a step on that page (the
step's address is the page's, or starts with it followed by `?` or `#`) come first, in the requested order otherwise,
and each item says `onPage`. A guide read in its published version (COL-04) is never marked, since its current steps
are not the reader's to see. No migration, no index: the page match runs only on the guides of one host.

**Amended (gap check after v1, GUI-01).** The brief matches "on domain and the URLs of recorded steps", and a guide
often starts on one site (a sign-in page) and does its work on another. So `site` now also finds guides with any step
recorded on its host, not only those whose first step was. Each step's host is a persisted computed column,
`Steps.PageHost` (lower case, from `PageUrl`), with an index on it and `GuideId`, so the match stays one index seek per
host. When `domain` names the same host as `site`, `site` decides; the extension now sends both for every host it asks
about, so a server older than this filters by `domain` as before. The library's own **App or site** filter keeps
meaning the site a guide was recorded on.

The extension keeps asking for each related host with `domain` (ADR 0049), and adds `site` with the address to the
request for the tab's own host only when the person chose it. A server that does not know `site` ignores it and
answers as before, so no version check is needed. The panel ranks guides on the page first, then as ADR 0049 does,
and shows them with **On this page**.

### Enter that submits a form (CAP-26)

Enter in a text field belonged to the typing (ADR 0045). Enter that submits the field's form is now a step of its own,
after the typing: "Press **Enter** to submit". The recorder notes Enter pressed on its own in a single-line field of a
form, outside password fields (PRV-01), and reports it when the form's `submit` event follows within half a second, or
when the browser clicks the form's default button for it (a click with no pointer and `detail` 0), which is then not a
click step. A page that handles Enter itself and submits no form gets no step. Version 2 events carry `submits` on such
a key press; the server keeps it only for Enter without modifiers.

### Capture for step N (EDT-10)

The guide editor can already take a new screenshot with the browser's screen sharing (EDT-03); the brief asks for the
extension to capture a tab instead, with the workspace's redaction rules, through the editor's existing image upload,
asked for safely from the page.

**The bridge.** The service worker registers a small content script, the bridge (`bridge.js`, `document_idle`, top
frame only, `persistAcrossSessions: false`), for the origins of the servers the person added and granted access to,
and for no other site; it re-registers it when servers are added or removed and when the service worker starts, and
puts it into pages of those servers already open. The bridge runs in the extension's isolated world and passes on two
`window.postMessage` messages (source `nabu-page`) and their answers (source `nabu-extension`), only from the page's own
window and origin:

- `hello`, answered with `ready` and whether the extension is signed in to this origin (also sent once on load);
- `capture` with a request id, the guide's workspace and the step's number, passed on only while the page has the
  browser's transient user activation (`navigator.userActivation.isActive`), that is, within moments of a click. A
  browser without that API relies on the chooser alone.

A page could also have been let in with `externally_connectable`, but Firefox does not support it, and a content script
lets the service worker check the sender's tab, frame and origin itself.

**The service worker** takes a capture request only from the top frame of a tab of a server it knows and is signed in
to, with a valid request id, workspace id and step number, and not while a recording runs (its captures, queue and
screenshot rate would compete; the person is told to finish it first). A new request ends an earlier one. The request
is kept in session storage, so it survives the service worker stopping, and is never written to disk.

**The person chooses.** The service worker opens an extension page in a popup window, listing the person's tabs other
than the editor's (web pages only, of the same incognito state), each named by its title and site, with tabs of sites
the lists keep Nabu off (CAP-16) shown but disabled. No web page can reach that window, so nothing is captured until
the person chooses there. Choosing brings the tab to the front, waits a moment for it to paint, and captures it with
the same guarded capture as a recording (ADR 0047): the rules of the guide's workspace (fetched again when the server
can be reached), with strict mode, CSS selector rules and frames of blocked sites blurred. The access to all sites is
asked for there, at the person's click, if the extension does not have it yet. Cancel, Esc, closing the window or
closing the editor ends the request with nothing.

**Back to the editor.** The screenshot goes, as a PNG data URL, to the bridge in the editor tab that asked, and only if
that tab still shows the same origin; the editor is brought back to the front and the chooser closes. The editor
uploads it with `POST /guides/{id}/steps/{stepId}/image`, as a pasted image, so the server checks it for personal data
(PRV-02, PRV-03) and the step's layers start again (ADR 0056). No new endpoint, no migration, no new permission: the
bridge uses `scripting` and the access the person granted to their server when adding it.

**Without the extension** (or with it signed out of this server), the editor's button opens a dialog that says how to
get it: install it, add the server (named by its public address, never by the request's Host header), sign in, and
reload the page. There is no setting for a store address: organisations install the extension in their own way
(see "For everyone in an organisation" in `docs/extension.md`).

## Consequences

- Clicks in frames that load during a recording, and in frames a page makes itself, are recorded from the frame's first
  moment.
- While a recording runs, every page that loads in the browser runs a few lines of Nabu's code that ask one question and
  stop. Outside recordings, nothing of Nabu runs in pages, as before; the install prompt is unchanged.
- A click into a frame that cannot be reached is a step the person is asked to check, instead of a missing step.
- The person always knows when a blocked site stops the recording, and nothing runs or is captured on a blocked site
  but the banner. Some pages of blocked sites lay out content at the very top: the banner covers it until it is hidden
  (beside the banner, the page takes clicks as usual).
- People who choose to send the page's address get the guides about that page first; their server sees the addresses
  (without query and fragment) of the pages they view while the panel is open. The default sends host names only.
- A step's recorded target can now hold `frameNotReached`; anything that reads `TargetJson` must ignore fields it does
  not know, as the workspace file already does.
- The pages of the person's own Nabu servers run the extension's bridge. It reads nothing of them and listens only to
  messages from the page itself; a script in a Nabu page can at most open the chooser during a click, and only the
  person can choose what is captured.
- "Capture for step N" cannot be used during a recording, and it captures only tabs of the browser the editor is in.
