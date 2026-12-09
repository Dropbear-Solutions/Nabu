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

The brief asks for the manifest's `all_frames` and `match_origin_as_fallback`.

## Decision

### Every frame, while recording (CAP-14)

While a recording runs, the service worker **registers** the recorder as a content script for every page and frame
(`scripting.registerContentScripts` with `allFrames`, `matchOriginAsFallback`, `runAt: document_start` and
`persistAcrossSessions: false`), and unregisters it when the recording stops, is discarded or ends with its countdown.
After a restart of the service worker it registers or unregisters it to match the recording. A browser that does not
know `matchOriginAsFallback` (Chrome before 119) gets the script without it. The injection of ADR 0046 stays: it puts
the recorder into the pages and frames that were already open when recording started, and serves as a fallback.

The content script is **not declared in the manifest**, as the brief asks. In Chrome and Edge a declared content script's
`matches` are host permissions granted at install, with the "Read and change all your data on all websites" warning:
the extension would have access to every site from the start, while it asks for it only when the person starts their
first recording (CAP-25, ADR 0013), and every page the person visits would run Nabu's code, recording or not. Registered
at run time, the script has the same `all_frames` and `match_origin_as_fallback` behaviour, within the access the
person granted, and only while a recording runs.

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

### Enter that submits a form (CAP-26)

Enter in a text field belonged to the typing (ADR 0045). Enter that submits the field's form is now a step of its own,
after the typing: "Press **Enter** to submit". The recorder notes Enter pressed on its own in a single-line field of a
form, outside password fields (PRV-01), and reports it when the form's `submit` event follows within half a second, or
when the browser clicks the form's default button for it (a click with no pointer and `detail` 0), which is then not a
click step. A page that handles Enter itself and submits no form gets no step. Version 2 events carry `submits` on such
a key press; the server keeps it only for Enter without modifiers.

## Consequences

- Clicks in frames that load during a recording, and in frames a page makes itself, are recorded from the frame's first
  moment.
- While a recording runs, every page that loads in the browser runs a few lines of Nabu's code that ask one question and
  stop. Outside recordings, nothing of Nabu runs in pages, as before; the install prompt is unchanged.
- A click into a frame that cannot be reached is a step the person is asked to check, instead of a missing step.
- A step's recorded target can now hold `frameNotReached`; anything that reads `TargetJson` must ignore fields it does
  not know, as the workspace file already does.
