# Release checklists

What was checked before each release, how, and what a maintainer still has to do by hand. Automated tests run in CI on
every push (OSS-05).

## v0.5 — Team-ready

The acceptance criteria of the v1 build brief for v0.5, and the tests that show each one. Checked on 8 December 2026 on
the branch of the release pull request, with the whole test suite run locally (CI on GitHub could not start any job:
the account's billing; see "For the maintainer").

| # | Criterion | Evidence |
|---|---|---|
| 1 | **Permissions:** the permission matrix test passes; a Viewer without a grant cannot see a Restricted folder's guides in the library, search, API, media URLs, exports or the extension's side panel | `PermissionMatrixTests` (every role, level and place); `GuideIdorTests` and `FolderIdorTests` (every route, media and export); `LibraryTests` (search); the side panel reads the same guides API (`ExtensionSidePanelTests`) |
| 2 | **Teams:** Edit for a team on a folder lets its members edit in every subfolder; removing a member takes the access away at once | `TeamAccessTests`; `TeamSharingTests` (end to end) |
| 3 | **Guests** see only what is shared with them and get 404 on the library, search and member list | `TeamAccessTests.Guests_see_only_what_is_shared_with_them` |
| 4 | **Auto-redaction:** an email, a phone number, a Luhn-valid card, an IBAN and an API key are blurred in screenshots and masked in step text; with **strict mode**, a network capture proves the unredacted pixels never reached the server | `RedactionPipelineTests` (the server's detectors, OCR and text masking); `ExtensionStrictModeTests`: the test server keeps every request body as it arrives, and every uploaded screenshot is read with Tesseract: none of the values is readable (also in `FirefoxExtensionTests`) |
| 5 | **Originals:** with "keep no original" no role can recover the unredacted image; with "keep original" only Admins can | `RedactionReviewTests` (integration and end to end) |
| 6 | **Audit log:** sign-ins, shares, exports, deletions, permission and settings changes appear; the CSV export works; the app cannot update or delete audit rows | `AuditLogTests` (including `The_app_can_add_and_read_entries_but_never_change_or_remove_them`); `AuditLogPageTests` |
| 7 | **Two-factor:** enrolment, sign-in, recovery codes and the "require 2FA" policy | `TwoFactorTests`; `TwoFactorRequirementTests` |
| 8 | **Other sign-in providers:** a generic OIDC provider (Keycloak in Testcontainers); with local accounts off, password pages and endpoints answer 404 | `OpenIdConnectProviderTests`; `MicrosoftOnlyTests` |
| 9 | **Comments and notifications:** an @mention makes an in-app notification and an email (at once or in the digest, as preferred), through Graph and SMTP | `NotificationTests` (integration and end to end); `NotificationEmailTests`; `EmailDeliveryTests` (Graph and SMTP through the job queue) |
| 10 | **Resilience:** the network cut halfway through an upload, then restored; the recording completes with no duplicate or missing step | `ExtensionRecordingTests.A_recording_survives_the_network_going_away_halfway_through_its_upload`: the test server cuts every step upload after the second; the extension keeps the recording, tries again by itself once the network is back, and the guide has every step once, in order. Also the uploader's and queue's unit tests, and `RecordingApiV11Tests` (steps are idempotent) |
| 11 | **Firefox:** the full recording flow; hotkeys, iframes, Shadow DOM, multi-tab and site deny lists in Chrome, Edge and Firefox | Firefox: `FirefoxExtensionTests` (the full flow, in strict mode). Chromium: `ExtensionRecordingTests` (hotkeys and shortcuts, several tabs) and `ExtensionFramesAndSitesTests` (frames, Shadow DOM, blocked sites). **Not run end to end:** Edge (not on the Linux runner; its package is the Chromium build with Edge's manifest), and frames, Shadow DOM, several tabs, hotkeys and site lists in Firefox, whose code is the same and unit-tested (363 extension tests) |
| 12 | **Storage and backup:** every feature on Azure Blob (Azurite); `storage migrate` with hashes checked; `backup` then `restore` onto a fresh install gives identical content; a workspace export imports into a new workspace intact | `AzureFeatureTests`; `AzureBlobStoreTests` (including `storage migrate`); `BackupTests`; `WorkspaceTransferTests` |
| 13 | **Trash:** restore, and deletion for good after the retention period | `TrashTests` |
| 14 | **Upgrade:** a v0.1 database upgrades with no data loss | `UpgradeFromV01Tests` against a baseline made by the v0.1 code (CI job "Upgrade from v0.1") |

### For the maintainer

- When GitHub Actions run again, check that CI is green on the release commit, including the new workflows: "Install on
  Windows Server with IIS" (DEP-02 is ticked only then) and "Air-gapped install".
- Decide on the two pending questions: DCO or CLA (Q9), and `web-ext` with its CC0-1.0 data packages (ADR 0048).
- On release day, date the notes (`python3 eng/changelog.py --version 0.5.0 --update CHANGELOG.md`), then tag `v0.5.0`
  on the merge commit; the release workflow builds the images and the extension and Windows packages. The `v0.1.0` tag
  was never made: tag 2b11f4c first if the notes should start from it.
- This release also carries the first part of v1.0 (milestone M14: annotations, undo and redo, callouts, merging,
  splitting and steps from other guides), finished and tested.

# v0.1 release checklist

What was checked before v0.1, how, and what a maintainer still has to do by hand. Automated tests run in CI on every
push (OSS-05); the acceptance run below was done by hand against a Docker Compose install.

## Definition of done (section 28.1 of the requirements)

| # | The first release must let one person… | How it was checked |
|---|---|---|
| 1 | Install the server with Docker in under 15 minutes | Acceptance run (below), following [install.md](install.md) |
| 2 | Create an account and a workspace, and invite a colleague | Acceptance run; `SetupTests`, `InvitationTests`, `InvitationEmailTests` |
| 3 | Install the extension, point it at their server and sign in | `ExtensionRecordingTests` (end to end, Chromium) |
| 4 | Record a web process; passwords are never captured | `ExtensionRecordingTests`; extension unit tests for sensitive fields |
| 5 | Get a guide with highlighted screenshots and readable text, without AI | `ExtensionRecordingTests`; generator unit tests |
| 6 | Edit text, reorder or delete steps, crop and blur screenshots | `EditorTests` (end to end); `StepEditingTests` |
| 7 | Find the guide again through search | `ExtensionRecordingTests`, `LibraryTests`; acceptance run |
| 8 | Share it with a colleague or by link, and export it to PDF and Markdown | `SharingTests` and `ExportTests` (end to end and integration); acceptance run |

## Acceptance criteria from the build brief

| # | Criterion | Evidence |
|---|---|---|
| 1 | Compose brings up a working instance with no host-published ports | Acceptance run (Nginx profile); CI checks the rendered Compose files of both profiles for published ports. The Cloudflare profile was not run against a real tunnel (needs a Cloudflare account). |
| 2 | Register, create a workspace, invite a second user who accepts; email through Graph and through SMTP | `InvitationEmailTests` (SMTP to Mailpit, and Graph against a stand-in for Microsoft Graph); acceptance run (SMTP to Mailpit) |
| 3 | Microsoft sign-in: allowed tenants join, others are refused, no takeover of a local account with the same email | `MicrosoftSignInTests` (against a stand-in for Entra ID) |
| 4 | `Identity:Password:RequiredLength` 16 is shown and enforced; 6 stops startup | `PasswordPolicyTests` |
| 5 | The extension loads unpacked, signs in, stores no password | `ExtensionRecordingTests` (Chromium); see the manual checks for Chrome and Edge as released |
| 6 | A recording with a login form gives a guide; the password appears nowhere, exports included | `ExtensionRecordingTests`: database, logs, stored files, network payloads, extension storage, and the PDF, Markdown and guide-file exports |
| 7 | Every kind of edit survives a refresh | `EditorTests` |
| 8 | A word only in one step's text finds the guide | `ExtensionRecordingTests`, `LibraryTests` |
| 9 | Share with a viewer who cannot edit; an "anyone" link opens without sign-in until revoked | `SharingTests` (end to end, three browsers, and integration) |
| 10 | PDF, Markdown zip and guide file download and open; blurred regions are blurred in each | `ExportTests` (end to end, Chromium: files opened and pixels checked) |
| 11 | Another workspace gets 404 for the guide, its images and its exports | `GuideIdorTests`, `RecordingIdorTests` |
| 12 | CI is green | [CI runs](https://github.com/benringrose/Nabu/actions) on the release commit |

## Acceptance run: install, first account, exports

Done on 6 December 2026 with commit `6aee8f7`, following [install.md](install.md) on a fresh clone:

- **Setup:** the Nginx option, with an `nginx:alpine` container holding a TLS certificate, on its own Docker network,
  configured as in the guide. Mailpit for SMTP. Encryption at rest on. Local accounts only.
- **Install time:** building the images takes about 6 minutes on a GitHub-hosted runner (SQL Server about 2.7, web
  about 2.9). `docker compose up -d` was healthy after 22–26 seconds. With the `.env` edits, a fresh install fits
  within 15 minutes when the network is fast enough to download the base images (about 2 GB).
- `docker compose ps`: both services healthy, no published ports.
- Through Nginx: `http://` redirects to `https://`; HSTS and the security headers are sent; `/health/ready` is 200.
  A request the proxy marks as plain HTTP is redirected by Nabu to `PublicBaseUrl`.
- In Chromium, through Nginx: the setup code from `docker compose logs web` created the owner and workspace; an
  invitation arrived in Mailpit; a guide with a screenshot was found by search; it exported to PDF (printed by
  Chromium inside the image), Markdown and the Nabu guide file, each downloaded and opened. No console errors.
- Stored files start with the encryption header, and the Data Protection key ring in the database is encrypted.

The run found one release-blocking bug: the image's non-root user could not start the Playwright driver, so every PDF
export in Docker failed. It is fixed, and CI now runs the driver in the image as that user.

## Requirements audit (M12)

| Requirement | Evidence |
|---|---|
| SEC-10 TLS required, encryption at rest | `PublicBaseUrl` must be `https://` (`OptionsValidationTests`); plain HTTP from the proxy is redirected (`RequireHttpsTests`); blobs and the key ring are encrypted (`EncryptedBlobStoreTests`, `StorageCleanupTests`, ADR 0006 and 0018) |
| SEC-14 headers, CSP, CSRF, encoding | `SecurityHeadersMiddleware`, antiforgery on every form and cookie-authenticated API call (tested per endpoint), sanitised rich text, encoded JSON in pages (`StepEditingTests`). The audit found and fixed markup injection through the editor's embedded JSON. |
| ANL-07 no third-party trackers | The CSP allows only Nabu's own origin |
| NFR-01 under 50 ms per captured event | `RecordingPerformanceTests`: at most 4.7 ms on a page of over 20,000 elements |
| NFR-10 least extension permissions | `activeTab`, `scripting`, `storage`, `identity`, `tabs`; host access optional and asked for when recording starts (ADR 0013) |
| NFR-11 no telemetry | No analytics or update checks; the PDF browser has no network access (ADR 0017) |
| NFR-13 `SECURITY.md` | Present; see the manual checks |
| OSS-05, OSS-06 | CI, Docker publish, extension packages; `eng/changelog.py` and the Release workflow |
| OSS-11 licences | Every dependency in [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md), all compatible with AGPL-3.0; no DevExpress, no QuestPDF |

## Manual checks for the maintainer

These need accounts, decisions or settings that only the maintainer has:

- [ ] **Code of conduct contact** (OSS-03): replace the placeholder address in `CODE_OF_CONDUCT.md` with a
      monitored one.
- [ ] **Private vulnerability reporting** (NFR-13): `SECURITY.md` points to it. GitHub offers it on public
      repositories: turn it on under Settings > Security when the repository is made public.
- [ ] **Public roadmap board** (OSS-04): create a GitHub Projects board that groups issues by feature ID and release,
      as `ROADMAP.md` describes.
- [ ] **Name clearance** (OSS-09): check that "Nabu" is free to use for this kind of software where it will be
      offered (trademark registers such as EUIPO, USPTO and IP Australia).
- [ ] **Microsoft sign-in and Graph email** against a real Entra ID tenant and Exchange Online, following
      [microsoft-setup.md](microsoft-setup.md). The tests use stand-ins for Entra ID and Microsoft Graph.
- [ ] **The extension in Google Chrome and Microsoft Edge as released** (CI uses Playwright's Chromium), and the
      store listings if it will be published there.
- [ ] **Cloudflare Tunnel** with a real tunnel token (the Nginx option was run end to end).
- [ ] **A screen reader pass** (A11Y-01, ADR 0067): sign in, record, edit and read a guide with NVDA on Windows and
      VoiceOver on macOS. axe-core and the keyboard tests run in CI; a person hears what they cannot check.
- [ ] **Tag the release**: follow "Releases" in [CONTRIBUTING.md](../CONTRIBUTING.md) to tag `v0.1.0`; the Release
      and Docker image workflows do the rest.
