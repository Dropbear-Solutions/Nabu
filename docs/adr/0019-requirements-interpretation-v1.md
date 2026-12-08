# 19. How the v1 brief maps onto the requirement IDs

- Status: Accepted
- Date: 2026-12-07
- Requirement: all `v1` items; SEC-18, SEC-19, ADM-11 (new)

## Context

The v1 brief takes Nabu from the v0.1 MVP to a credible Scribe replacement in two releases, v0.5 (team-ready) and
v1.0 (parity). Like the v0.1 brief (ADR 0003), it uses IDs the requirements document did not define, asks to finish
some `MVP` items, and leaves some product decisions open. The gap report (`docs/v1-gap-report.md`) lists every item,
the MVP code it touches, the designs that change and the conflicts found. The maintainer answered its questions on
2026-12-07.

## Decision

The requirements document goes to version 0.4:

- **New IDs, all `v1`:** SEC-18 (Microsoft-only sign-in: local-account pages and endpoints answer 404 when local
  accounts are off), SEC-19 (certificate credential for the Entra app registration) and ADM-11 (warning before the
  Entra client secret expires).
- **Finished, not rebuilt:** GEN-07, IMG-08, SEC-11, NFR-08, DEP-06 and CAP-17 were partly delivered in v0.1. The gap
  report lists what each still needs.
- **CAP-10 and CAP-26:** the brief's "CAP-10" bullet for keyboard shortcuts is CAP-26 (split in requirements 0.3).
- **ADM-08** belongs to v0.5 as the brief says; section 30 of the requirements listed it under v1.x and is corrected.
- **Deferred by the maintainer** (2026-12-07): a second interface language (L10N-01 ships the plumbing and English
  only; a test-only pseudo-locale proves that every string is translatable), the documentation site (OSS-07), and the
  MSI installer (DSK-10 ships MSIX only; DSK-11 settings come from the policy registry key). The acceptance criteria
  that depend on them are adjusted in the gap report.
- **`v2` and `Idea` items** are not built. Where one clearly needs a seam (an interface, a nullable column, an enum
  value), only the seam is added.

The maintainer's decisions on the open questions:

| Topic | Decision | Recorded in |
|---|---|---|
| Role defaults | Owners and Admins Manage everywhere, Restricted folders included; Editors View plus create, Edit through grants; Viewers View; Guests nothing; Viewers and Guests reach at most Comment; existing guides move to their owner's personal space | ADR on the permission model (M2) |
| Originals (PRV-07) | Kept, visible to Admins only, by default; "keep no original" stays a workspace option; editors work on the redacted image | ADR on the originals policy (M9) |
| Annotation rendering | One layer format, a JavaScript renderer and a Skia renderer, kept identical by shared golden-image tests; Chromium stays optional | ADR on annotations (M14) |
| Audit log | Its own database, which the running app can append to and read but not change | ADR on the audit log (M1) |
| Upgrade baseline | Commit `2b11f4c` is v0.1 | ADR 0021 |
| Libraries outside the brief's table | Approved: an OpenAPI UI, System.CommandLine, Markdig or an own parser, Testcontainers Keycloak and Azurite modules, `web-ext`, one OFL font | `THIRD-PARTY-NOTICES.md` as each is added |
| CI secrets | The maintainer provides them; instructions in `docs/ci-secrets.md` | |
| OCR fallback | The `tesseract` command-line program if the .NET wrapper does not load on Linux | ADR on redaction (M9) |

Conflicts between requirements (C1 to C18 in the gap report) are resolved as the gap report proposes. The ones that
change behaviour people already rely on:

- **"Powered by Nabu" (BRD-04)** can be hidden, but the source-code link that satisfies AGPL section 13 (ADR 0002)
  always stays.
- **Guests** can receive grants on items or folders, but only ever see what those grants reach, through a "Shared with
  me" list; never the folder tree, search beyond it, or the member list.
- **Generic OIDC providers (SEC-04)** accept an invitation by email only when the provider says the address is
  verified (`email_verified`).

## Consequences

- Feature checkboxes are ticked against requirements version 0.4.
- The v1.0 acceptance criteria for the second language and the silent MSI install cannot be met as written; the gap
  report records what replaces them.
- Each later milestone writes the ADRs the gap report lists for it.
