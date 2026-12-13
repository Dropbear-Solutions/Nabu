# 42. Detecting sensitive data: detectors, OCR on the server, text masking and custom rules

- Status: Accepted
- Date: 2026-12-07
- Requirement: PRV-03, PRV-05, PRV-06, PRV-10
- Builds on: ADR 0011 (layers over the screenshot), ADR 0027 (content-addressed images), ADR 0043 (originals and review)

## Context

Screenshots of real work show email addresses, phone numbers, card numbers, bank accounts, national ID numbers and
API keys. The v1 brief asks Nabu to find them, blur them in screenshots (PRV-03) and mask them in step text (PRV-06),
to let workspaces add their own patterns and CSS selectors (PRV-05), and to do all of it on the server, with no cloud
service (PRV-10). The maintainer allowed the `tesseract` command-line program as the OCR engine (Q12).

Two risks shape the design. False positives make guides unreadable, so each detector must be strict. And patterns,
some written by admins, run on text that people control, so no pattern may hold up the pipeline.

## Decision

**Detectors** (`Nabu.Core.Privacy.SensitiveText`), one per kind, each checking more than a shape:

| Kind | Rule |
|---|---|
| Email | An address with a domain that has a dot. |
| Phone | International (`+` or `00`) or formatted with spaces, dots, dashes or brackets. Without an international prefix, at most 12 digits. Dates, times, IP addresses and version numbers are not phone numbers. |
| Card number | 13 to 19 digits, in groups or not, passing the Luhn check. |
| IBAN | Country code, check digits and account, passing the mod-97 check. |
| National ID | The formats in `NationalIds`, each with its own check: US SSN, UK National Insurance number and Spanish DNI on by default; Dutch BSN, Canadian SIN and Australian TFN off by default, because a nine-digit number with a passing checksum is common in other data. |
| API key | The known shapes of AWS, GitHub, GitLab, Slack, Stripe, OpenAI, Anthropic and Google keys and of Nabu's own tokens, JSON Web Tokens, PEM private keys, and long random-looking strings that are not GUIDs. |
| Custom | A workspace's own regular expressions (PRV-05). |

- Matches never overlap: where two detectors find the same text, the more specific one wins.
- Every regular expression, the workspace's included, runs with a 250 ms time limit. A pattern that times out finds
  nothing, and the step is saved anyway.

**OCR on the server** (PRV-10, `TesseractOcrEngine`).

- How it runs: Tesseract 5 is installed in the Docker image (`tesseract-ocr`, `tesseract-ocr-eng`) and runs as a
  child process with fixed arguments and no shell. The PNG goes to its standard input, and word boxes come back as
  TSV.
- Image preparation: screenshots narrower than 1600 pixels are read at twice their size, because Tesseract reads
  small screen text badly.
- Settings: page segmentation mode 11 ("as much text as possible, in no order") suits screens; words read with less
  than 40% confidence are ignored.
- Limits: each run has a 60-second time limit, and at most half the server's cores run Tesseract at once. Each process
  is limited to one thread (`OMP_THREAD_LIMIT=1`): with OpenMP's default, two processes at once were over 100 times
  slower than one.
- Configuration: the `Redaction:Ocr` section sets the program, languages, mode, confidence and limits.
- When OCR is unavailable: if the program is missing, or OCR is switched off, a warning is logged at start-up, step
  text is still masked, and screenshots are not read. Nothing is ever sent outside the server.
- Rejected alternative: the .NET Tesseract wrapper. It loads native libraries by version-specific names that Linux
  distributions do not ship.

**From words to boxes** (`OcrLayout`).

- The words of a line are joined with single spaces, so a value split into several words (an IBAN in groups, a
  phone number) is still found.
- A match covers every word it touches, whole, plus a 4-pixel margin, so no part of the value stays readable.

**When.**

- A recording's screenshots are read in parallel before the guide is saved. An image uploaded or pasted into a step
  is read before the step is saved.
- What is found is stored on the step as detected regions (`StepView.Redactions`). Each region has an ID, its box,
  its kind and, for national IDs and custom rules, which format or rule it came from. A region starts as waiting
  for review.
- Every image served blurs detected regions exactly like a person's blur (ADR 0043 covers the review).

**Text masking** (PRV-06).

- What is masked: in a guide generated from a recording, the same detectors mask, as `••••••`, the step
  instructions, typed values, page addresses, page titles and section headings. They also mask the guide's title
  (made from what was clicked, GEN-04, and sent in `guide.created` and webhooks) and the words each step keeps
  about its target: a page element's label, text and selector, or a desktop control's name.
- Masking happens before the guide is saved, so the unmasked text is never stored.
- Text people write in the editor is theirs and is not masked: masking it would fight the person typing it.

**Workspace settings and rules** (PRV-05).

- Detector settings are stored as JSON on the workspace (`RedactionSettingsJson`; null means the defaults).
  Owners and Admins can turn automatic redaction off, turn single detectors off, and choose national ID formats.
- Rules live in a `RedactionRules` table:
  - A pattern runs in screenshots and in step text.
  - A CSS selector is for the browser extension's strict mode (PRV-04, M11): the extension covers matching elements
    before capturing, so their content never leaves the device.
  - A window name is for the desktop recorder (v1.0).
- Patterns are checked to compile, with the time limit, when they are saved, and admins can try them out on sample
  text first.

## Consequences

- Detection only proposes. A person reviews every detected region (ADR 0043), so a false positive costs a click, and
  a false negative is no worse than before v1.
- OCR adds about half a second per screenshot on one core; a recording of 50 steps takes a few seconds more to
  become a guide.
- Tesseract reads English by default. Other languages need their language data installed and listed in
  `Redaction:Ocr:Languages`.
- Detection runs when a screenshot is saved. Changing the settings does not re-read existing screenshots; an admin
  who adds a rule does so for what comes next.
- A redaction audit report (PRV-08) and face blurring (PRV-09) are v2. The kinds and rule IDs stored on each region
  are what PRV-08 will report on.
