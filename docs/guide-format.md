# The Nabu guide file format (EXP-09)

A Nabu guide file is a zip archive named `<title>.nabu.zip`. It holds one guide: its text as JSON, and its
screenshots as PNG files. The format is open: anyone may read or write it, and nothing in it needs Nabu to make
sense. This page describes schema version 1, which Nabu v0.1 writes and later versions still write for a guide
made only of steps, and [schema version 2](#version-2-section-headings-and-callouts), which Nabu v0.5 and later
write for a guide with section headings, and v1.0 and later for one with callouts too.

```text
Ordering a laptop.nabu.zip
├── guide.json
└── images/
    ├── step-001.png
    ├── step-002.png
    └── ...
```

- `guide.json` comes first in the archive. It is UTF-8 without a byte order mark.
- `images/` holds one PNG per step that has a screenshot, named after the step's number: `step-001.png` for
  step 1. Steps without a screenshot (a manual step, for example) have no file. Read the path from `guide.json`
  rather than building it from the number.
- Nothing else is in the archive. A reader should ignore entries it does not know, so later versions can add some.

## Screenshots

The screenshots are the **finished** images, exactly as readers see them in Nabu: blurred regions are blurred
into the pixels, and the step's highlight and annotations are drawn on. They cannot be un-blurred, and the original
screenshots and the editing layers are not in the file (PRV-02). A guide imported from this file therefore cannot
have its blur or highlights edited again. To move guides with their layers, originals, permissions and comments,
export the whole workspace instead ([workspace-export.md](workspace-export.md), EXP-08).

## `guide.json`

```json
{
  "format": "nabu.guide",
  "schemaVersion": 1,
  "generator": "Nabu 0.1.0",
  "exportedUtc": "2026-12-06T10:15:00Z",
  "guide": {
    "id": "0193d5b0-0000-7000-8000-000000000001",
    "title": "Ordering a laptop",
    "descriptionHtml": "<p>For new starters.</p>",
    "descriptionText": "For new starters.",
    "status": "published",
    "language": "en-GB",
    "owner": "Ada Lovelace",
    "sourceDomain": "shop.example.com",
    "createdUtc": "2026-12-01T09:00:00Z",
    "updatedUtc": "2026-12-05T16:30:00Z",
    "steps": [
      {
        "id": "0193d5b0-0000-7000-8000-000000000002",
        "number": 1,
        "action": "navigate",
        "instructionHtml": "<p>Go to Laptop shop</p>",
        "instructionText": "Go to Laptop shop",
        "pageUrl": "https://shop.example.com/",
        "pageTitle": "Laptop shop",
        "image": { "path": "images/step-001.png", "mediaType": "image/png", "width": 1280, "height": 800 }
      },
      {
        "id": "0193d5b0-0000-7000-8000-000000000003",
        "number": 2,
        "action": "type",
        "instructionHtml": "<p>Type \"14 inch\" into <strong>Search</strong></p>",
        "instructionText": "Type \"14 inch\" into Search",
        "pageUrl": "https://shop.example.com/",
        "pageTitle": "Laptop shop",
        "typedValue": "14 inch",
        "image": { "path": "images/step-002.png", "mediaType": "image/png", "width": 1280, "height": 800 }
      },
      {
        "id": "0193d5b0-0000-7000-8000-000000000004",
        "number": 3,
        "action": "manual",
        "instructionHtml": "<p>Wait for the approval email.</p>",
        "instructionText": "Wait for the approval email."
      }
    ]
  }
}
```

Property names are camelCase. A property whose value would be `null` is left out. Times are UTC, in ISO 8601 with
a `Z`.

### The root

| Property | Type | Notes |
|---|---|---|
| `format` | string | Always `nabu.guide`. Check it before reading anything else. |
| `schemaVersion` | integer | `1`, or `2` for a guide with section headings. A later version that changes the meaning of a property gets a new number; adding a property does not. A reader should refuse a version it does not know. |
| `generator` | string | The program and version that wrote the file, for diagnosis only. |
| `exportedUtc` | string (date-time) | When the file was written. |
| `guide` | object | The guide (below). |

### `guide`

| Property | Type | Notes |
|---|---|---|
| `id` | string (UUID) | The guide's ID on the server it came from. |
| `title` | string | Plain text, at most 200 characters. |
| `descriptionHtml` | string | Rich text (see [Rich text](#rich-text)); `""` when there is none. |
| `descriptionText` | string | The same description as plain text. |
| `status` | string | `draft` or `published`. |
| `language` | string | Nabu v1.0 and later: the language the guide is written in, as a culture name such as `en-GB`, `fr` or `pt-BR` (L10N-03). Adding it did not change the schema version; a reader should treat a file without it as `en`. |
| `owner` | string | The display name of the guide's owner. Email addresses are not included. |
| `sourceDomain` | string, optional | The website the guide was recorded on, e.g. `shop.example.com`. |
| `createdUtc`, `updatedUtc` | string (date-time) | When the guide was created and last changed. |
| `steps` | array | The steps, in order (below). May be empty. |

### `steps[]`

| Property | Type | Notes |
|---|---|---|
| `id` | string (UUID) | The step's ID on the server it came from. |
| `kind` | string | Version 2 only: `step` here (see [Version 2](#version-2-section-headings-and-callouts)). |
| `number` | integer | 1 for the first step, then 2, 3 and so on, with no gaps. |
| `action` | string | What the step does: `click`, `type`, `navigate`, `select`, `keyPress` (a keyboard shortcut), `switchTab` (moving to another tab or window), `screenshot` (a screenshot taken on request while recording), `usedApp` (the Windows desktop recorder saw an app it must not capture, such as a password manager; such a step has no screenshot), or `manual` for a step someone wrote by hand. Readers should treat an unknown value as `manual`. |
| `instructionHtml` | string | The instruction as rich text. |
| `instructionText` | string | The same instruction as plain text. |
| `pageUrl` | string, optional | The address of the page the step was recorded on. Steps from the desktop recorder have none. |
| `pageTitle` | string, optional | That page's title; for a step from the desktop recorder, the window's title. |
| `typedValue` | string, optional | For `type` steps, the text typed. Never present for password or one-time-code fields: Nabu does not record what is typed into them (PRV-01). |
| `image` | object, optional | The step's screenshot (below). Left out when the step has none. |
| `copiedFrom` | object, optional | Nabu v1.0 and later: where an entry was copied from with **Insert steps from another guide** (EDT-11): `{ "guideId": "…", "stepId": "…" }`, the IDs of that guide and of the entry in it, on the server the file came from. Left out for an entry that was not copied, and for every entry copied before v1.0. Only IDs: the file never names the other guide, which its reader may not be allowed to see. Any entry may have it, in either version; adding it did not change the schema version. |

### `image`

| Property | Type | Notes |
|---|---|---|
| `path` | string | Path of the PNG inside the zip, with `/` separators, e.g. `images/step-001.png`. |
| `mediaType` | string | `image/png`. |
| `width`, `height` | integer | Size in pixels. |

### Rich text

`descriptionHtml` and `instructionHtml` are HTML fragments that Nabu has already sanitised (SEC-14). They use only
these elements: `p`, `br`, `strong`, `b`, `em`, `i`, `u`, `s`, `a`, `ul`, `ol`, `li`, `code`, `pre`, `blockquote`
and `span`. The only attribute is `href` on `a`, and only with an `http`, `https` or `mailto` address.

From Nabu v1.0, a step's `instructionHtml` (not a description's, a heading's or a callout row's) may also hold
**callouts inside the step** (EDT-07): top-level `div` elements with `class="nabu-callout"` and a `data-callout`
attribute of `tip`, `note`, `warning` or `danger`, holding paragraphs (and possibly lists, code blocks or quotes):

```html
<p>Open <strong>Settings</strong>.</p>
<div class="nabu-callout" data-callout="warning"><p>Save your work first.</p></div>
```

Show one as a box that starts with its label (Tip, Note, Warning or Danger), so it reads the same without colour.
Adding them did not change the schema version: a reader that sanitises with the list above drops the `div` and keeps
its words, which are also in `instructionText`.

A reader that shows this HTML must sanitise it again: the file may have been changed since Nabu wrote it. When in
doubt, show the plain-text property instead.

## Version 2: section headings and callouts

From v0.5, Nabu groups the steps of a recorded guide under section headings when the recording moves to another
page or site (GEN-06), and editors can rename or remove the headings; from v1.0 they also add and move them
(EDT-08) and add callouts: boxes between steps with a tip, a note, a warning or a danger (EDT-07). A guide with at
least one heading or callout is written as schema version 2. A guide made only of steps is still written as version
1, exactly as described above, so a program that reads version 1 keeps reading those guides.

Version 2 changes one thing: an entry of `steps` is a step, **a section heading or a callout**, and every entry says
which in `kind`.

```json
"steps": [
  { "id": "0193d5b0-0000-7000-8000-000000000010", "kind": "section", "title": "Laptop shop" },
  {
    "id": "0193d5b0-0000-7000-8000-000000000002",
    "kind": "step",
    "number": 1,
    "action": "navigate",
    "instructionHtml": "<p>Go to Laptop shop</p>",
    "instructionText": "Go to Laptop shop",
    "pageUrl": "https://shop.example.com/",
    "pageTitle": "Laptop shop",
    "image": { "path": "images/step-001.png", "mediaType": "image/png", "width": 1280, "height": 800 }
  },
  {
    "id": "0193d5b0-0000-7000-8000-000000000012",
    "kind": "callout",
    "instructionHtml": "<p>Orders over <strong>£2,000</strong> need your manager's approval.</p>",
    "instructionText": "Orders over £2,000 need your manager's approval.",
    "style": "warning"
  },
  { "id": "0193d5b0-0000-7000-8000-000000000011", "kind": "section", "title": "Checkout" },
  {
    "id": "0193d5b0-0000-7000-8000-000000000003",
    "kind": "step",
    "number": 2,
    "action": "click",
    "instructionHtml": "<p>Click the <strong>Pay now</strong> button</p>",
    "instructionText": "Click the Pay now button",
    "pageUrl": "https://shop.example.com/checkout",
    "pageTitle": "Checkout",
    "image": { "path": "images/step-002.png", "mediaType": "image/png", "width": 1280, "height": 800 }
  }
]
```

| Property | Type | Notes |
|---|---|---|
| `kind` | string | `step` for a step, with every property listed under [`steps[]`](#steps); `section` for a heading; `callout` for a callout. |
| `title` | string | Section headings only: the heading, as plain text of at most 200 characters. |
| `style` | string | Callouts only: `tip`, `note`, `warning` or `danger`. |

- A heading starts a section: the steps after it, up to the next heading, are in that section. Steps before the
  first heading are in none.
- A heading has only `id`, `kind` and `title` (and `copiedFrom` when it was copied): no number, action, rich text,
  page or image.
- A callout has `id`, `kind`, `instructionHtml`, `instructionText` and `style` (and `copiedFrom` when it was copied):
  no number, action, page or image.
  It belongs where it is, between the steps around it; it does not start a section. Its HTML follows the same rules
  as a step's `instructionHtml`.
- Steps are numbered 1, 2, 3 and so on straight through the sections, with no gaps, and their images are named after
  those numbers.
- A reader should skip an entry whose `kind` it does not know: Nabu may add kinds to version 2.

## Other export formats

- **PDF** (EXP-01): `<title>.pdf`, A4, printed from Nabu's print view. Every page has the guide's title and the
  page number at the bottom. The PDF is tagged and has an outline, in which section headings appear.
- **Markdown** (EXP-02): `<title> (Markdown).zip` holds `guide.md` and the same `images/` folder, linked as
  `![Screenshot of step 1](images/step-001.png)`. The Markdown is CommonMark, plus `~~strikethrough~~` from
  GitHub Flavored Markdown. Text is escaped, so nothing recorded from a web page turns into Markdown formatting.
  Each step is a level-2 heading (`## Step 1`); in a guide with sections, a section is a level-2 heading and the
  steps in it are level 3. A callout, between steps or inside one, is a quote that starts with its label:
  `> **Warning:** Orders over…`.
- In the PDF and on the page, a callout is a coloured box that starts with its label (Tip, Note, Warning, Danger),
  so it reads the same without colour; a callout inside a step is a box within the step.

All three formats contain the finished screenshots only, so a blurred region is blurred in every one of them.

The line under the title (how many steps, who owns the guide, the day it last changed) is in the language and date
format of the person who asked for the export, and the day is the day in their time zone. PDF, Word and HTML
exports end with "Made with Nabu" unless the workspace turned that off in its branding settings.

The **Print** button of the viewer, of a share link and of an embedded guide opens the same print view as the PDF,
in a new tab, and prints it. The view shows the guide as the person reads it, with the same rules as the viewer: a
reader of a guide that needs approvals gets its published version. Printing the viewer itself with the browser's
own print command still works and prints every step.
