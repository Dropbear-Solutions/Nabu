# 47. Strict mode, the recording policy, and managed configuration

- Status: Accepted
- Date: 2026-12-07
- Requirement: PRV-04, PRV-05 (CSS selector rules), ADM-08 (with CAP-16, whose lists travel the same way)
- Builds on: ADR 0011 (blur-safe media), ADR 0042 (detecting sensitive data), ADR 0043 (originals), ADR 0045 (recording
  API v1.1), ADR 0046 (frames, Shadow DOM and site lists)

## Context

Since v0.4 the server finds sensitive data in new guides and blurs it (ADR 0042). The screenshots it reads were
uploaded as they were taken, so the unblurred pixels reach the server, and its owners and admins can see the original
(ADR 0043). Some organisations need more: data such as card numbers must never leave the person's computer at all
(PRV-04, "strict mode"). Workspaces could already save CSS selector rules (PRV-05), but nothing applied them. And
organisations that roll the extension out to every computer need to set it up centrally, and lock what matters: the
server, strict mode, the sites never recorded (ADM-08).

The extension must therefore learn the workspace's rules, find sensitive data in the page, and blur it before a
screenshot is kept anywhere. None of this can depend on the server being reachable when the step is taken.

## Decision

**The recording policy.** `GET /api/v1/recordings/policy` returns what the current workspace (the `X-Nabu-Workspace`
header, as for the other recording calls) asks of recorders:

```json
{
  "strictMode": true,
  "detectors": {
    "automaticRedaction": true, "emails": true, "phones": true, "cardNumbers": true, "ibans": true, "apiKeys": true,
    "nationalIdFormats": ["us-ssn", "uk-nino", "es-dni"],
    "patterns": [{ "id": "1b9d…", "pattern": "EMP-\\d{5}" }]
  },
  "selectors": ["#account-number"],
  "windowNames": [],
  "sites": { "blocked": ["*.bank.example"], "allowed": [] }
}
```

- It is in the recordings group: the `recordings:write` scope, which the extension's token has, and the recording rate
  limit. Editors and above may read it (the `WorkspaceEditor` policy), as they are the people who record. It lists
  only enabled rules, in the order they were made, without their names. The answer is `Cache-Control: no-store`.
- The admin API (`/api/v1/workspace/redaction`) stays for owners and admins: it holds more than a recorder needs, such
  as the originals policy and the rules' names, and needs other scopes.
- `GET /api/v1/server-info` announces it with `apiMinorVersion: 2`. With an older server the extension records with no
  workspace policy; the person's and the organisation's rules still apply.
- The extension keeps each workspace's policy in `chrome.storage.local`. It fetches it again when a recording starts
  (waiting at most 3 seconds), when the person signs in or chooses a workspace, and while the popup is open if the
  copy is more than 10 minutes old. A recording started without a network follows the policy last seen. A recording
  into a workspace whose policy was never read (on a server that has one) is in strict mode with the server's default
  detectors, and the popup says why: the workspace may require it.

**Strict mode as a setting.** `RedactionSettings.StrictMode` is part of the workspace's redaction settings (JSON in the
existing column; no migration), off by default. Owners and admins turn it on with **Require strict mode** on the
Redaction page, or with `strictMode` in `PUT /api/v1/workspace/redaction`. The change is in the audit log's
`workspace.redaction_settings_changed` like the detectors (`strictMode: on|off`). A person can turn strict mode on for
themselves in the extension's options. An organisation can force it on (below). Any of the three turns it on, and none
can turn it off for the others.

**What the extension does before every screenshot** (`measureTab`, `composeMeasurements`, `guardedCapture`):

1. Each frame's recorder measures, in its own viewport: every element a selector rule names (with or without strict
   mode), and in strict mode every piece of text the detectors find. Text is read in blocks (an element and the inline
   elements in it), so a value split over several spans is still found, and each match becomes the boxes of the lines it
   is drawn on. Field values, placeholders and the chosen option of a list are checked too; a field that holds a secret
   is blurred whole without being read (PRV-01). Open shadow roots are included (CAP-15). Each box gets 3 CSS pixels of
   margin.
2. The service worker moves every frame's boxes into the top page (ADR 0046) and adds what is not known to be safe:
   frames Nabu may not record, whole; in strict mode, frames whose recorder did not answer within 1.5 seconds or could not
   read all their text (more than 4,000,000 characters), whole; frame elements whose frame did not say who it is; and,
   in strict mode, the whole page when the page itself could not be read through. When the page itself does not
   answer, no screenshot is taken and the step is kept without one.
3. It measures just before and just after `captureVisibleTab`, and blurs both sets of boxes, so a page that moves during
   the capture is still covered.
4. It blurs on the person's computer with an `OffscreenCanvas`: the same "destroy, don't soften" blur as the server's
   (ADR 0011). Each region is reduced to block averages of 12 to 48 pixels, quantised and jittered with noise, then
   smoothed. Only the blurred PNG leaves the capture function: the capture queue, IndexedDB, the upload and therefore
   the server never see the pixels under the blur.

Nothing is measured, and the page is not asked, for a recording without selector rules and without strict mode on a
page whose frames may all be recorded.

**What strict mode does to step text.** Before a step is kept, the typed value, the chosen option, the element's label
and text, and the page's address and title are masked with the detectors (`••••••`). The text of an element a selector
rule names is never kept, typed values included (`••••••`), with or without strict mode.

**The detectors in TypeScript.** `shared/detectors.ts` is a port of `Nabu.Core.Privacy.SensitiveText` and
`NationalIds`, with the same rules and the same test cases as the .NET tests. A workspace's patterns are .NET regular
expressions; the extension runs them as JavaScript ones, without regard to case. A pattern JavaScript cannot read, or
one that could run for too long in a page (a repeat inside a repeat, such as `(a+)+`, or longer than 500 characters), is
left to the server, which runs every pattern with a time limit.

**The server keeps its own checks.** The server finds and blurs sensitive data in what it receives, with OCR, as before
(ADR 0042). Strict mode is the first of two passes, not a replacement.

**Managed configuration (ADM-08).** The Chrome and Edge package declares `storage.managed_schema` with five settings,
read with `chrome.storage.managed`. Firefox has no schema in the package: it reads the same settings from the `3rdparty`
section of its `policies.json`, and the extension checks each value's type itself.

| Setting | Type | Effect |
|---|---|---|
| `serverUrl` | string | The only server. The options page shows it as set by the organisation; no other can be added or chosen. The person still connects to it (which grants access to it) and signs in. *Amended by ADR 0082 (ADM-08): with `lockServerUrl` false it is only suggested, and other servers can be added and chosen.* |
| `strictMode` | boolean | `true`: every recording is in strict mode. `false` or not set: the workspace and the person decide. |
| `blockedSites` | strings | Added to the workspace's and the person's blocked sites. |
| `allowedSites` | strings | When set, Nabu records only on these sites, whatever the workspace and the person allow. |
| `selectorRules` | strings | Added to the workspace's CSS selector rules. |

Managed settings only add strictness: there is no setting to turn strict mode off, unblock a site or remove a
selector. A value of the wrong type is ignored, as is a list entry that is not a site or a selector the server would
accept. A change of policy applies at once, also to a recording in progress (`storage.onChanged`). How the three
sources combine is one function, `mergeRules`, with unit tests for every combination. Example policies for Windows
(registry and Group Policy), Intune, macOS, Linux and Firefox are in `docs/extension.md`.

**How the extension's code is told the rules.** The service worker sets the selector rules in each frame
(`globalThis.__nabuConfig`, set by a function run just before the content script) and sends the detector settings with
each measurement request. Nothing of the policy is given to the page's own scripts.

## Consequences

- In strict mode, what the detectors and selector rules find never leaves the computer, in pixels or in text. v0.5
  acceptance criterion 4 is tested end to end: the screenshots the extension uploads are read back byte for byte as
  they reached the server and run through Tesseract, and none of an email address, a phone number, a card number, an
  IBAN, an API key or a typed address can be read, while the page's heading can.
- The original kept for owners and admins (ADR 0043) is the screenshot as uploaded: what strict mode blurred cannot be
  unblurred by anyone. A false positive can only be fixed by recording again, or by a screenshot taken by hand.
- Strict mode only finds text that is text: data drawn in an image or a canvas, or in a closed shadow root, is not
  found on the computer. The server's OCR still reads the uploaded screenshot; selector rules can name such elements.
- Each screenshot in strict mode costs a walk over the page's text in every frame; a very large page (more than 4
  million characters in a frame) is blurred whole rather than read in part.
- A recording keeps the rules it started with, apart from the person's and the organisation's changes, which apply at
  once. A workspace's change applies from the next recording.
- Strict mode protects against capturing data by accident. It does not protect against a page written to defeat it.
- The policy also carries `windowNames` for the desktop recorder of v1.0; the browser extension ignores them.
