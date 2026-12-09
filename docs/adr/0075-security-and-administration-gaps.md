# 75. Security and administration gaps: signing members out, sharing policy, embed sites per link, and more

- Status: Accepted
- Date: 2026-12-09
- Requirement: SEC-12, ADM-03, SHR-05, SHR-06, ADM-01, ADM-09, BRD-01, and Review all for the redaction review
- Builds on: ADR 0035 (deactivating members), ADR 0038 (server-side sessions), ADR 0043 (the redaction review),
  ADR 0044 (administration and people's data), ADR 0060 (share-link passwords, expiry and embeds), ADR 0063
  (Chart.js), ADR 0066 (branding in the app), ADR 0073 (ASVS level 2)

## Context

The v1 gap report left a few security and administration features part-done. This record keeps the decisions that
are not obvious from the code.

## Decision

### Signing a member out everywhere (SEC-12)

ADR 0038 let people end their own sessions, and ADR 0073 gave the server's operator a command to sign anyone out. A
workspace admin could only end a member's sign-ins by deactivating them, which also hands their content over.

- **Owners and Admins sign a member out** from the Members page or `POST /api/v1/workspace/members/{userId}/sign-out`.
  It does what the operator's command does: their sessions are deleted (each browser is signed out at its next
  request), a new security stamp keeps any older cookie out, and their extension authorizations and tokens are
  revoked, refresh tokens included. Their membership, role and content are untouched; they can sign in again at once.
- **It is account-wide.** A sign-in is to the server, not to a workspace, so there is nothing narrower to end. The
  harm an admin can do with it is to make someone sign in again, and it is audited (`member.signed_out`, with the
  number of browser sessions), so the rules of every other member change are enough: an Admin never signs out an
  Owner, and nobody signs themselves out this way (their Sessions page does that, keeping the browser they use).
- **Personal access tokens stay.** They are not sign-ins: scripts use them, and the person revokes them on their
  Tokens page (deactivation revokes them, ADR 0037).

### Rules for share links (ADM-03, SHR-05)

ADR 0044 let a workspace turn links for anyone off. Two more settings, under **Sharing outside the workspace**:

- **Require a password on links that anyone can open.** Only links anyone can open: a link for members already needs
  a sign-in. A password means the link has no embed code (ADR 0060 embeds only links without one), so the setting
  says so.
- **Most days a link can work** (1 to 3,650, empty for no limit), for every link. As with the expiry people choose
  (ADR 0060), it counts whole days in the person's time zone: the last day can be at most that many days after
  today. A new link with no expiry chosen gets that last day rather than being refused, so making a link stays one
  click; a later day, or no end, is refused.

**When the rules apply.** To a link being made, and to a link being opened to anyone (it gets what a new link for
anyone would need: its password first, and the last allowed day if it had none or a later one). Removing the
password of a link anyone can open, removing an expiry, or choosing a later day than allowed is refused on every link,
older ones included. Otherwise a link made before the rules is left as it is: turning a rule on must not break links
people already use, and revoking them is one click on the settings page (SHR-11). The settings page counts the links that work now and
do not meet the rules, with the end of the last allowed day judged generously (the limit plus one day, the most
any time zone can add), so a link made under the rules is never counted.

**Where.** The rules are `LinkPolicy` in `Nabu.Core`, apart from guides. Pages' links (ADR 0074) go through the same
`SharingService`, so they take the same rules from the same class, and the settings page counts them too. The API
refuses a link that breaks them with the same messages as the dialog, and `GET /api/v1/guides/{id}/link` (or
`/pages/{id}/link`) returns `requirePublicLinkPassword` and `maxExpiryDays` so clients can ask for a password or offer
the right days first. Both settings travel in the workspace file.

### Sites of a link's own (SHR-06)

ADR 0060 let admins list the sites that may frame any of the workspace's guides. A guide shown on one partner's site
needed that site on the list for every guide.

- **A link can list sites of its own**, in its share dialog or with `embedSites` on `PUT /api/v1/guides/{id}/link` (or
  `/pages/{id}/link`, ADR 0074): up to 20, written and checked like the workspace's (`EmbedSites`). The embed page's
  `frame-ancestors` is the workspace's sites and the link's, and nothing else; other links' embeds and every other
  page are unchanged.
- **Whoever can manage the guide sets them**, as they set its password and expiry. They widen nothing the link does
  not already give: only a link anyone can open without a password shows its guide or page in a frame, and that
  item is already open to anyone who has the link. The workspace's switch for links anyone can open still turns them all off.
- The sites go with the link: a new link starts without any, and revoking the link ends them. Changes are audited
  (`link.embed_sites_changed`).

### The dashboard: pages, all stored files, recordings per day (ADM-01)

ADR 0044's dashboard counted guides and the space their screenshots take. It now also shows:

- **Pages**, with those in the trash apart, and the images, videos and files uploaded to them.
- **Space used** by everything the workspace stores: screenshots (kept originals included) and page media, trashed
  items included until they are deleted for good, each file once even when a screenshot and a page share it. The
  breakdown gives screenshots and page media apart.
- **Recordings per day** for the last 30 days (UTC, today last), a bar chart drawn with Chart.js like the analytics
  charts (ADR 0063: served from `wwwroot/lib`, colours from Bootstrap's variables, so light and dark mode work), with
  the same figures in a table and in words for screen readers.

Guides in the trash were counted among the guides as well as in the trash (guides have no query filter for it); they
are now counted only in the trash, as ADR 0044 meant.

### A person's data comes as a zip, with their own files (ADM-09)

ADR 0044's export was one JSON file. It is now a zip (`nabu-my-data-yyyyMMdd.zip`, and the same zip from
`dotnet Nabu.Web.dll user export <email> data.zip`, which now takes a file: Windows PowerShell 5.1 turns a program's
output into text, which spoils a zip; without a file the zip still goes to the standard output):

- `personal-data.json`: the JSON as before, unchanged (format `nabu-personal-data`, version 1);
- `avatar.webp` (or the picture's type): their profile picture, if they have one;
- `recordings/{recording id}/step-001.png` and so on: the screenshots they uploaded in recordings that never became
  guides, numbered in the order the extension sent the steps. The recording ids are those in the JSON's `recordings`.

These are the files that are only theirs, the same ones erasing them deletes. The screenshots in guides and the
images, videos and files on pages are the workspace's content, which other people edit and which a page or guide
keeps when its owner leaves (ADR 0035); they leave with the guide's own exports and the workspace's export, as the JSON
lists the guides and pages the person owns without their content. A file the storage clean-up already removed is left
out. The download is still audited once (`user.data_exported`).

### A warning for colours text cannot be read in (BRD-01)

ADR 0066 lets any colour be chosen and makes it readable where it must be. The settings page now also says when the
chosen colour falls short, so whoever picks it knows the app will not show it exactly as picked:

- **The check is the server's.** Text in the colour must reach 4.5:1 on white (`Branding.ReadsOnWhite`); that is also
  the ratio of white text on it, the pair `--nabu-brand` and the exports' text colours are made to meet. While the
  colour is typed or picked, the page asks `?handler=Contrast` (admins only) and shows what the server says, so the
  page and the app cannot disagree; a saved colour that falls short shows the warning when the page opens, without
  script.
- **It warns and does not block.** The warning gives the ratio, rounded down to one decimal (4.48 shows as 4.4, never
  as 4.5), says that Nabu uses a darker shade where text must be read, and that the colour can still be saved. It is
  in a status region named by the field, so screen readers hear it as it changes.
- **Dark mode is not warned about.** Most strong colours fall short on the dark page, Nabu's own blue among them, and
  the app lightens links there as Bootstrap does; warning about it would warn about nearly every colour.

### Review all (redaction review)

ADR 0043 has editors keep or remove each detected region in the image editor, one step at a time. A guide with many
screenshots, or an admin checking a workspace, needs them in one place:

- **Two lists, one view.** `/guides/{id}/redactions`, for people who can edit the guide (linked from the editor's
  Blurred areas banner, with Finish review), and `/w/{slug}/redaction/review`, for the workspace's Owners and Admins
  (linked from the Redaction page), guide by guide. Both list the screenshots with at least one detected region nobody
  has kept or removed, from `RedactionReviewService.AwaitingReviewAsync`: guides not in the trash, steps in order and
  numbered as everywhere, at most 50 at a time. The database query looks for `"kept":false` in the stored view, then
  each view is read properly; a unit test ties that marker to the view's JSON.
- **What is shown.** The screenshot editors receive (blurs drawn in: the list shows nobody what is under a blur,
  ADR 0043), with an SVG over it that outlines and numbers each detected region, dashed while it waits and solid once
  kept; beside it the same numbers with the detector's name, Keep and Remove, and Keep all for the screenshot. Owners
  and Admins also get a link to the screenshot without blurs, audited as before. No inline style: the overlay is SVG
  attributes and classes.
- **The same decision as the editor's.** `RedactionReviewService.Decide` makes the view with the decisions, and
  `StepService.UpdateAsync` saves it with the step's row version from when the page was shown. So the checks
  (`StepView.WithReviewFrom`: keep or remove only, never add or move), the `step.edited` event, the guide's version
  history, the renditions and the start of the review clock are exactly the editor's, and a screenshot someone changed
  meanwhile is left alone with a message. On the workspace's list each guide's access is checked again for the admin.
- The forms work without scripts. After a decision the page returns to the same screenshot while something in it still
  waits, then to the next.

## Consequences

- Admins can end a member's sessions without taking anything else from them. Personal access tokens are not revoked
  by it: they are the person's own, revoked on their Tokens page; deactivating the member is the stronger step.
- The link rules and per-link sites apply to guides' share links. Pages have no share links yet; the rules are in
  `LinkPolicy` (Core) so that page links can use them when they come.
- The personal-data zip can be large for someone with many unfinished recordings; it is written to a temporary file
  first, so the server needs that much free temporary space while the download runs.
- Review all shows editors nothing they could not see in the image editor, and admins nothing they could not already
  open; every decision is a step change, with its history and audit trail.
