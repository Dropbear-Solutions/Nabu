# 17. Exports: PDF, Markdown and the Nabu guide file

- Status: Accepted; amended by ADR 0061 (HTML and Word exports; one Chromium kept running, a browser context per
  export; PDF and HTML use the stored WebP images as they are)
- Date: 2026-12-06
- Requirement: EXP-01, EXP-02, EXP-09, PRV-01, PRV-02, NFR-08, SEC-14

## Context

v0.1 exports a guide three ways: PDF (EXP-01), Markdown with its images in a zip (EXP-02), and an open, documented
format (EXP-09). The brief asks for PDFs printed from a dedicated print view with Playwright, and for progress over
SignalR. An export must never reveal a blurred region (PRV-02) or anything typed into a password field (PRV-01).
It must also never reach someone who cannot open the guide (acceptance criterion 11). Printing a long guide takes
seconds, so it cannot happen inside a web request.

## Decision

**Formats.** The viewer's Export menu offers:

- **PDF**: `<title>.pdf`.
- **Markdown**: `<title> (Markdown).zip`, holding `guide.md` and `images/step-001.png` and so on.
- **Nabu guide file**: `<title>.nabu.zip`, holding `guide.json` and the same images. Its schema is documented
  in [docs/guide-format.md](../guide-format.md) and versioned (`schemaVersion: 1`).

File names come from the title. Characters that are invalid on any common file system are removed, Windows
reserved names are avoided, and names are cut to 100 characters without splitting a character.

**Only finished images.** Every format uses the flattened rendition of each screenshot (ADR 0015), converted to
PNG. The blur is burnt into its pixels and the highlight is drawn on. Exports never include an original screenshot
or the editing layers (blur rectangles, highlight, annotations). So the guide file is a published copy, not a
backup: a full workspace backup with originals is EXP-08 (v1). Exports read stored step text, which never holds a
password (PRV-01). A test records a sign-in with the extension, exports it in all three formats, and checks that
the password is in none of them.

**A background job.** `POST /api/v1/guides/{id}/exports` with `{ "format": "Pdf" | "Markdown" | "Native" }` answers
202 with the export's status address. A `guide.export` job builds the file in a temporary folder and stores it in
the blob store under `exports/{guideId}/{exportId}`. Like every blob, it is encrypted at rest when that is turned on
(ADR 0006). The job runs up to 3 attempts and survives restarts (NFR-08). Some failures cannot be fixed by trying
again: the requester lost access to the guide, or Chromium is missing. Those fail the export at once with a reason
the person can read.

**Only the requester downloads.** The status (`GET .../exports/{exportId}`) and the file (`.../file`) are served
only to the person who asked for the export. Even then, they must still be able to open the guide: the guide policy
answers 404 otherwise (ADR 0011). Anyone else gets 404, workspace admins included: they can export the guide
themselves. The file is sent as an attachment, with `Cache-Control: no-store` and
`Content-Security-Policy: default-src 'none'; sandbox`. `/media` never serves keys under `exports/`. Files expire a
day after they are made. A maintenance task deletes expired files (the blob first, then the row) and failed exports
older than a day. It also fails exports that have been stuck for more than two hours.

**Limits.**

- A person may have at most 5 exports waiting or running at once (`Export:MaxPendingPerUser`). The next request
  gets 429.
- A person may request at most 30 exports in 10 minutes (rate limiter `export`).
- A server prints at most 2 PDFs at once (`Export:MaxConcurrentPdfs`); further PDFs wait their turn.
- One PDF may take at most 2 minutes (`Export:PdfTimeout`).

**Printing PDFs.** The job renders the guide with a dedicated print view (`GuidePrintView`): the title, a details
line, the description, then each step with its number, its instruction and its screenshot. Each step is kept on one
page when it fits. Chromium's headless shell prints the view through Playwright:

- The page is A4, with the guide's title and "page / pages" in every footer.
- The PDF is tagged and has an outline (accessible PDF/UA is A11Y-05, v2).
- Chromium is started for each export and closed after it. This costs a fraction of a second but keeps exports
  apart, and no browser sits idle in memory.

The instructions are HTML sanitised when they are saved (SEC-14). Even so, the printing browser is shut off from
everything:

- JavaScript is off, service workers are blocked and downloads are refused.
- Every request is intercepted. The print view and its images are served from memory under the reserved address
  `https://export.nabu.invalid/`. Every other request is aborted, so a link or image in a guide can never make the
  server fetch something.
- As a second line of defence, a Content-Security-Policy meta tag allows images only from that address.

Chromium is not part of .NET. The Docker image installs the headless shell, with its libraries and fonts, using
the Playwright driver published with the app, so their versions always match. A CI check starts it in the image as
the app's user. Without Docker, an administrator installs it with the Playwright CLI or points
`Export:ChromiumExecutablePath` at an existing Chromium. If Chromium cannot start, the PDF export fails with a
message asking for it to be installed, and the server log says the same. `Export:PdfEnabled=false` removes PDF from
the menu. QuestPDF was not used: the brief chose the print view, and the print view reuses HTML rather than
duplicating the layout in code.

**Markdown.** A small converter turns the sanitised HTML subset into CommonMark (plus `~~strikethrough~~`).
Text is escaped, so text recorded from a web page cannot become Markdown formatting or a link. Links are kept only
for `http`, `https` and `mailto` addresses.

**Progress over SignalR.** The browser connects to `/hubs/exports` (signed-in users only). The job sends
`exportUpdated` messages only to the person who asked, identified by their user ID, as the export moves on in
steps of at least 5%. The same status is in the database. The page also polls the status address: every second
while it has no live connection, every 5 seconds while it has one. So a blocked WebSocket only makes progress
slower, never stuck. When the export succeeds, the page downloads the file. The hub uses the sign-in cookie, which
is `SameSite=Lax`, and the server has no CORS policy, so another site cannot connect as the person.
There is no SignalR backplane: Nabu runs as one web container (ADR 0005). A second instance would miss pushes and
fall back to polling.

## Consequences

- The Docker image is about 290 MB larger to download (about 1 GB larger unpacked): Chromium's headless shell
  with the libraries and fonts it needs, and the Playwright driver with its Node.js runtime.
- An exported file is a copy: once downloaded, Nabu cannot take it back. Because it holds only finished images and
  stored text, it cannot reveal a blurred region or a password.
- A guide imported from a guide file in a later version cannot have its blur or highlights edited, since the
  layers are not exported. EXP-08 (v1) adds a full backup.
- Exports are not kept: a person exports again rather than downloading an old file. The menu creates a new export
  every time, so it always matches the guide.
- Scaling out to several web servers would need a SignalR backplane for live progress; polling keeps it working
  without one.
- The time limit for a 50-step PDF (NFR-05, v1) is not enforced in v0.1. ADR 0061 meets it, and a test measures it.

*Amended 2026-12-10:* (NFR-08) An export whose job failed for good can be tried again by an Owner or Admin of the
workspace (Try again on the dashboard) or by the operator (`jobs retry`) while its record is kept (a day): it goes back
to `Queued`, and the clean-up does not fail it as stuck while its job waits or runs. The person who asked for it
downloads it as usual.
