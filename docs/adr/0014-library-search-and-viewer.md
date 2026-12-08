# 14. Library search, the viewer and image addresses for pages

- Status: Accepted; amended by ADR 0028 (`srcset` over sized renditions)
- Date: 2026-12-06
- Requirement: LIB-01, LIB-02, SHR-03, PRV-02, SEC-15

## Context

The library lists the guides a person can see and searches their titles, descriptions and step text with SQL
Server Full-Text Search (LIB-02, ADR 0004). The viewer (SHR-03) must be read-only, responsive and quick, with
lazily loaded screenshots that show the highlight, and must never give a reader the original screenshot (PRV-02).
Guide images are served only through signed `/media` URLs that expire after 15 minutes (ADR 0009, ADR 0011).

## Decision

**One rule for what is listed.** The library page and `GET /api/v1/guides` use one service, `GuideLibrary`, on top
of `GuideAccessService.Visible`, the same rule as every other guide route. Search narrows that set; it never widens
it, so a search cannot find a guide in another workspace or one the person has no share of.

**What a search means.** The text is reduced to words of letters and digits (at most 8, from the first 200
characters); everything else, including quotes, `*`, `NEAR`, brackets and `LIKE` wildcards, is a separator or an
ordinary word, so input can never change the query (`SearchTerms`). A guide matches when every word is the start
of a word in its title, its description or the text of one of its steps (prefix terms such as `"passw*"`), so the
list narrows while someone types. Results are ordered by last update, newest or oldest first (LIB-06 adds more
orders in v1), 24 to a page.

**Full-text indexes outside the migrations.** SQL Server refuses full-text DDL inside a transaction, and Full-Text
Search may be installed on an existing server later. After migrations (at start-up and with `--migrate-only`) Nabu
creates the catalogue `NabuSearch` and indexes on `Guides(Title, DescriptionText)` and `Steps(InstructionText)`
if the feature is installed and they are missing: neutral word breaker (guides are written in many languages) and
no stop list (every word is searchable). Without Full-Text Search, or with `Database:FullTextSearch=false`, the
same rule is applied with `LIKE` and a warning is logged; it is slower on large libraries and also matches the
middle of words. A full-text error that means "no index here" switches to `LIKE` for five minutes rather than
failing the page. The index fills in the background, so a new guide is found a few seconds after it is saved.

**Image addresses for pages.** A page cannot hold signed `/media` URLs for images that load lazily: a reader who
scrolls after 15 minutes would get broken images. Pages use `/guides/{guideId}/steps/{stepId}/image` and
`/guides/{guideId}/thumbnail` instead. Each request is checked by the guide policy (404 for a guide the person
cannot see), renders the flattened image or thumbnail if it is missing or stale, and redirects (not cached) to a
freshly signed `/media` URL for that person. The redirect always leads to the flattened image, even for editors:
the viewer shows what readers see. Only the sign-in cookie opens these addresses; bearer tokens work under `/api`
only. The IDOR suite covers them like every other route with a `{guideId}`.

**The viewer.** `/guides/{guideId}` renders the guide from a page-independent model (`GuideContent`), so the
share-link viewer (SHR-02, milestone 10) can reuse it with its own image addresses. Images carry `width` and
`height` (the crop's size when cropped) so the page does not jump while they load. Description and instructions
are stored sanitised (SEC-14) and written as HTML; the page runs under the strict CSP with no inline script or
style.

## Consequences

- Searching right after a guide is created can miss it for a few seconds; tests wait for the index.
- Full-text search matches the start of words only (`invoice` finds "invoices", `voice` does not).
- Every lazily loaded image costs one extra small request (the redirect); the image itself is cached by the
  browser as before.

## Amendment (M23)

NFR-03 (ADR 0070): the full-text index now covers one column, `Guides.SearchText`, which holds every word of a
guide (title, description, steps not in the trash) and is kept up to date by triggers; search asks it once per word.
The simple matching without Full-Text Search is unchanged.
