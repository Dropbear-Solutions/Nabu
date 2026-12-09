# 77. Callouts inside a step's text, and where copied steps came from

- Status: Accepted
- Date: 2026-12-09
- Requirement: EDT-07, EDT-11, EXP-04, EXP-09
- Builds on: ADR 0033 (headings are rows; callouts between steps are rows too), ADR 0061 (the Word export, amended
  for callouts as tables), ADR 0025 (permissions), ADR 0057 (versions), ADR 0058 (published versions)

## Context

EDT-07 asks for Tip, Note, Warning and Danger blocks "between or inside steps". v1.0 had the first: a callout is a row
of its own between steps (`StepKind.Callout`, with a `CalloutStyle`). Writers also want a warning that belongs to one
step, under its instruction and above its screenshot, without breaking the step in two. The editor's text box is Quill
(ADR 0015); everything a step says is stored as sanitised HTML (SEC-14), from which its plain text, its search text
(ADR 0070), its versions (ADR 0057) and every export are made.

## Decision

**A callout inside a step is part of the step's HTML.** It is a top-level element of the step's stored
`InstructionHtml`:

```html
<p>Open <strong>Settings</strong>.</p>
<div class="nabu-callout" data-callout="warning"><p>Save your work first.</p></div>
```

- No new column, table or migration: the text, its search text, versions, restore, copies and undo carry callouts
  because they carry the HTML. The plain text (`InstructionText`) has the callout's words, so search finds them.
- Only a step's text holds them. Section headings are plain text, and a callout row cannot hold another callout.
- The server sanitises a step's text with one more element than other rich text: `div`, with `data-callout` as its
  only attribute (SEC-14 still holds: no other attribute, class or style is kept). After the allow-list, only a
  top-level `div` whose `data-callout` is `tip`, `note`, `warning` or `danger` stays, with exactly
  `class="nabu-callout"` and the style in lower case. Its loose text and inline elements are wrapped in paragraphs;
  it may hold paragraphs, lists, code blocks and quotes. Neighbouring callouts of one style become one (the editor
  writes each line as its own element), and callouts without text are dropped. Any other `div` becomes a paragraph,
  or gives way to what it holds.
- **The editor.** A step's text box has a callout picker in its toolbar (No callout, Tip, Note, Warning, Danger),
  a Quill block format whose lines are `div.nabu-callout` elements. Enter on an empty line of a callout ends it, as
  in a list. The editor shows each callout in its colours with its label above it, from the page's words, so colour
  is never the only cue. Pages (PAG-01) share the text box without the picker.
- **Readers.** The viewer, share links, embeds and pages turn each callout into
  `<div class="callout callout-warning" role="note">` that starts with its label ("Warning") and the style's icon,
  in the colours of Bootstrap's alerts, as callouts between steps are. The PDF and HTML exports draw the box they
  draw for callouts between steps; Markdown writes a quote that starts with the label in bold
  (`> **Warning:** Save your work first.`); Word writes a table (below).
- **Word (EXP-04, amends ADR 0061).** Every callout, between steps or inside one, is a one-column table shaded in
  its style's light colour, with a thick left border. Its first row is a header row holding the label in bold; the
  second holds the text. A header row answers what ADR 0061 held against tables: Word's accessibility checker asks
  tables for one, and Word's own PDF export tags the label as the table's header rather than leaving a data table
  without one. The table also has the label as its title (`tblCaption`). In a table, lists keep Word's numbering and
  quotes their indent, so a callout no longer writes bullets as text. A callout in a step is indented under the
  step's number, like the rest of the step. An empty paragraph follows each table, because Word joins tables that
  touch. Text and links read on every shading at 4.5:1 or better, checked by a test.
- **The guide file (EXP-09).** A step's `instructionHtml` may hold these `div` elements. The schema version does not
  change: a reader that sanitises the HTML with the version 1 allow-list, as the format asks, drops the `div` and
  keeps the words, which are also in `instructionText`.

## Copied steps remember where they came from (EDT-11)

### Context

**Insert steps from another guide** (EDT-11) copies rows of a guide the person can read, with what is blurred drawn
into the copies' screenshots. The copies did not say where they came from, so an editor could not find the original
to see whether it had changed, and a reader of the guide no one asked could not tell.

### Decision

- A row has two nullable columns, `SourceGuideId` and `SourceStepId` (migration `CopiedStepSources`; a check keeps
  them both set or both null). An insert from another guide sets them to the guide and row copied; duplicating a
  copied row keeps them; merging keeps the merged row's. Rows that existed before get null: their origin was not kept.
  Rows written, recorded, generated or imported are not copies.
- **No foreign key.** The source may be deleted and purged; the copy still knows it was copied, and from what.
- **Only its editors see it.** The API gives `copiedFrom` (`guideId`, `stepId`) to people who can edit the guide and
  null to everyone else. The editor writes "Copied from *title*", linked to the guide, only when the person can read
  that guide now, as they read it: someone who cannot edit a guide in a folder that requires approvals reads its
  published title, and nothing while none is published. Otherwise it writes "Copied from another guide", whatever the
  reason (no access, another workspace, in the trash, purged), so the title of a guide the person may not see never
  reaches them, nor whether it still exists. The titles are looked up once per page, for all the guides the rows came
  from at once.
- **Copies are made of what the person reads.** Someone who cannot edit a guide in a folder that requires approvals
  copies its published version, never its draft, as they would read it (ADR 0058).
- **Versions** keep the source with each row (`copiedFrom` in the snapshot, left out for other rows, so versions kept
  before read the same), and a restore puts it back.
- **The guide file (EXP-09)** writes `copiedFrom` with both IDs on a copied entry, and nothing else about the source:
  IDs only, as the file already identifies the guide and its rows. Adding it did not change the schema version. The
  workspace archive (EXP-08) does not carry it: an import gives every row a new ID, so the IDs would point nowhere.
- Splitting a copied step gives the new second half no source: it is a new step written by the person.

## Consequences

- An AI suggestion for a step's text (ADR 0062) is written as rich text without callouts, so accepting one replaces
  the step's text, a callout in it included. Taking callouts into AI suggestions is left for later.
- In the editor a callout is made of lines, and a line is either a callout line or a list item. The server keeps
  lists inside callouts that come through the API or an import, and every reader and export shows them; editing such a
  step in the editor keeps the list but takes it out of the callout.
- Word documents look different: callouts are boxes with a header row rather than bordered paragraphs.
