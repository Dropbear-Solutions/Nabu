# 66. Branding in the app and on shared guides

- Status: Accepted
- Date: 2026-12-08
- Requirement: BRD-01, BRD-04, IMG-07
- Builds on: ADR 0002 (AGPL-3.0, the source code link), ADR 0030 (themes), ADR 0055 (annotation colours), ADR 0060
  (share links and embeds), ADR 0061 (branded exports)

## Context

A workspace can have a logo (ADM-02) and a colour (BRD-02), so far only on its exports. BRD-01 asks for both in the
app and the viewer; BRD-04 for a setting, not a paywall, that removes "Powered by Nabu"; IMG-07 for annotation colours
that follow the workspace's branding. The site's Content Security Policy allows no inline style (`style-src 'self'`),
any colour can be chosen (yellow, white, black), and every page must still meet WCAG 2.2 AA in light and dark mode
(A11Y-01, ADR 0030). Nabu's footer always links to its source code, as AGPL-3.0 asks of a server offering the
program over a network (ADR 0002).

## Decision

**The colour, made readable.** A page that belongs to a workspace with a colour carries the class `branded` on its
`html` element and loads `/brand/{rrggbb}.css`. That sheet depends on the colour alone, so it is served to anyone and
cached for a year; it sets a few custom properties:

- `--nabu-brand`: the colour darkened, if it must be, until white reads on it at 4.5:1. Since that is the same ratio as
  the colour on white, buttons, checked boxes, active items and focus rings stand out on the light page too.
- `--nabu-brand-text`: the text on it, white (the darkening guarantees it).
- `--nabu-brand-hover`: 15% darker, for hovered and pressed buttons.
- `--nabu-brand-link`: the colour of links; in dark mode the colour lightened, if it must be, until it reads at 4.5:1 on
  the dark page (Bootstrap's `#212529`).

`site.css` puts these in place of Bootstrap's blue (`--bs-primary`, `--bs-link-color`, the button, outline button,
form control, nav pill, dropdown, pagination, list group and progress variables) under `html.branded`. A unit test checks
every pair against 4.5:1 for colours from white to black. No inline style is needed, and pages without a colour are
untouched.

**Where.** The workspace's own pages, for its members (the request's workspace), and pages that show one of its guides
to people outside it: the share link's page (and its password page) and the embed. Pages of no workspace (signing in,
the account pages) keep Nabu's look.

**The logo** replaces Nabu's name in the navigation bar, at the height of the text, with the workspace's name as its
text alternative. On a shared guide without a logo, the navigation bar names the workspace, not Nabu.

**"Made with Nabu" (BRD-04).** Shared guides (link pages and embeds) say "Made with Nabu" in their footer, and no
longer show the server's version (which readers outside the workspace have no use for). An admin turns it off on the
settings page (Branding), as any other setting, audited; existing workspaces keep it on. Either way the link to Nabu's
source code stays, on embeds too (they had none): it is the licence's offer, not an advertisement. Members' own pages
keep "Nabu" and its version.

**Annotations (IMG-07).** The workspace's colour is the first of the editor's annotation colours, named "Brand
colour" (annotations store their colour, so nothing else changes, and annotations made before a new colour keep theirs).

## Consequences

- A workspace looks like its organisation in the app, on shared guides and in exports, with no work for whoever picks
  the colour: the app adjusts the shade where it must, and keeps the hue.
- The shade of the colour on buttons can be darker than the colour chosen (pale colours most); exports already use
  the colour as chosen where it needs no contrast (ADR 0061).
- One more request per page for a branded workspace, served from the browser's cache after the first.
- Workspace files (EXP-08) carry the credit setting with the rest of the branding.
