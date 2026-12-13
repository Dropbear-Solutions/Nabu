# 33. Sections and auto zoom: headings as rows of a guide, crops suggested at generation

- Status: Accepted; the callout seam and the rest of EDT-08 (adding and moving headings, alone or with their steps) were built in M14;
  amended 2026-12-09 (GEN-05: the suggested crop is kept apart from the crop)
- Date: 2026-12-07
- Requirement: GEN-05, GEN-06, EDT-08 (renaming and removing headings now, the rest in v1.0); a seam for EDT-07
- Amends: ADR 0012 (planning), ADR 0015 (the editor), ADR 0017 (exports and the guide file)

## Context

GEN-06 asks for a recording's steps to be grouped into sections when the page or app changes, and EDT-08 for section
headers in the editor. The v1 plan splits the two (conflict C10): v0.5 generates sections and lets editors rename or
remove them; adding sections and dragging steps between them come with the rest of EDT-08 in v1.0. Callout blocks
(EDT-07, M14) are another kind of block in the same list of steps.

GEN-05 asks for each screenshot to be zoomed to what was clicked, keeping the original. The image editor already has
a "Zoom to highlight" button (IMG-02), and a crop is a layer of the step's view JSON (IMG-08, ADR 0015), so the
original screenshot is never changed by it.

## Decision

**A kind on the step row, not a section table.** `Steps.Kind` is `Step` (0) or `Section` (1), stored as a number. A
heading is a row of the guide's one ordered list. Its title is the row's instruction (`InstructionText`, and
`InstructionHtml` as one escaped paragraph, sanitised like generated text), and it has no image, view, target, typed
value or page. A section is the rows after a heading, up to the next one. A separate sections table with a section
ID on each step would make the groups explicit, but it needs two orders kept in step (sections, and steps within a
section), rewrites rows whenever a step moves between groups, and every reader of steps (the API, viewer, editor,
exports, search, renditions, undo and purge) would have to join it. With a kind, what already works on the ordered
list keeps working: reordering, the one-hour undo of a delete, per-row optimistic concurrency, the step API, purging.
Code that handles images already skips rows without one.

**The callout seam.** EDT-07 callouts have the same shape: a block in the list that is not a numbered step. In M14
`StepKind` gains `Callout = 2`, with the callout's style in a new column; nothing else in this model changes.

**The section rule (GEN-06).** `GuidePlanner.Sections` works on the planned steps:

1. Consecutive steps on the same page form a group. A page is an address up to its path: the query, the fragment
   and a final slash do not count. A step without an address stays in the group before it.
2. A group is named after the first page title among its steps, or else after its site (`GuidePlanner.SiteName`, as
   in guide titles: `expenses.example.com` gives "Example"). The name is data from the recording, not generated
   English, so it needs no translation. Whitespace is tidied and it is cut to 200 characters.
3. Neighbouring groups with the same name (ignoring case) become one: a single-page app often changes its address
   but not its title.
4. A group of fewer than two steps, or without a name, joins the group after it, and the last group the one before
   it: a lone step is usually the click that leads to the next page. Neighbours with the same name are joined again.
5. Headings are made only when at least two groups are left, so a recording of one page has none and a guide with
   sections has at least four steps; and only when steps and headings together fit in the 500 rows a guide may have
   (`Guide.MaxSteps`), otherwise there are none.

A generated guide with sections therefore starts with a heading.

**Numbering.** Only steps are numbered: 1, 2, 3 and on, straight through the sections, never starting again
(`StepNumbers.Of`). The viewer, the editor, the API, the PDF, the Markdown and the guide file all number this way,
and an export's image files take the step's number (`step-002.png`). A guide holds at most 500 rows, headings
included: the limit is there so that a guide can be loaded and exported in one go.

**Showing headings.** On the viewer and the share-link page a heading is an `h2` under the guide's `h1`, followed
by its own list whose `start` carries the numbering on; the print view behind the PDF does the same, so headings are
in the PDF's outline. In Markdown a heading is level 2 and the steps under it level 3; a guide without sections is
written as before. In the editor a heading is a row of the step list: an `h2` holding its title field. The API adds
`kind` (`Step` or `Section`) to every step and gives a heading a null `number`; the other fields keep their meaning,
and a guide without sections answers as before. Headings are step text, so library search finds their words (LIB-02);
the library's step count leaves them out.

**Editing in v0.5 (EDT-08, C10).** Editors rename a heading in place, autosaved like step text through
`PATCH /api/v1/guides/{id}/steps/{stepId}`; the title becomes one line of plain text and cannot be empty. They remove
it with `DELETE`, which can be undone for an hour like any delete; its steps stay where they are. The permission is
the step API's: Edit on the guide. A heading has no drag handle and cannot be duplicated or given an image. Steps
still move freely, also past a heading, which moves them into the next section. Adding headings, moving them, and
moving whole groups come with the rest of EDT-08 in v1.0.

**The guide file (EXP-09, D11 in the v1 plan).** A guide with at least one heading is written as schema version 2:
every entry of `steps` has a `kind`, `step` or `section`, and a heading has only `id`, `kind` and `title`. A guide
without headings is still written as version 1, exactly as v0.1 wrote it, so readers of version 1 keep reading those
guides. Readers of version 2 skip entries of a kind they do not know, so callouts can join version 2.

**The zoom rule (GEN-05).** `StepView.ZoomToHighlight` is the image editor's "Zoom to highlight" in C#: around the
highlight a margin of three quarters of its longer side (at least 40 pixels), widened to the screenshot's shape,
centred on the highlight, kept inside the image and at least 16 pixels a side, with JavaScript's rounding. The
script's `zoomToHighlight()` and the C# say that they must stay alike, and a unit test reads the script to check its
key lines. When the workspace has auto zoom on, generation sets the view's crop this way for every step with a
highlight; a navigation step has none and stays whole. The crop is only a layer of the view JSON: the screenshot is
stored whole, renditions and thumbnails follow because the view is part of `ImageSourceHash` (ADR 0028), and editors
change or remove the crop in the image editor as before. It uses the existing `Crop` of `StepView` version 1; the
separate suggested crop of `StepView` version 2 comes with the annotation layers later. *Amended 2026-12-09: it
came as version 3, see the amendment below.*

**The threshold.** No crop is made when it would keep more than 80% of the screenshot's width or height
(`StepView.AutoZoomMaxShare`). The crop has the screenshot's shape, so that is a magnification of less than 1.25
times: it would hide part of the page for almost no gain. Buttons, fields and links get a crop; large panels,
page-wide bars and tall sidebars stay whole.

**Existing workspaces keep it off.** `Workspaces.AutoZoom` is on for new workspaces and off for workspaces that
existed before v0.5 (the migration's default is false, the entity's true). Turning it on during an upgrade would
change, unannounced, what every new guide looks like in workspaces whose people know their guides, and a crop hides
part of the page, which some teams do not want (training that shows where things are on the screen). An admin turns
it on under "New guides" in the workspace settings; the change is audited like the other settings
(`workspace.settings_changed` with `autoZoom` on or off). It applies to guides generated afterwards; existing guides
keep their views.

## Consequences

- Everything that lists or counts steps has to decide what a heading is: the checks are `StepNumbers` and
  `Kind == StepKind.Step`. Code that only works on rows with an image needs no change.
- An API client that ignores `kind` shows a heading as an unnumbered step whose text is its title.
- Guide files come in two versions; whatever imports them later (Nabu has no importer yet) must read both.
- The zoom rule lives in C# and in JavaScript, held together by a test, until one renderer serves the editor and the
  server (WP-10, question Q3 of the v1 plan).
- For EDT-07: `StepKind.Callout = 2`, a style column, an editor template, numbering untouched, and a `callout` kind in
  version 2 of the guide file.

## Amendment (2026-12-09): the suggested crop is kept apart from the crop (GEN-05)

**What changes.** `StepView` version 3 adds `suggestedCrop`: the crop the zoom rule above makes for a step with a
visible highlight, under the same 80% threshold. Generation stores it for every such step, whether auto zoom is on or
not. Auto zoom on still applies it as the step's `crop` at generation; off, the screenshot starts whole. In the editor,
a step with a suggestion has one button next to "Edit image": "Zoom in as suggested" sets the crop to the suggestion,
and while that crop is applied the button reads "Show the whole screenshot" and takes it off. `Z` does the same on the
focused row. Both are image edits like any other, so Undo takes them back, and a crop drawn by hand is put back by
Undo too.

**Only generation sets it.** The server keeps the stored suggestion whatever a client sends in a view: a client
applies it as the crop, but cannot move or remove it. A new screenshot (an upload, a paste or a capture) starts
without one, because it was made for the old picture. Flattening blurs keeps it.

**Old views keep working.** A view stored before version 3 has no `suggestedCrop` and reads as before: its button does
not show. Nothing reads the suggestion to draw an image, so renditions, thumbnails, exports, the viewer and share links
draw exactly what they drew. Renditions are keyed by the stored view (ADR 0028), so a view saved again as version 3
gets new ones, as any change of layers does. Workspace files (ADR 0051) carry the view as it is stored, the
suggestion with it; an older Nabu ignores the field it does not know. No migration: the view is JSON in the existing
column.

**Why kept apart.** Auto zoom off meant an editor who wanted the zoom had to draw it again by hand, and auto zoom on
meant one who took the crop off could not get it back. Keeping the suggestion lets either be undone in one click,
without turning auto zoom on for every new guide of the workspace.
