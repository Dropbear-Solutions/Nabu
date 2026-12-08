# 30. Colour modes: light, dark or as the device is set

- Status: Accepted
- Date: 2026-12-07
- Requirement: BRD-06 (plumbing in M4; workspace colours with BRD-01 in M21)

## Context

v0.1 had one light look. BRD-06 asks for light and dark themes for the app and the viewer. Bootstrap 5.3 already
has both, switched by `data-bs-theme` on an element, with every colour behind a CSS variable.

## Decision

**A preference per person.** `NabuUser.ColourMode` is `System` (follow the device, and change with it), `Light` or
`Dark`. New accounts follow their device. The upgrade gives people who already had an account `Light`, the look they
know, so nobody's screen changes on upgrade day. Visitors who are not signed in (share links, sign-in pages) follow
their device. People choose in the user menu (three buttons: light, dark, match device); the choice posts to
`/Account/ColourMode`, is saved, and travels in the sign-in cookie as a claim.

**Applied before painting.** The layout writes `data-colour-mode` on `<html>`, and for a fixed choice also the
matching `data-bs-theme`. `theme.js`, the only script loaded in `<head>`, resolves `system` with
`prefers-color-scheme` before the body is drawn, follows the device when it changes, and switches to light while
printing.

**Colours come from variables.** `site.css` uses Bootstrap's variables (`--bs-body-bg`, `--bs-border-color`,
`--bs-focus-ring-color`, ...) instead of fixed colours. Quill's snow theme is light only, so `site.css` gives it
Bootstrap's colours in dark mode. Things drawn on screenshots (the highlight, blur and crop layers) keep their
colours, because they must look the same as in the flattened image every reader sees.

## Consequences

- One more small script per page, loaded before the body.
- Workspace colours (BRD-01) will set Bootstrap's primary colour variables for both modes.
