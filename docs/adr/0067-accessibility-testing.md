# 67. Accessibility testing: axe-core on every page, the keyboard alone, alt text and motion

- Status: Accepted
- Date: 2026-12-08
- Requirement: A11Y-01, A11Y-02, A11Y-03, A11Y-06
- Builds on: ADR 0030 (themes), ADR 0055 (annotations, A11Y-04), ADR 0056 (editor shortcuts), ADR 0060 (viewer modes),
  ADR 0066 (brand colours made readable)

## Context

Nabu's pages were written with semantic markup, labelled controls and ARIA where Bootstrap needs it, but nothing
checked them: no automated audit, no test that used only the keyboard. The image editor could move a selected box with
the arrow keys (EDT-13) but a keyboard user could not select one. Screenshots were described as "Screenshot of step 3"
everywhere, which tells a screen reader user nothing. `site.css` stopped one spinner under reduced motion, but the
folder tree and dragged steps still animated in script, out of reach of CSS.

## Decision

**axe-core on every page (A11Y-01).** `AccessibilityTests` in the end-to-end suite opens every page of the web app and
the viewer (signed out, signed in as an Owner, a share link and an embed; the viewer in its three modes; the guide and
page editors; the share dialog and the editor's list of shortcuts open), in light and in dark mode, and runs axe-core
with the tags of WCAG 2.2 level AA (`wcag2a`, `wcag2aa`, `wcag21a`, `wcag21aa`, `wcag22aa`). One violation fails the
test, which lists every rule broken on every page with the elements that break it. The library is
`Deque.AxeCore.Playwright` (MIT) with `Deque.AxeCore.Commons` (MPL-2.0), which injects axe-core into the page under
test: tests only, nothing leaves the test machine. Swagger UI on `/developers/api` is left out of the scan: it is a
third-party viewer in a light panel of its own (ADR 0064), and its insides are not Nabu's to change; the page around
it is scanned. Before each scan the pointer moves away and running transitions finish, so axe measures what stays on
the screen, not a button halfway between its hovered and resting colours. axe-core finds about half of what WCAG asks;
the keyboard, alt text and motion tests below, and the contrast rules of ADR 0066, cover more of the rest, and a person
with a screen reader is still needed before a release (it is on the release checklist).

The first scan passed in light mode and found two things to fix:

- **Dark mode.** Bootstrap keeps its outline buttons, `.link-*` and `.text-*` colours as they are in light mode, and
  several fall below 4.5:1 on the dark page (`#0d6efd` 3.4:1, `#6c757d` 3.3:1, `#dc3545` 3.9:1). In dark mode they now
  take the colours' text-emphasis shades, which Bootstrap made for dark backgrounds; filled hover and active states,
  which read already, are unchanged; a workspace's brand colour still wins for primary (ADR 0066).
- **A link inside an alert.** "Show all" in the comments panel's filter took the page's link colour on the alert's
  light blue (3.9:1); it is now an `alert-link`, in the alert's own emphasis colour.

**The keyboard alone (A11Y-02).** The viewer already moved between steps with the arrow keys and announced "2 of 3"
politely; the editor already moved steps with Alt+↑ and ↓. The image editor gains the rest: on the screenshot, Tab and
Shift+Tab select each box and annotation in turn and say which ("Selected: Highlight (1 of 3)") in a polite live region;
past the last one the selection is cleared and the focus moves on, so the keyboard is never trapped (WCAG 2.1.2).
Alt and the arrow keys resize the selection (Shift for ten pixels), as the handles do with a mouse; text labels and
badges keep their size, which the size buttons set. The editor's list of shortcuts shows the new keys, and writes the
Delete key "Del", as the step text does (ADR 0029). Freehand drawing is the one thing that needs a pointer: it is a
path, which WCAG 2.1.1 exempts. A test does all of it with the keyboard: it skips to the content, goes through a guide
step by step, edits a step's text, selects, moves and widens the highlight, adds and places a rectangle and applies the
changes, and finds them saved.

That test found one more problem: the step-by-step viewer wrote the first step's address (`#step-1`) as soon as it
loaded, which makes that step the page's target, where Chromium starts Tab; a keyboard user landed inside the guide,
past the skip link and the navigation (WCAG 2.4.3). The address is now written only when the reader moves to another
step, so a shared link to a step still opens at it.

Two smaller fixes came from the same work. The editor's list of shortcuts grew long enough to scroll on a short screen,
so its body is a labelled region the keyboard can reach (WCAG 2.1.1, axe's `scrollable-region-focusable`). And the
comments panel gave the focus to itself when it finished sliding in, after someone had already clicked into the
comment box: what they typed went nowhere and the @-mention list closed. The panel now hands the focus back to where it
was, and the list closes only when the focus has really left the box.

**Alt text from the step's text (A11Y-03).** A screenshot is described by what its step says: "Screenshot of step 3:
Click the Save button" (`ScreenshotText.Alt`), whitespace collapsed and cut at 150 characters; a step without text
keeps "Screenshot of step 3". The viewer, share links, embeds, pages that show guides, the PDF, HTML, Word and Markdown
exports use it, and the editor writes the same from the text box as it is typed. It is the text as it is stored, so
values masked by redaction (PRV-06) stay masked in it.

**Reduced motion (A11Y-06).** Bootstrap already drops its transitions when the system asks for less motion, and the
chart on the analytics pages already drew without animation. Scripts now ask `nabu.reducedMotion()`: the folder tree
opens and closes folders at once and dragged steps and blocks do not glide. Loading spinners keep turning, slower, as
Bootstrap has them: they say that something is happening. A test emulates the setting and finds no animation running
when a dialog opens, the folder tree and the sortable lists configured without animation, and the same dialog fading
in when the setting is off.

## Consequences

- A page or component added later is scanned only if the test visits it: new pages go into its list.
- axe-core's version is the package's: upgrading it may find new problems, which is the point.
- The image editor's keys are listed on the canvas itself (its label) and in the editor's list of shortcuts.
- Manual checks with a screen reader (NVDA, VoiceOver) stay on the release checklist.
