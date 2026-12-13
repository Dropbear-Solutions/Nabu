# Security policy

Nabu stores screenshots of internal systems, so we take security reports seriously (NFR-13).

## Supported versions

| Version | Supported |
|---|---|
| 0.1.x (latest release) | Yes |
| Older pre-releases | No |

## Reporting a vulnerability

**Please do not open a public issue for security problems.**

Report vulnerabilities privately through GitHub: open the repository's **Security** tab and choose
**Report a vulnerability** (GitHub private vulnerability reporting). Include:

- the affected version or commit,
- steps to reproduce, or a proof of concept,
- the impact you expect (for example: data from another workspace becomes readable).

We aim to acknowledge reports within **3 working days** and to agree a fix and disclosure date with you within
**14 days**. We credit reporters in the release notes unless you ask us not to.

## Scope

In scope: the Nabu server, the browser extension, the Docker images and Compose files in this repository.

Out of scope: vulnerabilities in third-party services (Cloudflare, Microsoft Entra ID), denial of service by
volume, and findings that need an already-compromised administrator account or host.

## Fixing vulnerable dependencies

Every dependency is checked against published advisories on every push, every Monday and before each release
(NFR-12, ADR 0072). When an advisory affects Nabu, we aim to publish a release that fixes it:

| Severity (CVSS) | Fixed release within |
|---|---|
| Critical | 7 days |
| High | 14 days |
| Medium | 30 days, or the next release if sooner |
| Low | The next release |

An advisory that does not affect Nabu is recorded with the reason in `eng/accepted-advisories.json`, with a date by
which it is looked at again, and the release notes say so.

## Design notes for reviewers

- Nabu's record against OWASP ASVS 5.0 level 2, requirement by requirement, is [docs/security/asvs-l2.md](docs/security/asvs-l2.md).

- Workspace isolation: every API endpoint checks workspace membership and guide permission in one authorisation
  handler; another workspace's guides, images and exports return **404**.
- Images are served only through signed, time-limited URLs (`/media/...`, HMAC-SHA256, 15 minutes).
- Password field values are never captured by the extension and are dropped again by the server (PRV-01).
- Secrets are never committed: CI fails when a configuration file contains a secret value.
- No telemetry is sent to the project maintainers (NFR-11).
