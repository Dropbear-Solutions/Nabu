# 90. Import from Scribe: PDF and Word exports read by layout, with PdfPig and the Open XML SDK

- Status: Accepted
- Date: 2026-12-13
- Requirement: EXP-10 (the PDF and Word exports; HTML and Markdown are not done yet)
- Builds on: ADR 0012 (guides from recordings), ADR 0027 (screenshots stored by their content), ADR 0042 and ADR 0043
  (sensitive text found in screenshots and masked in text), ADR 0061 (the Open XML SDK)

## Context

People moving from Scribe have guides there, and Nabu cannot fetch them from Scribe. Scribe can export a guide, and
its **Export to PDF** and **Export to Microsoft Word** keep every screenshot at full size. Both lay out the guide the
same way:

- the workspace's logo first (a small picture);
- the title (in the PDF, the largest type on the first page; in Word, a Heading 1);
- the description, as ordinary text;
- each step as its number and a sentence ("Click "Reporting"", "Navigate to https://…"), with the step's screenshot
  under it. Scribe has already drawn its orange circle around what was clicked into the screenshot. A typing step has
  no screenshot. In Word, the steps are paragraphs of a numbered list (the List Number style), each followed by a
  paragraph that holds its picture, described as "Screenshot for step N". In the PDF (made with WeasyPrint), each step
  is a card: the number in 14-point bold, the text beside it in 11 points, the picture below, two steps to a page and a
  page number at the foot of each page.

Neither export marks which text is a step, so the steps must be read from how the document looks.

## Decision

**Read the file, put it together as a guide, then store it the way a recorded guide is stored.**

1. **Readers** (`Nabu.Infrastructure/Imports`). `ScribeWordReader` reads a `.docx` with the Open XML SDK, already a
   dependency for Word exports (ADR 0061). It reads paragraphs in order, tables included. A paragraph is a step when
   it is in a counted list (its numbering, or its style's, is not bullets) or in a List Number style. It is the title
   or a heading when its style, or a style it is based on, is Title or a Heading, or when it has an outline level. If
   the document has no numbered list, paragraphs that start "1." or "2)", in order, are steps. Links keep their
   addresses, and pictures are read from their parts. Text boxes and the copies Word writes for older versions are
   skipped. `ScribePdfReader` reads a PDF with **PdfPig** (Apache-2.0, already used by the tests to check PDF exports).
   It takes each word's box, font size and link, and each picture: a JPEG as the file stores it, anything else as the
   PNG PdfPig decodes. JPEG 2000 and JBIG2 pictures cannot be read.
2. **Layout** (`Nabu.Core/Imports/PdfLayout`, pure and unit-tested). Words whose middles are level form a line. A
   line that starts with the next step's number ("3", "3." or "3)") starts that step, and its text is the rest of the
   line. When the number is alone on its line, the text is the line beneath, to its right. The numbers must run 1, 2,
   3, so a "3" in the description or a page number is not a step. Lines of one size, close under each other and
   starting where the paragraph started, carry on its paragraph. A page number in the top or bottom tenth of the page,
   and "Made with Scribe", are left out. Before the first step, the text in the largest type is the title, but only
   when it is larger than the rest (or stands alone). After the first step, text in type at least 1.2 times the steps'
   size is a section heading.
3. **Assembly** (`ImportedGuide.Assemble`, shared by both formats). The first heading is the title. Text before the
   first step is the description. Text after it is a callout: a tip, warning or danger callout when its first word
   says so ("Tip:", "Alert", "Warning"), otherwise a note. A picture is the screenshot of the step before it. Pictures
   before the first step (the logo) are left out, as are pictures narrower than 35 % of the widest in the file (a logo
   on a later page) and a second picture for one step.
4. **Storing** (`GuideImportService`). Who may import, and into which folder, is checked as for "New manual guide":
   Editors and above, in a folder they may add guides to, otherwise their personal space. The guide is a draft owned
   by the person importing, in their language (L10N-03). Each screenshot is processed like an uploaded one: checked
   and re-encoded as lossless WebP, stored by its content (ADR 0027), and checked for sensitive text with the
   workspace's detectors before the guide is saved (PRV-03). What the detectors find is blurred for the workspace's
   review time (PRV-07). Text is masked like recorded text (PRV-06) and sanitised (SEC-14). Addresses written in the
   text become links. A step's verb gives its action ("Click", "Type", "Navigate to", "Select", "Press"; anything else
   is Manual), and a Navigate step's address is its page. The first such page gives the guide its site (LIB-05). The
   guide and all its rows are saved in one transaction, with `GuideCreated` (source `import`) and the rendering job
   (GEN-07). A screenshot that cannot be read leaves its step without one, and the answer counts it.
5. **Where people import.** `POST /api/v1/guides/import` (multipart: `file`, optional `folderId`; scope
   `guides:write`, the upload rate limit) answers 201 with the guide's id, title, number of steps, the screenshots not
   imported and the editor's path. In the library, "Import from Scribe", next to "New manual guide", sends the file to
   it and opens the new guide in the editor. When some screenshots could not be read, the dialog says how many first.

**Synchronous, within limits.** The import runs in the request, as a screenshot upload does. Screenshots are
processed several at a time (half the processors, at least one), and only storing them is one at a time, as it uses
the database. A Scribe export of 19 steps imports in about two seconds. The file may be up to 90 MB, as for a page's
video (ADR 0059): under the 100 MB that Cloudflare Tunnel, Nginx and IIS let through as Nabu sets them up. A PDF may
have at most 1,000 pages, and a guide at most 500 rows (`Guide.MaxSteps`). A picture may be up to 25 MB, as a recorded
screenshot may, and no more than 512 MB of pictures are read from one file, because a Word document's pictures are
compressed in it. PdfPig refuses a picture that says it has more than 60 million pixels before decoding it, and the
image processor checks every picture again.

## Consequences

- PdfPig moves from a test-only dependency to the server (THIRD-PARTY-NOTICES lists it there). It is pure .NET and
  reads untrusted PDFs in the web server's process, limited by the page count, picture sizes and the request's size.
  Anything it throws for a malformed file becomes "The file could not be read". A PDF crafted to exhaust the parser
  (objects nested deeply enough to overflow the stack, or a page that takes very long to read) could still slow or
  stop the server: cancellation is checked between pages, not within one. Only Editors and above can import, under
  the upload rate limit; reading PDFs in a separate process is the remedy if that is not enough.
- The layout rules fit Scribe's exports as they are in December 2026. If Scribe changes its layout, imports may find
  fewer steps or none, and the import then says no numbered steps were found rather than making a wrong guide. The
  readers do not insist on Scribe: a Word document with a numbered list of steps and their pictures imports the same
  way.
- What Scribe drew into a screenshot (its click circle, its own blurs) stays in it: Nabu has no layers for it, so
  there is no highlight to move or remove.
- An import of a few hundred steps takes a while and holds the request, as a large upload does. A background import
  with progress, like exports (EXP-01), is the next step if that is too slow.
- HTML and Markdown exports from Scribe (the rest of EXP-10), and imports from other tools (EXP-11), can use the same
  `ImportedGuide` and `GuideImportService`, with a reader of their own.
