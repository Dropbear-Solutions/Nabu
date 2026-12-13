# Importing guides from Scribe

Nabu can make a guide from a guide exported from Scribe (EXP-10, [ADR 0090](adr/0090-import-from-scribe.md)). The
title, description, steps and screenshots become a new draft guide that you own. You can then edit, share and export
it like any other guide.

## Import a guide

1. In Scribe, open the guide and export it with **Export to PDF** or **Export to Microsoft Word**. Either works: they
   give the same guide.
2. In Nabu, open the library (in the folder you want the guide in, if any) and choose **Import from Scribe**.
3. Choose the `.pdf` or `.docx` file and select **Import**. The guide opens in the editor when it is ready, which
   takes a few seconds for a guide of 20 steps.

You need to be able to create guides (an Editor, Admin or Owner). The guide goes in the folder you have open if you
may add guides there, and otherwise in your personal space.

## What comes across

| From the Scribe export | In Nabu |
|---|---|
| The title | The guide's title. Without one, the title in the file's properties, then the file's name. |
| The description under the title | The guide's description. |
| Each numbered step | A step with the same text. Addresses written in it become links. |
| Each step's screenshot | The step's screenshot, with Scribe's orange click circle drawn in, as it was. |
| A step without a screenshot (typing) | A step without a screenshot. |
| A heading between steps, in larger type | A section heading. |
| Other text between steps | A callout: a tip, warning or danger callout when it starts with "Tip", "Warning", "Alert" or "Danger", otherwise a note. |
| Your workspace's logo, page numbers, "Made with Scribe" | Left out. |

Nabu also reads what each step does from its first word ("Click", "Type", "Navigate to", "Select", "Press"). A
"Navigate to" step keeps its address, and the guide's site is that address's host, so filtering the library by site
finds imported guides and the browser extension's side panel finds them on that site.

## Privacy

Screenshots are treated like recorded ones. Each is checked and re-encoded on the server, and checked for sensitive
text with your workspace's detectors before anyone else can see the guide. Anything they find is blurred, and the
blurs can be [reviewed](redaction.md) for your workspace's review time. Text found by the detectors is masked in the
steps, as in recorded text. Scribe's own blurs are already part of the picture, so they cannot be undone in Nabu.

## Limits and problems

- A file may be up to 90 MB, a PDF up to 1,000 pages, and a guide up to 500 steps.
- **"No numbered steps were found in the file."** The file is not laid out as a Scribe export, for example a PDF
  printed from a web page or a scanned document. Export the guide from Scribe again with Export to PDF or Export to
  Microsoft Word.
- **"The PDF is protected with a password."** Export it again without a password.
- **"The guide was imported, but N screenshots could not be read."** Those pictures are in a format Nabu cannot read,
  or are too large. Their steps have no screenshot. Open the guide and paste or drop the screenshots onto those
  steps.
- Scribe exports in other languages import too, but their steps' action (Click, Type) is not recognised, which only
  matters to the API and AI suggestions.

## With the API

`POST /api/v1/guides/import` takes the file as `multipart/form-data` in the part `file`, and optionally a `folderId`
field. It needs the `guides:write` scope ([api.md](api.md)) and answers `201 Created`:

```json
{ "id": "01a26f20-…", "title": "Order a laptop", "stepCount": 12, "screenshotsNotImported": 0, "editorPath": "/guides/01a26f20-…/edit" }
```

```bash
curl -H "Authorization: Bearer nabu_pat_..." -F "file=@guide.pdf" https://nabu.example.com/api/v1/guides/import
```
