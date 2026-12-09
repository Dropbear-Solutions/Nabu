# Nabu

**Record a process in your browser and get a step-by-step guide with annotated screenshots** — then edit it,
share it and export it. Nabu is an open-source, self-hostable alternative to Scribe, named after the Mesopotamian
god of scribes.

> Status: **v0.1 in development.** See the [feature status](#feature-status) below.

![A guide in Nabu: numbered steps, each with its screenshot and the clicked element highlighted](docs/images/viewer.png)

## Why Nabu

- **Self-hosted.** Your screenshots of internal systems stay on your server. No telemetry is sent to the project.
- **No AI required.** Readable step text comes from templates ("Click **Save** button").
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

Nabu runs as two containers (web server and SQL Server) that publish **no host ports**. People reach it through a
Cloudflare Tunnel or your existing Nginx proxy, which handles TLS. You need a Linux server with Docker, a domain name
and an SMTP server.

```bash
git clone https://github.com/benringrose/Nabu.git
```

```bash
cd Nabu/deploy && cp .env.example .env
```

Fill in `.env` (your address, the SQL Server password, email, and Cloudflare or Nginx), then:

```bash
docker compose up -d --build
```

```bash
docker compose logs web | grep -i "setup code"
```

Open the address in that log line and create the first account. **[The installation guide](docs/install.md)** walks
through every step for both proxy options in about 15 minutes, then the browser extension and Microsoft sign-in.

## Feature status

| Area | IDs | Status |
|---|---|---|
| Docker install, internal networking, Cloudflare / Nginx profiles, health checks | DEP-01, DEP-05–08, DEP-15–18 | Done |
| Accounts, workspaces, invitations, Microsoft sign-in, email | SEC-01, SEC-02, SEC-16, SEC-17, USR-01–04, ADM-02, ADM-10 | Done |
| Guide permissions, guide API, signed blur-safe images | SEC-15 | Done |
| Browser extension (Chrome, Edge) | CAP-01–08, CAP-10, CAP-17, CAP-18, CAP-25, SEC-09, PRV-01 | Done |
| Guide generation (templates, noise rules, titles, background thumbnails) | GEN-01–04, GEN-07 | Done |
| Editor and image editor | EDT-01–05, IMG-01–03, IMG-08, PRV-02, NFR-02 | Done |
| Library and full-text search | LIB-01, LIB-02 | Done |
| Read-only viewer | SHR-03 | Done |
| Sharing with people and links | SHR-01, SHR-02 | Done |
| Export (PDF, Word, web page, Markdown, Nabu guide file) with live progress, branded with the workspace's logo, colour and footer | EXP-01–04, EXP-09, BRD-02 | Done |
| Analytics counted on the server: views, unique viewers, most and least read, anonymous by default | ANL-01–03, ANL-06, ANL-07 | Done |
| Public API with tokens and keys, its reference on your server, a versioning policy; signed webhooks | EXT-01–03, INT-08, SEC-08 | Done |
| The workspace's logo and colour in the app and on shared guides (made readable), "Made with Nabu" as a setting | BRD-01, BRD-04, IMG-07 | Done |
| Step text and guide titles in the language of the person who recorded (English for now) | L10N-03 (templates) | Done |
| Accessibility: WCAG 2.2 AA checked by axe-core on every page in light and dark mode, the editor and viewer by keyboard alone, alt text from step text, reduced motion | A11Y-01–04, A11Y-06 | Done |
| Windows desktop recorder: hooks, UI Automation, per-monitor screenshots, excluded apps, redaction on the computer, offline queue, MSIX, Group Policy and Intune | DSK-01–07, DSK-10, DSK-11, DSK-14, CAP-13 | Built; UI tests to be confirmed on Windows |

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

- [Installing Nabu (Cloudflare Tunnel or Nginx)](docs/install.md)
- [Feature requirements and roadmap](docs/Feature-Requirements.md)
- [Setting up Microsoft sign-in and email](docs/microsoft-setup.md)
- [The browser extension: installing, signing in, recording, privacy](docs/extension.md)
- [The Windows desktop recorder: recording, privacy, deployment and policy](docs/desktop-recorder.md)
- [Redaction: what is hidden in guides, original screenshots and custom rules](docs/redaction.md)
- [The Nabu guide file format (export)](docs/guide-format.md)
- [Analytics: what is recorded when someone reads a guide](docs/analytics.md)
- [Nabu's API: tokens, scopes, versions, deprecations and webhooks](docs/api.md)
- [Architecture decision records](docs/adr)
- [v0.1 release checklist: what was tested and what is left to do by hand](docs/release-checklist.md)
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
