<h1>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/images/logo/nabu-logo-on-dark.svg">
    <img src="docs/images/logo/nabu-logo.svg" alt="Nabu" width="320">
  </picture>
</h1>

**Record a process in your browser and get a step-by-step guide with annotated screenshots** — then edit it,
share it and export it. Nabu is an open-source, self-hostable alternative to Scribe, named after the Mesopotamian
god of scribes.

> Status: **v1.0 in development.** The v0.5 (team-ready) and v1.0 (parity) features are built and tested; the
> [release checklist](docs/release-checklist.md) lists what is left to check by hand before the release. See the
> [feature status](#feature-status) below.

![A guide in Nabu: numbered steps, each with its screenshot and the clicked element highlighted](docs/images/viewer.png)

## Why Nabu

- **Self-hosted.** Your screenshots of internal systems stay on your server. No telemetry is sent to the project.
- **No AI required.** Readable step text comes from templates ("Click **Save** button"). AI suggestions are optional,
  off by default, and can run on your own server with Ollama; with AI off, Nabu makes no AI calls at all.
- **Private by design.** Password fields are never captured; blurred regions cannot be recovered by viewers.
- **Open format.** Export to PDF, Word, a web page, Markdown or a documented JSON + images format.

## Screenshots

| | |
|---|---|
| ![The image editor: a blur box over an employee number, and the highlighted field the step is about](docs/images/editor.png) | ![Search finds a guide by any word in its title, description or steps](docs/images/search.png) |
| **Edit, crop and blur** screenshots. Readers never see what is under a blur. | **Find any guide** by a word in its title, description or steps. |
| ![The Export menu: PDF, Word, web page, Markdown or the open Nabu guide file](docs/images/export.png) | |
| **Export** to PDF, Word, a web page, Markdown or the open [Nabu guide file](docs/guide-format.md). | |

The screenshots are taken from a real recording by `tests/Nabu.E2ETests/DocumentationScreenshots.cs`.

## Quick start

Nabu runs with Docker on a Linux server, keeps its data in **your own SQL Server** (2019 or later, or Azure SQL
Database), and is reached through a **Cloudflare Tunnel**, which brings HTTPS with no open ports and no certificates
to manage. You need a Linux server with Docker, a SQL Server administrator's connection string, a domain on Cloudflare
and an SMTP server.

```bash
git clone https://github.com/Dropbear-Solutions/Nabu.git
```

```bash
Nabu/deploy/setup.sh
```

`setup.sh` asks for your address, the SQL Server connection string, the Cloudflare Tunnel's token and your mail
server, writes `deploy/.env`, builds and starts Nabu, and shows the setup code for the first account. Open your address
and create the first account. **[The installation guide](docs/install.md)** walks through every step, including the
Cloudflare Tunnel, in about 15 minutes, then the browser extension and Microsoft sign-in.

## Feature status

The IDs are those in [the feature requirements](docs/Feature-Requirements.md), where each one is ticked when done.

| Area | IDs | Status |
|---|---|---|
| Docker install from the repository with your own SQL Server and a Cloudflare Tunnel, no published ports, health checks, OpenTelemetry (off by default) | DEP-01, DEP-03, DEP-05–08, DEP-10, DEP-15, DEP-16, DEP-18 | Done |
| Azure Blob storage; backup and restore with checksums; tested upgrades from v0.1 and v0.5 | DEP-06, DEP-09, DEP-13 | Done |
| Accounts, workspaces and a workspace switcher, invitations, guests, teams, deactivation | USR-01–08, USR-11, ADM-02, ADM-10 | Done |
| Sign-in: Microsoft (secret or certificate), other OpenID Connect providers, two-factor codes, Microsoft-only mode, sessions you can see and revoke, rate limits | SEC-01–04, SEC-10–12, SEC-14, SEC-16–19, ADM-11 | Done |
| Honey traps (off until switched on): decoy addresses, a hidden link and form field, planted accounts, API tokens and guides block the account or IP address of whoever touches them, here and in Cloudflare Zero Trust, with an email alert | SEC-20 | Done |
| Permissions on folders, guides and pages; personal access tokens and API keys; signed blur-safe images | SEC-08, SEC-15 | Done |
| Library: folders, tags, filters, sorting, favourites, trash, bulk actions, status | LIB-01–10 | Done |
| Browser extension (Chrome, Edge, Firefox): offline and resumable, tabs, frames, shadow DOM, hotkeys, site lists, side panel, managed settings | CAP-01–19, CAP-25, CAP-26, GUI-01, GUI-02, ADM-08, SEC-09, NFR-06, NFR-07 | Done |
| Guide generation (templates, sections, auto zoom, noise rules, titles, thumbnails) | GEN-01–07 | Done |
| Redaction: on-server OCR detectors, strict mode in the extension, custom rules, originals kept apart or not at all, review | PRV-01–07, PRV-10 | Done |
| Editor and image editor: undo and redo, callouts, sections, merge and split, re-capture, steps from other guides, shortcuts, shapes, badges and spotlight | EDT-01–11, EDT-13, IMG-01–08, NFR-02 | Done |
| Versions and approvals for guides and pages | EDT-12, COL-04 | Done |
| Pages: blocks, live embedded guides (or pinned to a version), table of contents, templates | PAG-01–05 | Done |
| Comments, @mentions, notifications (in the app and by email), transfer of ownership | COL-01–03, COL-05, COL-06 | Done |
| Administration: dashboard, sharing policies, an append-only audit log, data export and erasure for a person, whole-workspace export and import | ADM-01, ADM-03, ADM-04, ADM-09, EXP-08 | Done |
| Sharing: people, links with passwords and expiry, embeds, viewer modes, print view, revoke all | SHR-01–07, SHR-10, SHR-11 | Done |
| Export (PDF, Word, web page, Markdown, Nabu guide file) with live progress, branded with the workspace's logo, colour and footer | EXP-01–04, EXP-09, BRD-02, NFR-05 | Done |
| Import from Scribe: a guide exported with Export to PDF or Export to Microsoft Word becomes a draft with its steps and screenshots | EXP-10 | PDF and Word done; HTML and Markdown to come |
| Analytics counted on the server: views, unique viewers, most and least read; Identified, Anonymous or Off | ANL-01–03, ANL-06, ANL-07 | Done |
| Public API for guides, pages, folders, tags, comments, users, teams, shares and exports; a versioning policy; signed webhooks with SSRF protection | EXT-01–03, INT-08 | Done |
| AI, optional and off by default (OpenAI-compatible including Ollama, Azure OpenAI, Anthropic): step text, titles and descriptions, unknown controls, a draft page from guides; sees redacted data only | AI-01–08 | Done |
| The workspace's logo and colour (made readable), light, dark and system themes, "Made with Nabu" as a setting | BRD-01, BRD-04, BRD-06, IMG-07 | Done |
| Languages: translatable text, step text in the recording person's language, dates in each person's time zone | L10N-01, L10N-03, L10N-06 | English only so far; translations welcome ([how](docs/translating.md)) |
| Accessibility: WCAG 2.2 AA checked by axe-core on every page in light and dark mode, the editor and viewer by keyboard alone, alt text from step text, reduced motion | A11Y-01–04, A11Y-06 | Done |
| Windows desktop recorder: hooks, UI Automation, per-monitor screenshots, excluded apps, redaction on the computer, offline queue, MSIX, Group Policy and Intune | DSK-01–07, DSK-10, DSK-11, DSK-14, CAP-13 | Built; UI tests to be confirmed on Windows |
| Search over 100,000 guides in under 500 ms (95th percentile); OWASP ASVS Level 2 review; Dependabot, vulnerability scan and SBOM | NFR-03, NFR-09, NFR-12 | Done |

## The Windows desktop recorder

`desktop/` holds the recorder for Windows desktop apps ([docs/desktop-recorder.md](docs/desktop-recorder.md)). It is
its own solution, `desktop/Nabu.Recorder.sln`, with its own build settings and package versions (OSS-13, ADR 0068):
`Nabu.sln` does not reference it, and nothing of it reaches the server or the Docker image.

Its windows use **DevExpress WPF** (DSK-14), a commercial component that is not open source. Only
`Nabu.Recorder.App` uses it; the core, the Windows layer, the test app and every test build without it
(`desktop/Nabu.Recorder.Oss.slnf`, also on Linux). Building the app needs a DevExpress licence key: the project's CI
takes it from a repository secret and never stores it, and contributors without a licence work on everything else.
The released recorder is distributed as a compiled program that includes DevExpress under the maintainer's licence.

## Documentation

- [Installing Nabu (your SQL Server and a Cloudflare Tunnel)](docs/install.md)
- [Feature requirements and roadmap](docs/Feature-Requirements.md)
- [Setting up Microsoft sign-in and email](docs/microsoft-setup.md)
- [The browser extension: installing, signing in, recording, privacy](docs/extension.md)
- [The Windows desktop recorder: recording, privacy, deployment and policy](docs/desktop-recorder.md)
- [Redaction: what is hidden in guides, original screenshots and custom rules](docs/redaction.md)
- [The Nabu guide file format (export)](docs/guide-format.md)
- [Importing guides from Scribe (PDF and Word exports)](docs/import-scribe.md)
- [Analytics: what is recorded when someone reads a guide](docs/analytics.md)
- [Nabu's API: tokens, scopes, versions, deprecations and webhooks](docs/api.md) · [versioning policy](docs/api-versioning.md)
- [AI: providers, what is sent, admin controls](docs/ai.md)
- [Sign-in: Microsoft, other OpenID Connect providers, two-factor codes](docs/sign-in.md)
- [Honey traps: blocking attackers here and at Cloudflare, with alerts](docs/honey-traps.md)
- [Storage (local disk or Azure Blob)](docs/storage.md) · [Backup and restore](docs/backup.md) · [Workspace export and import](docs/workspace-export.md)
- [Observability (OpenTelemetry)](docs/observability.md)
- [Publishing the extension to the stores (maintainers)](docs/extension-stores.md)
- [Security: OWASP ASVS Level 2 review](docs/security/asvs-l2.md)
- [Translating Nabu](docs/translating.md)
- [Architecture decision records](docs/adr)
- [Release checklist: what was tested and what is left to do by hand](docs/release-checklist.md)
- [Upgrading Nabu](docs/upgrading.md)
- [v1 gap report and plan](docs/v1-gap-report.md)
- [Repository secrets for CI (maintainers)](docs/ci-secrets.md)
- [Contributing](CONTRIBUTING.md) · [Security policy](SECURITY.md) · [Code of conduct](CODE_OF_CONDUCT.md)

## Community

- **Bugs and ideas:** [GitHub Issues](https://github.com/benringrose/Nabu/issues), with the bug report or feature
  request form.
- **Security problems:** report them privately, as [SECURITY.md](SECURITY.md) explains, never in a public issue.
- **Contributing code or translations:** [CONTRIBUTING.md](CONTRIBUTING.md) and
  [docs/translating.md](docs/translating.md).
- **Discussion and chat:** a forum and a chat channel (Discord or Matrix) are being set up; their links will be here
  when they open.

## Licence

[AGPL-3.0-only](LICENSE). If you run a modified version for others over a network, you must offer them its
source code. Third-party components are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
