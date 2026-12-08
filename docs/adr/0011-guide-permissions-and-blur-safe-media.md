# 11. Guide permissions, the 404 rule and blur-safe media

- Status: Accepted; amended by ADR 0025 (permissions) and ADR 0027 (media URLs name the guide; content-addressed keys)
- Date: 2026-12-06

## Context

Guides hold screenshots of internal systems, sometimes with regions the author blurred because they show personal
or secret data. The brief requires one reusable authorisation check for every guide endpoint, integration tests
proving that nobody can reach another workspace's guides (acceptance criterion 11), annotations stored as layers over
the untouched original (IMG-08), and that "a blurred region must never be recoverable by a viewer" (PRV-02).

## Decision

**One rule, one handler.** `GuidePermissions.Resolve` (Core) is the rule from ADR 0003: no membership of the guide's
workspace means no access whatever shares or ownership say; Owners and Admins manage every guide; the owner manages
their own guide; a share gives View or Edit; the person's role caps the result, so a Viewer never edits (not even a
guide they owned before being demoted). Levels are `None`, `View`, `Edit` and `Manage` (delete and share).
`GuideAccessService` evaluates the rule in one query. Every route with a `{guideId}` uses one of three policies
(`GuideView`, `GuideEdit`, `GuideManage`) served by `GuidePermissionHandler`, which stores the loaded guide for the
endpoint. Services re-check the permission, so a forgotten policy cannot open a hole.

**404, not 403, for guides you cannot see.** A refused guide requirement answers 404 when the caller cannot see the
guide at all, with exactly the body of a guide that does not exist, so guide IDs from other workspaces leak nothing.
A caller who can see the guide but lacks the level (a Viewer trying to edit) gets 403. Deleted guides are 404 for
everyone. The IDOR suite enumerates the application's endpoints and fails if a route with `{guideId}` lacks a guide
policy or a cross-workspace test.

**API callers.** The API accepts the cookie or a bearer token (ADR 0010). Cookie calls that change something must
send the antiforgery token in the `RequestVerificationToken` header (the layout puts it in a meta tag); bearer calls
carry no ambient credentials and skip it. Bearer clients pick a workspace with the `X-Nabu-Workspace` header; a
workspace they are not a member of means none (403).

**Media audiences.** A signed media URL for guide content also names its audience, `u{userId}` or `l{shareLinkId}`,
and the audience is part of the HMAC. On every request the media endpoint checks, besides the signature and expiry:
the blob is a current image of the guide named in its key (`guides/{guideId}/…`); for a user audience, the request
comes from that signed-in person and they still have the required permission; for a link audience, the link is
active, belongs to that guide and, for a workspace link, the requester is a member. So a leaked URL is useless to
anyone else, and removing a share, a member or a link, or deleting the guide, stops its images at once rather than
after 15 minutes. Guide content without an audience, and folders other than logos and avatars, are never served.
Every refusal is 404. User-audience URLs need the browser session; bearer clients (the extension) do not load guide
images in v0.1.

**Originals only for editors.** People with Edit receive the original screenshot and the layers (`StepView`: highlight,
crop, blur rectangles, versioned JSON). Everyone else, including share links, receives a flattened rendition with the
layers baked in, and never learns where the blurred regions are. Originals are lossless WebP, copied pixel for pixel
at 1:1 so that text stays sharp.

**Renditions.** Flattened images and thumbnails are cached in `StepRenditions`, keyed by a SHA-256 of the renderer
version, kind, step, original image key and view JSON. A rendition whose hash no longer matches its step is stale and
is never served, so a newly blurred region cannot leak through an image rendered before the blur. Renditions are
rendered on demand (and, from milestone 6, ahead of time by a job); lists never render. They live in their own table
so that background rendering never changes a step's row version under someone editing it.

**Destroying blurred regions.** A Gaussian blur or plain pixelation of text can sometimes be reversed by matching
rendered candidates against the result. Each blur region is reduced to block averages (blocks of at least 12
pixels), the averages are quantised to 16 levels and jittered with random noise, then smoothed. No original pixel
survives and two renders differ, so there is nothing stable to match.

**Rich text.** Instruction and description HTML is sanitised on the server with HtmlSanitizer (MIT) and an
allow-list: paragraphs, line breaks, bold, italic, underline, strike-through, lists, inline code, code blocks,
quotes and links (http, https and mailto, opened with `rel="noopener noreferrer nofollow"`). Script-like elements are
removed with their content; other unknown elements are unwrapped. A plain-text copy is stored next to the HTML for
search (LIB-02) and Markdown export.

**Tables.** `Guides`, `Steps`, `StepRenditions`, `GuideShares`, `ShareLinks` (token hash for look-up plus the token
encrypted with Data Protection so the link can be copied again), `Recordings`, `RecordingEvents` (raw uploads kept
until generation, idempotent by sequence number) and `ExportFiles`. Guides are soft-deleted. `Guide` and `Step` each
have a row version for optimistic concurrency (EDT-05). The brief's `Step.ThumbnailBlobKey` became a rendition.

## Consequences

Every guide image request costs one or two indexed queries; the browser caches images for the URL's lifetime.
Orphaned blobs (deleted steps, superseded renditions after a crash) are cleaned up by a maintenance task in a later
milestone. Full-Text Search indexes on the plain-text columns arrive with search in milestone 8.
