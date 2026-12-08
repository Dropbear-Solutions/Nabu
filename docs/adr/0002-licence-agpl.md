# 2. Licence: AGPL-3.0

- Status: Accepted
- Date: 2026-12-06
- Requirement: OSS-01, OSS-11

## Context

The repository started with GPL-3.0. Nabu is a server application; GPL-3.0's obligations are triggered by
distribution, so a company could run a modified Nabu as a closed SaaS without sharing its changes. OSS-01 lists
AGPL-3.0 for exactly that reason.

## Decision

Nabu is licensed under the **GNU Affero General Public License v3.0 only** (`AGPL-3.0-only`).

To meet section 13 (remote network interaction), every page footer links to the source code. The link comes from
`Site:SourceCodeUrl`, which forks that modify the code must point at their own source.

## Consequences

- Every dependency must have an AGPL-compatible licence (MIT, BSD, Apache-2.0, ...). Dependencies and their
  licences are listed in `THIRD-PARTY-NOTICES.md`.
- QuestPDF is not used for the MVP (its licence terms need review); PDF export uses Playwright (Apache-2.0).
- SixLabors.ImageSharp is not used (its Split License is conditional); image processing uses SkiaSharp (MIT).
- The desktop recorder (v1) depends on DevExpress, a commercial library. It must live in its own solution and
  repository decision (OSS-13) and needs a licence review before any code is written.
