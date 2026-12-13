# 61. HTML and Word exports, branded exports, and a warm Chromium

- Status: Accepted; callouts in Word amended by ADR 0077
- Date: 2026-12-08
- Requirement: EXP-03, EXP-04, BRD-02, NFR-05
- Amends: ADR 0017 (Chromium is no longer started for each export; PDF images are no longer made PNG first)
- Builds on: ADR 0017 (exports), ADR 0028 (renditions), ADR 0051 (the workspace file), ADR 0060 (embed sites)

## Context

v0.5 exports a guide as a PDF, as Markdown and as the Nabu guide file (ADR 0017). v1 adds one HTML file that works on
its own (EXP-03) and a Word document (EXP-04), and asks that exports carry the workspace's logo, colours and footer
text (BRD-02). A PDF of a 50-step guide must be ready in under 10 seconds (NFR-05). Measured before this change, on a
guide of 50 full-HD screenshots: 12.2 seconds, of which 9.6 went on turning each step's flattened image into a PNG
and 2.5 on Chromium printing.

## Decision

**HTML (EXP-03).** One file, `<title>.html`, from the same renderer as the PDF's print view, with styles for screens
as well as paper. Every image is inside the file as a `data:` address: each step's flattened screenshot (PRV-02) and
the logo. The page has no script, and its Content Security Policy (`default-src 'none'; img-src data:; style-src
'unsafe-inline'`) lets it load nothing, from anywhere, so it opens offline and cannot be made to call out. Images are
written into the file in base64 as it is streamed, never held as one long string. Like every export it is a download:
it is sent as an attachment with `Content-Security-Policy: default-src 'none'; sandbox`, so it never runs as a page of
the Nabu site.

**Word (EXP-04).** A `.docx` made with the Open XML SDK (MIT, Microsoft; the library section 29 of the requirements
names for Word export):

- The logo, the title (Word's Title style), the details line and the description; then each step's text and its
  screenshot. Steps are one Word numbered list, numbered straight through section headings (Heading 1, so Word's
  navigation pane lists them) and callouts.
- A callout is a box: its paragraphs share a style with borders and shading in the print view's colours, and the first
  is its label in bold. Word draws one box only round paragraphs indented alike, so inside a callout a list is
  written with its bullets or numbers as text and a quote is not indented. A one-cell table would have kept any
  content in one box, but Word's accessibility checker flags tables without a header row and Word's own PDF export
  tags a bordered table as a data table. *Amended by ADR 0077 (EXP-04, as the v1 brief asks): a callout is now a
  shaded one-column table whose first row is a header row holding the label, which answers both points.*
- Screenshots keep their size at 96 dpi, made smaller in proportion to fit the page beside the step's number and at
  most 190 mm high, with a thin border; each is described for screen readers ("Screenshot of step 3"), and a step's
  text is kept on the page of its screenshot.
- Rich text comes from the sanitised HTML (SEC-14): bold, italic, underline, strike-through, code, code blocks (their
  spaces and tabs kept), quotes, lists (Word's own numbering, each numbered list starting at 1) and links (to http,
  https and mailto addresses only; any other keeps its words). Characters XML cannot hold are dropped.
- The document's language, title, author and dates are set, it opens in Word's current mode (not compatibility mode),
  and built-in styles keep their built-in names, so Word shows them in its own language. Tests check every document
  against the Office 2019 schema with the SDK's validator.
- The SDK keeps every part it writes in memory (220 MB for 200 MB of images, measured), so the document is built with
  empty pictures and then copied into the output, entry by entry, with the image files streamed in their place.

**Branding (BRD-02).** A workspace has a logo (ADM-02, as before), a colour (`#rrggbb`; none means Nabu's blue,
`#0d6efd`) and a line of footer text (up to 200 characters). Admins set them in the new Branding section of the
settings page; a change is audited as `workspace.settings_changed`, saying whether the footer text changed, not what
it says. PDF, Word and HTML exports then:

- start with the logo, described by the workspace's name;
- draw the rule under the title in the colour, and the step numbers: in the PDF and HTML on a badge of the colour,
  with white digits when they read on it at 4.5:1 or better and black ones otherwise (the two ratios multiply to 21,
  so one of them always does); in Word, where the numbers are text, in the colour darkened until it reads on white at
  4.5:1;
- end every page with the footer text (in the footer of each page of the PDF and the Word document, at the end of the
  HTML page).

Markdown and the Nabu guide file carry content to other tools and stay plain. The colour is checked when it is saved,
and again whenever it is written into a page: a stored value that is not a colour is never written. The workspace file
(EXP-08) carries the colour and the footer text, and the sites that may show guides (SHR-06, which it did not carry
yet); an import checks them as the settings page does.

**A warm Chromium (NFR-05).** One headless Chromium per server, started by the first PDF and then kept running. Each
export gets a browser context of its own (its own cookies, storage and request routing, shared with no other export),
closed when the export is done; JavaScript stays off and every request is still answered from memory or refused
(ADR 0017). A browser that crashed or was closed is started again by the next export. The limit of PDFs printed at
once stays (`Export:MaxConcurrentPdfs`). *Amended 2026-12-10:* a server that runs background jobs starts Chromium
five seconds after it starts (`Export:StartChromiumAtStartup`, on by default), so not even the first PDF after a start
or an update pays for the launch; the brief asks for a warm instance, and the first export used to wait for it.

**Images as they are stored, for PDF and HTML (NFR-05).** Full-size renditions are lossless WebP (ADR 0028), which
Chromium and every current browser read, so the PDF and HTML exports use them as they are: the same pixels as the PNG
they were turned into before, without the work. Word, Markdown and the guide file still get PNG, which every tool
reads, made up to four at a time (half the server's processors). The renditions themselves are found, or made, one
after another, as they share the database.

**Measured.** `ExportPerformanceTests` prints a guide of 50 steps, each a 1920×1080 screenshot with a blur and a
highlight whose renditions were made as recording makes them, after one export has started Chromium: 4.0 seconds from
asking to the file being ready (12.2 before), on the development container. The test fails above 10 seconds.

## Consequences

- A server that runs jobs keeps a Chromium process running (about 150 MB) from shortly after it starts until it stops
  (from its first PDF with `Export:StartChromiumAtStartup` off).
- An HTML export is large: each image in base64 is a third bigger than the image itself.
- HTML and PDF exports embed WebP. Every browser released since 2020 shows it; older ones show no screenshots.
- A Word document follows the guide's structure, not the print view's look: Word's fonts, numbers as coloured text.
- Bulk exports (LIB-09) offer Word and HTML too, each guide's file stored in the zip as it is (HTML compressed).
- The colour is the one BRD-01 (M21) will use for the app and the viewer.
