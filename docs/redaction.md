# Redaction: hiding sensitive data in guides

Nabu looks for sensitive data, such as email addresses and card numbers, in new guides and hides it before anyone else
sees it: it is blurred in screenshots and masked as `••••••` in the text of recorded steps (and in the guide's title and
what each step records about the element that was clicked). Each workspace chooses what
Nabu looks for, what it keeps of the original screenshots, and rules of its own. Owners and admins do this on the
workspace's **Redaction** page (in the top bar, at `/w/{workspace}/redaction`); everyone else sees only the result.

## What is detected

| Detector | What it finds | On for a new workspace |
|---|---|---|
| Email addresses | Addresses such as `anna@example.com` | Yes |
| Phone numbers | 8 to 15 digits written with `+` or `00`, or grouped with spaces, dashes, dots or brackets; not dates, IP addresses or version numbers | Yes |
| Card numbers | 13 to 19 digits that pass the card number check (Luhn) | Yes |
| IBANs | Account numbers that pass the IBAN check | Yes |
| National ID numbers | United States Social Security numbers, United Kingdom National Insurance numbers, Spanish DNI and NIE; and, when ticked, Dutch BSN, Canadian SIN and Australian TFN. Each is checked as its country checks it | The first three |
| API keys and secrets | Keys and tokens with a known prefix (AWS, GitHub, GitLab, Slack, Stripe, OpenAI, Anthropic, Google, Nabu's own), JSON Web Tokens, private keys, and long random-looking strings | Yes |
| Your own rules | See [Custom rules](#custom-rules) | |

The Dutch, Canadian and Australian numbers are plain nine-digit numbers, so they are off by default: order and customer
numbers would match them too often.

Nabu checks each new screenshot, recorded or added in the editor, and the text of recorded steps: instructions, what
was typed, page titles and addresses, and section headings. A change to these settings applies from then on: guides
already made keep what was found in them. Turning **Find and hide sensitive data automatically** off stops all of it.

## Screenshots are read on your server

Screenshots are read with [Tesseract](https://github.com/tesseract-ocr/tesseract), an open-source OCR program that runs
on the Nabu server: nothing is sent to a cloud service. The Docker image includes it, with English; for other languages,
or a server without Docker, see [install.md](install.md#reading-screenshots-ocr). When a server cannot read screenshots,
the Redaction page says so, and only step text is masked.

## Reviewing what was blurred

What the detectors blurred, and what editors blurred by hand, stays a layer over the screenshot while it is reviewed:
people who can edit the guide can keep or remove each blurred area. The review ends when someone finishes it, when the
guide is published, or when the workspace's **review time** has passed (1 to 30 days; 7 unless you change it). What is
blurred is then drawn into the screenshot for good. A new review time applies to reviews that start from then on.

To review everything at once rather than step by step in the image editor, choose **Review all** in the editor's
**Blurred areas** banner (`/guides/{guide}/redactions`). It lists every screenshot of the guide with areas Nabu blurred
that nobody has kept or removed yet, each area outlined and numbered on the screenshot and listed beside it with
**Keep** and **Remove**, a button to keep all of one screenshot's areas, one to keep everything listed, and **Finish
review**. Owners and admins find the same list for the whole workspace, guide by guide, from the **Redaction** page
(`/w/{workspace}/redaction/review`), with a link to each screenshot without its blurs (each opening is in the audit
log). A decision there is the same as in the editor: it is saved as a change to the step, and it is refused if someone
changed the screenshot after the page was shown. The list shows 50 screenshots at a time.

## Original screenshots

- **Keep the original screenshot, for owners and admins only** (the default, also for workspaces that existed before
  redaction): the screenshot as it was is kept, and only the workspace's owners and admins can see it. Each time one is
  opened, the audit log records it.
- **Keep no original**: once a review ends, the original is deleted, and nobody can see what was blurred.

Switching to **Keep no original** deletes the originals kept so far, at once and for good: the page says how many and
asks you to confirm. Screenshots blurred before reviews ended by themselves start their review time then.

The version history follows the same rule (ADR 0057). Once a screenshot's blurs are drawn in, no version of the guide
shows the screenshot as it was any more, not even a version saved before it was blurred, and restoring such a version
leaves the step with the screenshot it has. Versions never keep an original alive: whether it is kept is decided here.

## Custom rules

A workspace can have up to 100 rules of its own, each with a name: patterns, selectors, window and control names and
sites count together. A rule can be turned off without deleting it, and deleting one does not unblur what it found in guides
already made.

- **Pattern**: a [.NET regular expression](https://learn.microsoft.com/dotnet/standard/base-types/regular-expression-language-quick-reference),
  matched without regard to case in screenshots and step text, for example `EMP-\d{5}`. A pattern that is not a valid
  expression is refused, with the reason. Each pattern has 250 milliseconds for each piece of text it is matched
  against; **a pattern that takes longer finds nothing there**, so try new patterns in the tester first.
- **CSS selector**: parts of a web page the browser extension blurs in every screenshot, on the person's own computer
  before anything is uploaded, for example `#account-number`. Their text is left out of the steps too. Selectors reach
  into frames and open Shadow DOM: each frame is checked with the same selectors. A selector cannot contain `{`, `}`,
  `<` or `>`.
- **Window name**: windows the [Windows desktop recorder](desktop-recorder.md) blurs whole, on the person's computer
  before anything is uploaded: every window whose title contains the name, ignoring case, for example `Payroll`. The
  window's title and controls are left out of the steps too.
- **Control name**: controls of a desktop app the desktop recorder blurs, and leaves out of the steps: a control whose
  UI Automation name or automation ID is the name, ignoring case, for example `SalaryBox`. Find a control's name and ID
  with Accessibility Insights or Inspect.
- **Blocked site**: a site the browser extension never records, follows or takes a screenshot of. Write `bank.example`
  for that site only, or `*.bank.example` for it and every site under it. A blocked site wins over everything else.
- **Allowed site**: a site the browser extension records, written the same way. Once a workspace has an allowed site,
  the extension records only on allowed sites.

Sites are matched by host name only, whatever the scheme, port or path. Frames count too: a blocked site shown in a
frame of another page is blurred whole in screenshots, and nothing in it is recorded. People can keep lists of their
own in the extension's options, and an organisation can add to them with managed configuration (see
[extension.md](extension.md#site-lists)); each list can only take sites away, never add one a list blocks.

## Strict mode in the browser extension

**Require strict mode**, under **Recording in the browser**, makes everyone who records in the workspace record in
strict mode. In strict mode the browser extension blurs what the detectors above find in the page, and what the
workspace's patterns find, on the person's own computer: the pixels it uploads are already blurred, and the text of
steps already masked. A pattern that could run for too long in a browser, such as `(a+)+`, is left to the server. The
server still reads every screenshot as well, as without strict mode, so what the extension misses can still be found
here.

Strict mode is off for a new workspace. Without it, people can still turn strict mode on for themselves in the
extension's options, and an organisation can force it on with managed configuration: neither can turn it off when the
workspace requires it. CSS selector rules apply with or without strict mode. See
[extension.md](extension.md#strict-mode) for what the extension does in strict mode.

## Testing what is masked

At the bottom of the page, **Test what is masked** shows what the saved detectors and rules, or a pattern you are trying,
would mask in up to 5,000 characters of sample text. It runs on the server with the same code and time limits as new
guides, says when a pattern ran out of time, and saves nothing.

## Audit log and API

Every change is in the audit log: `workspace.redaction_settings_changed` (the originals policy and the review time
before and after, the detectors and strict mode setting that changed, and how many originals were deleted) and
`redaction_rule.created`, `redaction_rule.changed` and `redaction_rule.deleted` (a rule's name and kind, never its
pattern).

Scripts can do the same through `/api/v1/workspace/redaction`, with an owner's or admin's personal access token
(`guides:read` to read and test, `guides:write` to change): see the API description at `/openapi/v1.json`. The browser
extension reads what applies to recordings, and nothing else, from `GET /api/v1/recordings/policy` (see
[extension.md](extension.md#the-recording-policy)).
