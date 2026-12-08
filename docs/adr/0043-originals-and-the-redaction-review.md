# 43. Originals and the redaction review: what editors see, and when blurs become permanent

- Status: Accepted; amended in M14 for steps copied from another guide (EDT-11, below)
- Date: 2026-12-07
- Requirement: PRV-07 (with PRV-02, PRV-03, IMG-08)
- Builds on: ADR 0011 and ADR 0015 (blur as a layer over the original), ADR 0027 (content-addressed images),
  ADR 0028 (renditions), ADR 0042 (detection); gap report design change D4 and question Q2

## Context

In v0.1, people who can edit a guide received the original screenshot, with blurs as layers drawn in the browser
(ADR 0011). PRV-07 asks for the unredacted original to be kept "separately with restricted access, or not at all
(configurable)". The maintainer decided (Q2):

- Originals are kept for the workspace's Owners and Admins only; that is the default for new and upgraded workspaces.
- "Keep no original" is a setting an admin can choose.
- The model in D4 applies: editors work on the redacted image, and pending redactions can be removed until the review
  ends.

## Decision

**What each person receives.**

- **Readers** get renditions with blurs, detected regions, crop and highlight baked in (unchanged).
- **Editors** get the *editor rendition* (`RenditionSizes.Editor`): full size, lossless, every blur and detected
  region baked in, no crop and no highlight. The editor draws those two itself.
  - It is served at `/guides/{id}/steps/{stepId}/editable`, a stable address that redirects to a URL signed for the
    editor, versioned by the step's row version.
  - The step's layers keep their coordinates in its pixels, which are the original's.
  - When an editor moves or removes a blur, the server renders the image again from the stored screenshot. The
    editor never receives the pixels under a blur.
- **The stored screenshot** is served only to the workspace's Owners and Admins, at
  `/guides/{id}/steps/{stepId}/original`, and every opening is audited (`image.original_viewed`).
  - Anyone else gets 404, as if it did not exist, and share links never reach it.
  - The media endpoint checks the role again for every request.
- Exports were already made from readers' renditions, so they never contain originals.

**The review.**

- What is under review: everything blurred in a screenshot, whether a person blurred it (`Blurs`) or the detectors
  found it (`Redactions`), is under review while it is a layer. Every image served has it blurred, the editor's
  included.
- What editors can do during the review:
  - Move or remove their own blurs.
  - Mark a detected region as kept, or remove it.
  - They cannot add, move or relabel a detected region: when a step is saved, the server keeps only the regions it
    found and accepts only "kept" and "removed" for them (`StepView.WithReviewFrom`).
- When the review ends, whichever comes first:
  - someone who can edit the guide chooses **Finish review** (`POST /api/v1/guides/{id}/redactions/finish`, audited as
    `redaction.review_finished`);
  - the guide is **published**;
  - the workspace's **review time** passes: 7 days by default, at most 30, counted from the first blur since the
    screenshot was last flattened. It is stored per step as `FlattenDueUtc`, and an hourly task queues the steps
    that are due.
- Upgraded data: screenshots blurred before this release have no review time. They wait for Finish review or
  publishing, unless the workspace stops keeping originals (below).

**Flattening.**

- When the review ends, a job draws every blur and detected region into a new lossless image (the editor rendition),
  stores it by content (ADR 0027), points `ImageBlobKey` at it, and removes the blur and region layers. The highlight
  and crop stay layers.
- The update applies only if nobody changed the step meanwhile (row version). It is retried, and a step that keeps
  changing waits for the next run.
- Under **Keep the original, for owners and admins only** (`KeepForAdmins`), the screenshot as it was moves to
  `Step.OriginalBlobKey`.
  - Once flattened, a screenshot is flattened again only if someone blurs something new. The first original is the
    one kept.
- Under **Keep no original** (`KeepNone`), nothing else is kept. Once no step shows the old image, the storage
  clean-up deletes it after its grace period.
- `ImageFlattenedUtc` records when a screenshot was last flattened. A new image uploaded to the step starts over.
- Copies of a step share its images and its state of review.

**Changing the policy.**

- Switching to "Keep no original" is confirmed by the admin, who is told how many originals will go, and is audited.
  It then:
  - deletes the kept originals at once (the clean-up removes the files);
  - starts the review time of every screenshot that has something blurred and no review time yet, in batches by a
    resumable job, so no original outlives the policy for longer than the review time.
- Switching back keeps the originals of screenshots flattened from then on; nothing already deleted comes back.

## Amendment: steps copied from another guide (EDT-11, M14)

A person who can only read a guide may copy its steps into a guide they edit. If the copies kept the stored screenshot
with its blur and redaction layers, removing a blur in the copy would show them what the other guide's editors hid.
So a copied screenshot with anything blurred is the picture editors see (`ToEditorBase`: blurs and redactions drawn
in), stored as a file of its own; the copy keeps the highlight, crop and annotations as layers, has no original and
no review. A screenshot with nothing blurred is shared by key (ADR 0027), without its original. Copies only come from
guides of the same workspace that the person can read.

## Consequences

- Editors can no longer see under a blur, their own blurs included. To change what is under a blur after the review,
  they replace the screenshot.
- The editor reloads a step's image after every change of its blurs. Rendering is server-side and cached by
  source hash (ADR 0028), so this is one render per change.
- A flattened screenshot's row version changes. An editor who has the step open gets one conflict and reloads
  (ADR 0027), and the editor waits for the job after Finish review or publishing, then shows the new images.
- The audit log records each time an admin looks at an original, each finished review and each change of the policy.
  It never records what was under a blur.
- Under "Keep no original", a screenshot's original exists until its review ends, at most the review time. An
  administrator who needs less sets a shorter review time.
