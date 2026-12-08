# 55. Annotations: layers drawn the same way in the editor and on the server

- Status: Accepted
- Date: 2026-12-07
- Requirement: IMG-04, IMG-05, IMG-06, IMG-07 (in part), A11Y-04; keeps IMG-08
- Builds on: ADR 0015 (image layers and the image editor), ADR 0028 (renditions stored by what they show),
  ADR 0043 (the editor's image has blurs and redactions in it); maintainer decision Q3 (one layer format, with
  golden-image tests) and Q10 (one font under the OFL)

## Context

Editors need to point at things on a screenshot: arrows, boxes, ellipses, lines and freehand marks (IMG-04), text
labels and numbered badges (IMG-05), and a spotlight that dims everything but one area (IMG-06), in colours that
suit the screenshot (IMG-07) and in high-contrast versions that stand out on any background (A11Y-04). The original
screenshot must stay untouched (IMG-08): annotations are layers, like the highlight, crop and blurs of ADR 0015.

Two programs draw them. The editor draws on a canvas in the browser, live, while the person drags. The server bakes
them into the image readers get, the exports and the thumbnails. If the two drew differently, an editor would place
a label that readers then see somewhere else, or cut off. Fonts are the usual culprit: a label set in whatever sans
serif the browser has, then in another font on the server, has another width.

## Decision

- **A layer of the step's view.** `StepView` version 2 adds `annotations`: a list of at most 100, each with a stable
  `id`, a `kind` (Arrow, Rectangle, Ellipse, Line, Freehand, Text, Badge, Spotlight), its geometry in the pixels of
  the original (`box` or `points`), `text` (labels), `number` (badges), `color` (`#RRGGBB`), `size` (Small, Medium,
  Large) and `highContrast`. Version 1 views read as having none, so nothing is migrated.
- **The server checks and cleans every annotation** (`Annotation.Normalize`): geometry clamped to the screenshot,
  only the fields of its kind kept, label text without control characters, at most five lines and 200 characters, a
  colour that is not `#RRGGBB` replaced with the default, badges numbered 1 to 999. An annotation with nothing left
  to draw (a line of one point, an empty label) is dropped. Raw text over twice the limit is refused outright.
- **How they look is decided once**, in `AnnotationStyle` (Nabu.Core): every length is a multiple of a unit that
  grows with the screenshot (the shorter side / 300, at least 3 pixels), so a mark looks the same on a small and a
  4K screenshot; then stroke widths, font and badge sizes per size, the arrow head, label padding and corners, the
  spotlight's dimming, the halo of high contrast, the palette. The editor gets these numbers with the guide
  (`annotationStyle`), so they are never copied into JavaScript.
- **Two painters with the same drawing.** `AnnotationPainter` (SkiaSharp) on the server and `annotations.js` (the
  canvas 2D API) in the browser draw each kind with the same shapes, in the same order: blurs, then the spotlights'
  dimming and outlines, then the other annotations in order, then the highlight. Chromium's canvas is Skia too, so the
  results are nearly the same pixels; an end-to-end test compares the editor's drawing with the image the server
  gives readers, pixel by pixel (fewer than 0.2 % of pixels may differ by more than 32 in a channel: the
  anti-aliasing of edges and glyphs), and a golden-image unit test holds the server's drawing of every kind.
- **One font, shipped with Nabu**: Inter Bold 4.1 (SIL Open Font License 1.1), as WOFF2 for the browser and embedded
  as TTF in the server's renderer. The editor waits for it before it measures a label. Nothing is fetched from a
  font service (DEP-12).
- **Annotations stay editable.** The editor's image has the blurs and redactions in it (ADR 0043) but no annotations:
  it draws them itself, as objects to select, move, resize and point (the ends of arrows and lines have their own
  handles). The step cards of the editor draw them over the screenshot with the same painter. Readers, exports and
  thumbnails get them baked in.
- **Colour presets (IMG-07, A11Y-04).** Seven colours (orange, red, blue, green, purple, near-black, white) and two
  high-contrast presets (yellow, black) that turn on a halo: a contrasting outline around strokes, labels and
  badges. Text on a label or badge is white or near-black, whichever contrasts more with its colour (the WCAG
  contrast ratio). Presets that follow the workspace's branding come with the branding settings (M21), which will
  put the brand's colours first.

## Consequences

- A change to how an annotation looks is a change to `AnnotationStyle`, both painters and the golden image, made
  together; the end-to-end comparison fails if the painters drift apart.
- The renderer's version did not change: views without annotations render exactly as before, and renditions are
  stored by what they show (ADR 0028), so a view with annotations gets new renditions anyway.
- The workspace file and the guide API carry annotations as part of the view; the importer cleans them like any
  other view (ADR 0051).
- Inter adds about 115 KB to the editor page, loaded only when the image editor or an annotated card needs it, and
  420 KB to the server.

## Alternatives considered

- **SVG overlays in the browser and a separate SVG rasteriser on the server.** Two rendering engines with their own
  text layout; the very drift this decision avoids.
- **Rendering the annotated image on the server on every change, and showing that in the editor.** Exact, but a
  round trip per drag, and annotations could no longer be selected and moved.
- **Fabric.js's own shapes and text.** Its text layout and arrow shapes would have to be reimplemented on the server
  anyway; Fabric now only selects and moves boxes, and the shared painter draws inside them.
- **A system font.** Differs between servers, containers and browsers; labels would not fit where they were placed.
