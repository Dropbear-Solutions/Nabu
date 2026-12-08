# 28. Responsive renditions, stored by what they show

- Status: Accepted
- Date: 2026-12-07
- Requirement: GEN-07, NFR-04, PRV-02, IMG-08
- Amends: ADR 0014 (image addresses for pages), ADR 0015 (image layers)

## Context

v0.1 cached two renditions per step (a 400 px lossy thumbnail and the full-size lossless flattened image) in
`StepRenditions`, keyed by step and kind. Pages always loaded the full-size image. GEN-07 and NFR-04 ask for WebP
at 400, 800, 1280 and 1920 px with `srcset`, and copies of a step (and later versions) should share renditions.

## Decision

**What a rendition is of.** `Steps.ImageSourceHash` is a persisted computed column: SHA-256 of the UTF-16 text
`{ImageBlobKey}\n{ViewJson}`. The database computes it, so no code path can change an image or its layers without
changing it. `ImageSource.Hash` is the same function in .NET; a test keeps the two equal.

**Where renditions live.** `ImageRenditions` is keyed by (source hash, renderer version, size). Sizes are 400,
800, 1280 and 1920 (lossy WebP, quality 80 for 400 and 90 above, scaled down to at most that width) and `Full`
(lossless, the image's own size, for exports and "open full size"). A size at or above the image's width is never
made: the full image stands in for it. Two steps that look the same share every rendition. Each render writes a new
random key, `renditions/{random}.webp`, and inserts its row with `WHERE NOT EXISTS`; the loser of a race deletes
its own file and uses the winner's. A file is therefore only ever deleted together with the row that names it.

**Serving.** A rendition is served only while a step of the guide in the URL's context (ADR 0027) has its source
hash and only if the current renderer made it, so a rendition made before a blur was added is never served again.

**Pages.** The viewer, the share-link viewer and the library emit `srcset` with a width descriptor per size and a
`sizes` attribute for the layout (the guide column is at most 60rem; a crop fills it). Each candidate is the page's
own image endpoint with `?w=` (`/guides/{id}/steps/{stepId}/image?w=800`, `/s/{token}/steps/{stepId}/image?w=800`,
`/guides/{id}/thumbnail?w=800`), which renders the size if needed and redirects to a freshly signed media URL. The
page does not embed signed URLs directly: they expire after 15 to 20 minutes, and lazily loaded images on a page
left open longer would break. The redirect is not cached; the image behind it is, for the life of its URL.

**Rendering ahead.** `RenderStepImagesJob` renders every size of every step (the library thumbnail first) after
generation, after every change to images or layers, and after the re-key job moves a guide's images. The editor
still loads the full original: it draws the layers over exact pixels.

**Clean-up.** Like content files (ADR 0027), a rendition no step shows any more, or made by an older renderer, is
marked by the daily sweep and deleted with its row once still unused a day later.

**Upgrade.** `StepRenditions` is dropped: it is a cache. Renditions are rebuilt by the jobs above or on first view;
the old files under `guides/` are swept once nothing refers to them.

## Consequences

- A phone loads a 400 or 800 px image instead of a full-size lossless screenshot; a 4K screen still gets a sharp
  one.
- AVIF is not produced: SkiaSharp does not encode it and the brief makes it optional.
- The extension side panel and Pages (v1.0) will use the same endpoints when they show step images.
