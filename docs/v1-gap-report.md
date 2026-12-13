# v1 gap report

- Status: **v0.5 and v1.0 built** (2026-12-09). What each acceptance criterion rests on, and what is left to check by
  hand, is in [the release checklist](release-checklist.md); progress by milestone is in section 9. Written as a plan
  on 2026-12-06; sections 2 to 6 describe the starting point and are kept as they were.
- Date: 2026-12-06, updated 2026-12-09
- Baseline: commit `2b11f4c` ("Nabu v0.1 MVP (#1)") on `main`. It is not tagged; see question Q5.
- Scope: every item tagged `v1` in [Feature-Requirements.md](Feature-Requirements.md), plus three IDs the v1 brief adds
  (SEC-18, SEC-19 and ADM-11) and the `MVP` items the brief asks to finish (GEN-07, IMG-08, SEC-11, CAP-17).

This report has four parts:

1. Where each `v1` item stands, grouped by the brief's work packages (WP-1 to WP-19), with the MVP code it touches.
2. The MVP designs that have to change, and how existing data moves across.
3. Conflicts and gaps found in the requirements, with a proposed answer or a question.
4. The proposed milestone order, the ADRs expected, and the risks.

Statuses: **Done** (meets the requirement now), **Partly** (some of it is in the MVP; the gap is listed), **Not
started**. A "seam" is something the MVP left on purpose for the item (a column, an interface, a comment).

---

## 1. Summary

| | Count |
|---|---|
| `v1` items in requirements version 0.3 | 132 |
| New IDs from the brief (SEC-18, SEC-19, ADM-11) | 3 |
| **Total in scope** | **135** |
| Done in the MVP | 2 (NFR-08, NFR-16; both still get small additions) |
| Partly done in the MVP | 28 |
| Not started | 105 |

What the MVP gives v1 to build on:

- **One permission rule, one handler.** Every guide route, page, image and export goes through `GuidePermissions` and
  `GuideAccessService` (ADR 0011). The IDOR suite fails when a new `{guideId}` route has no policy. This is the base of
  the new `IPermissionService`.
- **A durable job queue** with leases, retries and encrypted payloads (NFR-08). New background work (OCR, renditions,
  bulk actions, webhooks, digests, AI) runs on it.
- **Image layers** (IMG-08) for highlight, crop and blur, rendered server-side into flattened images (PRV-02).
- **Signed media URLs bound to an audience** (SEC-15), re-checked on every request.
- **SignalR** (export progress only), the **open guide format** (EXP-09), **OpenIddict** bearer tokens for the extension
  and API, and a clean `/api/v1` surface.
- About 380 tests (unit, integration on Testcontainers SQL Server, Playwright end to end with the extension loaded).

The largest gaps: folders, grants and teams (and with them the switch from "private unless shared" to inherited
permissions), content-addressed images, localisation (no resource files exist), redaction, the outbox, the extension's
v1 features, and everything in the v1.0 release (Pages, versions, AI, analytics, webhooks and the desktop recorder).

---

## 2. Status by work package

### WP-1 Foundations

| Item | Status | What exists | MVP code it touches |
|---|---|---|---|
| Permission service (enables USR-06, USR-07, LIB-09, SHR-*) | Partly | Guide-only rule (`GuidePermissions.Resolve`), one query per check, policies `GuideView/Edit/Manage`, 404-not-403 rule, media audience re-check, IDOR suite. No folders, teams, grants, pages or comments; library filtering is a separate `Visible()` query that must agree with `Resolve` by hand. | `Core/Guides/GuidePermissions.cs`, `Infrastructure/Guides/GuideAccessService.cs`, `GuideMediaAuthorizer.cs`, `GuideLibrary.cs`, `GuideSharingService.cs`, `Web/Guides/GuideAuthorization.cs`, `Web/Guides/ExportHub.cs`, `Web/Recordings/RecordingAuthorization.cs`, `Web/Workspaces/WorkspaceAuthorization.cs`, every endpoint in `Web/Endpoints` |
| Domain events + outbox | Not started | Services write directly. No audit log, notifications, webhooks or analytics exist yet, so nothing has to be rerouted, only raised. `IJobQueue.Enqueue` already stages work in the caller's transaction: the same pattern as an outbox. | `GuideService`, `StepService`, `GuideSharingService`, `WorkspaceService`, `AccountService`, `MicrosoftAccountService`, `RecordingService`, `GuideExportService` |
| Content-addressed images | Not started | Keys are random: `guides/{guideId}/{guid}.webp`. The media endpoint relies on the `guides/{guideId}/` prefix to find the guide. Duplicating a step copies the blob. | `Core/Storage/BlobKeys.cs`, `Infrastructure/Guides/GuideMediaService.cs` (`GuideBlobKeys`), `GuideMediaAuthorizer.cs`, `Web/Endpoints/MediaEndpoints.cs`, `Recordings/GenerateGuideJob.cs`, `Recordings/RecordingStorage.cs`, `StepService.cs`, `Storage/StorageCleanupTask.cs`, `Storage/EncryptedBlobStore.cs` |
| GEN-07 / NFR-04 renditions | Partly | A 400 px lossy WebP thumbnail and a lossless flattened WebP per step, cached in `StepRenditions` (key: step + kind), pre-rendered by `RenderStepImagesJob` after generation and otherwise on first view. Viewer images are `loading="lazy"` with `width`/`height`. No 800/1280/1920 sizes, no `srcset`, no re-render in the background after an edit. | `GuideMediaService.cs`, `Recordings/GenerateGuideJob.cs` (`RenderStepImagesJob`), `Imaging/SkiaStepImageRenderer.cs`, `Pages/Guides/_GuideContent.cshtml`, `GuideContent.cs`, `Endpoints/GuideImageEndpoints.cs`, `editor.js`, `_LibraryResults.cshtml` |
| L10N-01 plumbing | Not started | Every string is English in Razor (about 1,700 lines), JavaScript (about 1,900 lines), email templates, validation messages and step templates. `UseRequestLocalization` is in the pipeline but no resources exist. | All of `src/Nabu.Web/Pages`, `wwwroot/js`, `Infrastructure/Email/EmailTemplates.cs`, `Core/Generation/StepTextGenerator.cs` |
| L10N-06 culture and time zone | Partly | The profile stores an IANA time zone and a culture (USR-01); `NabuClaims` can convert UTC to the user's zone; the request culture formats numbers. Some dates are still shown in UTC (invitation email) or in the browser's locale (`share-dialog.js`). | `Web/Accounts/NabuClaims.cs`, `Cultures.cs`, `Pages/Account/Profile.*`, `EmailTemplates.cs`, `share-dialog.js` |
| BRD-06 plumbing | Not started | One light theme in `site.css`. | `Pages/Shared/_Layout.cshtml`, `wwwroot/css/site.css` |

### WP-2 Library and organisation (v0.5)

| Item | Status | What exists | MVP code it touches |
|---|---|---|---|
| LIB-03 Folders | Not started | Guides have no container. | `Core/Guides/Guide.cs`, `GuideConfiguration.cs`, `GuideLibrary.cs`, `Pages/Index.*`, `library.js` |
| LIB-04 Tags | Not started | | as above |
| LIB-05 Filters | Not started | Search only. `Guide.SourceDomain` exists for the app/domain filter. | `GuideLibrary.cs` (`LibraryQuery`), `Pages/Index.*` |
| LIB-06 Sorting | Done (M5, M19) | Newest/oldest, name, created and, with analytics, most viewed (ADR 0063). | `GuideLibrary.cs` (`LibrarySort`) |
| LIB-07 Favourites | Not started | | |
| LIB-08 Trash | Partly | Guides are soft-deleted (`DeletedUtc`) and purged after `Storage:DeletedGuideRetentionDays` (30) by `StorageCleanupTask` (ADR 0018). Steps have a one-hour undo. No trash view, no restore, no folders or pages, retention is server-wide not per workspace. | `Storage/StorageCleanupTask.cs`, `GuideService.cs`, `StepService.cs`, `StorageOptions.cs` |
| LIB-09 Bulk actions | Not started | Export progress over SignalR is the pattern to reuse. | `Web/Guides/ExportHub.cs`, `Exports/*` |
| LIB-10 Status | Partly | `GuideStatus` has Draft and Published; informational only (ADR 0016) and editable through `PATCH`. | `Core/Guides/Guide.cs`, `GuideService.cs` |
| GEN-06 Sections | Not started | `GuidePlanner` knows page changes (navigation merging) but emits a flat list. | `Core/Generation/GuidePlanner.cs`, `Step.cs` |
| GEN-05 Auto zoom | Partly | The image editor has a manual "Zoom to highlight" button that sets the crop around the highlight. No suggested crop at generation, no workspace default. | `image-editor.js`, `Core/Guides/StepView.cs`, `GuidePlanner.cs` |

### WP-3 Users, teams and permissions (v0.5)

| Item | Status | What exists | MVP code it touches |
|---|---|---|---|
| USR-05 Teams | Not started | | |
| USR-06 Inherited folder permissions | Not started | Shares are per guide (`GuideShares`, View/Edit), capped by role. | `GuidePermissions.cs`, `GuideAccessService.cs`, `GuideSharingService.cs`, `_ShareDialog.cshtml`, `share-dialog.js` |
| USR-07 Guests | Not started | `WorkspaceRole` has Viewer, Editor, Admin, Owner, stored as integers 0 to 3. | `Core/Workspaces/Workspace.cs`, `WorkspacePermissions.cs`, `Pages/Workspace/Members.*` |
| USR-08 Deactivate and reassign | Not started | Members can be removed (their shares go with them). `Guides.OwnerId` has no cascade, so a user who owns guides cannot be deleted. | `WorkspaceService.cs`, `Identity/NabuUser.cs`, `GuideConfiguration.cs` |
| USR-11 Multiple workspaces | Partly | Membership of several workspaces works; the current one is a cookie (`__Host-nabu-ws`), switched on `Account/SwitchWorkspace`; API clients send `X-Nabu-Workspace`. No slug in URLs, no switcher in the navbar. | `Web/Workspaces/CurrentWorkspace.cs`, `Pages/Account/SwitchWorkspace.*`, `_UserMenu.cshtml` |
| Permission matrix test | Not started | `GuidePermissionsTests` (unit), `GuidePermissionTests` and `GuideIdorTests` (integration) cover the guide rule. | `tests/Nabu.UnitTests/Guides`, `tests/Nabu.IntegrationTests/Guides` |

### WP-4 Authentication and security (v0.5)

| Item | Status | What exists | MVP code it touches |
|---|---|---|---|
| SEC-03 TOTP | Not started | Identity's `TwoFactorEnabled` column and the user tokens table exist; Microsoft sign-in passes `bypassTwoFactor: true`. | `Web/Accounts/AccountSetup.cs`, `Pages/Account/Login.*`, `Profile.*` |
| SEC-04 Other OIDC providers | Not started | Microsoft only, through Microsoft.Identity.Web as an Identity external login; provisioning order and "never link by email" rules are in `MicrosoftAccountService` and are reusable. | `Web/Accounts/MicrosoftSignIn.cs`, `MicrosoftAccountService.cs`, `Pages/Account/ExternalLogin.*`, `SignInMethodsValidator.cs` |
| SEC-08 PATs and API keys | Not started | Bearer tokens exist only for the extension (OpenIddict, `nabu.api` scope). The policy scheme that routes `/api` bearer calls is the seam. | `Web/Accounts/OpenIdServer.cs`, `AccountSetup.cs` |
| SEC-11 Rate limiting | Done (M7, M17, M20) | Policies: sign-in (per IP, also covers reset, setup and two-factor codes, with Identity's lockout), email, upload, recording, share-link, export, bulk actions; every API token (M7); per-account reset emails (M7); wrong share-link passwords counted per link (M17); webhook tests (`webhook-test`, M20). | `Web/Security/RateLimits.cs` |
| SEC-12 Sessions | Not started | Cookie with 14-day sliding expiry, ticket in the cookie. OpenIddict authorizations (one per extension sign-in) are the seam for "signed-in devices". | `Web/Accounts/AccountSetup.cs` |
| SEC-18 Microsoft-only sign-in | Partly | `Authentication:LocalAccounts:Enabled=false` hides password sign-in, refuses forgot-password and setup with a password, and `SignInMethodsValidator` refuses to start with no sign-in method. Pages still answer (they show a message) rather than 404, and the validator does not know about other OIDC providers. | `Pages/Account/*`, `Pages/Setup`, `Pages/Invitations/Accept.*`, `SignInMethodsValidator.cs` |
| SEC-19 Certificate credential | Not started | Client secret only, for both sign-in and Graph (`ClientSecretCredential`). | `MicrosoftSignIn.cs`, `Infrastructure/Email/GraphEmailSender.cs`, `MicrosoftAuthenticationOptions.cs` |
| ADM-11 Secret expiry warning | Not started | `microsoft-setup.md` tells admins to put a reminder in their calendar. | |

### WP-5 Privacy and redaction (v0.5)

| Item | Status | What exists | MVP code it touches |
|---|---|---|---|
| PRV-03 Auto-detect and blur | Not started | Manual blur layers (PRV-02) and the destroy-don't-soften blur renderer exist. | `StepView.cs`, `SkiaStepImageRenderer.cs`, `GenerateGuideJob.cs` |
| PRV-04 Strict mode | Not started | | `src/extension/src/content/*`, `background/capture.ts` |
| PRV-05 Custom rules | Not started | | |
| PRV-06 Mask step text | Not started | Passwords are already dropped server-side (PRV-01), which is the hook point for masking. | `Core/Generation/RecordedEvent.cs`, `GuidePlanner.cs`, `RecordingService.cs` |
| PRV-07 Originals policy | Not started | **Editors receive the unredacted original with the blur as a layer** (ADR 0011, ADR 0015). This changes; see design change D4. | `GuideMediaService.cs`, `GuideMediaAuthorizer.cs`, `Endpoints/GuideImageEndpoints.cs`, `editor.js`, `image-editor.js` |
| PRV-10 Local OCR | Not started | | |

### WP-6 Collaboration (v0.5)

| Item | Status | What exists | MVP code it touches |
|---|---|---|---|
| COL-01 / COL-03 Comments | Not started | HtmlSanitizer is in place for sanitising. | |
| COL-02 @mentions | Not started | The share dialog's member typeahead is reusable. | `share-dialog.js`, `GuideSharingService.cs` (candidates) |
| COL-05 Transfer ownership | Not started | | `GuideService.cs` |
| COL-06 Notifications | Not started | `IEmailSender` (Graph or SMTP) through the job queue; SignalR with a user-ID provider. No scheduling at a time of day (digests need it). | `Infrastructure/Email/*`, `Web/Guides/ExportHub.cs`, `Jobs/JobWorker.cs` |

### WP-7 Administration and audit (v0.5)

| Item | Status | What exists | MVP code it touches |
|---|---|---|---|
| ADM-01 Dashboard | Not started | | |
| ADM-03 Sharing policies | Partly | One setting: the default access of a new link (ADM-02). | `Workspace.cs` (`DefaultLinkAccess`), `Pages/Workspace/Settings.*`, `GuideSharingService.cs` |
| ADM-04 Audit log | Not started | Logs avoid personal data and tokens; nothing is recorded as an audit trail. | |
| ADM-08 Managed extension config | Not started | | `src/extension/src/background/settings.ts`, `scripts/build.mjs` |
| ADM-09 GDPR tools | Not started | `NabuUser` marks personal fields `[PersonalData]` (the Identity seam for export). | `Identity/NabuUser.cs` |

### WP-8 Browser extension v1 (v0.5)

| Item | Status | What exists | MVP code it touches |
|---|---|---|---|
| CAP-09 / NFR-06 Offline buffer | Partly | The recording and its screenshots stay in IndexedDB until the server reports the guide; a failed upload offers Retry and Discard. Only one recording can exist at a time, retry is manual, there is no "Pending uploads" list. | `background/db.ts`, `uploader.ts`, `recorder.ts`, `popup/*` |
| NFR-07 Resumable / chunked | Partly | Upload resumes at the next step (progress saved after each), and the server is idempotent per sequence number (ADR 0012). Sequence numbers are assigned at upload, not capture; no client step IDs; no chunking (one request per screenshot, up to 25 MB). | `uploader.ts`, `Endpoints/RecordingEndpoints.cs`, `Recordings/RecordingService.cs`, `RecordingEvent` |
| CAP-10 (select, checkbox, radio) | Done (MVP) | Keyboard shortcuts were split off to CAP-26 in requirements version 0.3. | `content/recorder.ts` |
| CAP-26 Keyboard shortcuts | Not started | Enter in a text field flushes typing; it is not recorded as a step. | `content/recorder.ts`, `Generation/RecordedEvent.cs`, `GuidePlanner.cs` |
| CAP-11 Multi-tab and windows | Partly | Tabs opened from a recorded tab are followed (`openerTabId`). Switching to any other tab or window is not, and there is no "Switch to tab" step. | `background/recorder.ts`, `index.ts` |
| CAP-12 Hotkeys | Not started | | `scripts/build.mjs` (manifest) |
| CAP-13 Indicator and countdown | Not started | Badge text "REC" only. | `background/capture.ts`, `content/*` |
| CAP-14 iframes | Not started | Only the top frame reports events (`sender.frameId === 0`). | `background/index.ts`, `content/*` |
| CAP-15 Shadow DOM | Not started | Targets inside shadow roots are recorded as the host. | `content/target.ts`, `content/recorder.ts` |
| CAP-16 Site lists | Not started | | `background/settings.ts` |
| CAP-17 Delete last step (MVP item) | Partly | From the popup. The hotkey is missing. | `background/recorder.ts`, `db.ts` |
| CAP-19 Firefox | Not started | Chrome and Edge from one build (`dist/chrome`, `dist/edge`). | `scripts/build.mjs`, `background/auth.ts` |
| GUI-01 / GUI-02 Side panel | Not started | | |

### WP-9 Storage and deployment (v0.5)

| Item | Status | What exists | MVP code it touches |
|---|---|---|---|
| DEP-06 Azure Blob | Partly | `IBlobStore` with `ListAsync`; local disk; AES-GCM decorator; health check. The options validator refuses any provider but `LocalDisk`. | `Core/Storage/IBlobStore.cs`, `Infrastructure/Storage/*`, `DependencyInjection.cs` |
| DEP-09 Backup and restore | Not started | `install.md` says which volumes to back up. | |
| EXP-08 Workspace export/import | Not started | The guide file (EXP-09) holds flattened images only, so it cannot round-trip a guide. | `Exports/NativeGuideExporter.cs`, `docs/guide-format.md` |
| DEP-02 Windows / IIS | Not started | `--migrate-only` exists. | `Program.cs` |
| DEP-03 Linux guide | Partly | `install.md` is already a Docker-host guide for both proxy options. Missing: preparing the host (Docker, firewall, updates), scheduled backups, and the DEP-03 label. | `docs/install.md` |
| DEP-10 OpenTelemetry | Not started | | |
| DEP-12 Air-gapped | Partly | No CDN at runtime (LibMan, ADR 0007), no telemetry, Chromium inside the image, the PDF browser has no network. Not tested on an isolated network; AI and OCR do not exist yet. | `deploy/*`, `.github/workflows/ci.yml` |
| DEP-13 Upgrades | Partly | Migrations run at start-up; `install.md` has a short upgrade section. No `upgrading.md`, no CI job from a v0.1 database. | `Data/DatabaseMigrator.cs` |

### WP-10 Editor and image editor (v1.0)

| Item | Status | What exists | MVP code it touches |
|---|---|---|---|
| EDT-06 Undo/redo | Not started | Step delete has a 10-second Undo and a one-hour server-side restore (ADR 0015). | `editor.js`, `StepService.cs` |
| EDT-07 Callouts | Not started | | `Step.cs`, `editor.js`, exporters |
| EDT-08 Sections | Not started | | as GEN-06 |
| EDT-09 Merge / split | Not started | | `StepService.cs` |
| EDT-10 Replace screenshot | Partly | Upload, drop and paste replace a step's image (and clear its layers). Re-capture from the extension is missing. | `StepService.cs` (`SetImageAsync`), `editor.js` |
| EDT-11 Insert from another guide | Not started | | |
| EDT-13 Keyboard shortcuts | Not started | Steps can be moved with keyboard-reachable "Move up/down" menu items. | `editor.js` |
| IMG-04 to IMG-07 Annotations | Not started | Fabric.js canvas edits highlight, crop and blur; the server renderer draws the highlight and blur. | `image-editor.js`, `SkiaStepImageRenderer.cs`, `StepView.cs` |
| IMG-08 (MVP item) | Done for highlight, crop, blur | Must grow to the new annotation layers and the redaction rules of PRV-07. | `StepView.cs` |
| A11Y-04 High-contrast presets | Not started | | |

### WP-11 Version history and approvals (v1.0)

| Item | Status | What exists |
|---|---|---|
| EDT-12 Versions | Done (M15) | Snapshots after quiet editing, by name and around restores; compared row by row and word by word; restored with blurs drawn in kept so (ADR 0057). |
| COL-04 Approvals | Done (M15) | Folders require approvals; readers get the version approved last, with its blurs drawn in; the last approval publishes (ADR 0058). |

### WP-12 Pages (v1.0)

PAG-01 to PAG-05: **Done (M16, ADR 0059).** Pages are items like guides: in folders, with the guides' permissions,
trash, audit, deactivation hand-over and personal-data rules, and in the workspace file. Blocks of headings, rich text,
live guides (each reader gets the guide as they may read it, C11), YouTube, Vimeo or MP4 videos loaded only on request,
images re-encoded and files served only for download; a table of contents of headings and guides; six templates.
Comments, versions, approvals, share links and exports of pages themselves are left for later.

### WP-13 AI (v1.0)

L10N-03 templates: **Done (M21, ADR 0029 amended).** Step text and guide titles are one template per sentence in the
shared resource, written in the profile language of the person who recorded (`ITextTemplates`, `CultureScope`), proved
with the pseudo-language standing in for a translation.

AI-01 to AI-08 and the AI part of L10N-03: **Not started** (waits for Q13). Seam: `IStepTextGenerator` (GEN-02) is
where generated text comes from; ADR 0012 names it as the plug-in point for localised and AI text.

### WP-14 Sharing and exports (v1.0)

| Item | Status | What exists | MVP code it touches |
|---|---|---|---|
| SHR-04 Password links | Done (M17) | A hashed password per link, a sealed cookie per unlocked link, wrong guesses counted per link (ADR 0060). | `Core/Guides/Sharing.cs`, `GuideSharingService.cs`, `SharedGuideEndpoints.cs`, `Pages/Links/Guide.*` |
| SHR-05 Expiry | Done (M17) | A last day in the owner's time zone; an expired link answers like a revoked one (ADR 0060). | as above |
| SHR-06 Embeds | Done (M17) | `/embed/{token}` for links anyone can open without a password, framed only by the sites admins list (ADR 0060). | `Pages/Links/Embed.*`, `Core/Workspaces/EmbedSites.cs`, `SecurityHeadersMiddleware.cs` |
| SHR-07 Viewer modes | Done (M17) | All steps, step by step and text only, in the address, for the viewer, share links and embeds (ADR 0060). | `_GuideContent.cshtml`, `wwwroot/js/guide-viewer.js` |
| SHR-10 Print view | Done (M17) | A Print button and a print style sheet that prints every step whatever the mode (ADR 0060). | `site.css`, `guide-viewer.js` |
| SHR-11 Revoke all links | Done (M17) | Admins turn off every link anyone can open, or every link, from the settings page or the API (ADR 0060). | `GuideSharingService.cs`, `Pages/Workspace/Settings.*` |
| EXP-03 HTML | Done (M17) | One file with its images inside, no script, loading nothing; a download, never a page of the site (ADR 0061). | `Exports/HtmlGuideExporter.cs`, `GuidePrintView.cs` |
| EXP-04 Word | Done (M17) | Open XML SDK: steps as one numbered list, headings, boxed callouts, described screenshots fitted to the page; checked against the schema in tests (ADR 0061). | `Exports/WordGuideExporter.cs`, `HtmlToWord.cs`, `WordParts.cs` |
| BRD-02 Branded exports | Done (M17) | Logo, colour (numbers kept readable at 4.5:1) and footer text on PDF, Word and HTML, set under Branding on the settings page; carried by the workspace file (ADR 0061). | `Core/Workspaces/Branding.cs`, `GuidePrintView.cs`, exporters, `Pages/Workspace/Settings.*` |
| NFR-05 50-step PDF in 10 s | Done (M17) | One Chromium kept running, a context per export; PDF and HTML use the stored WebP images as they are; 50 full-HD steps in 4 s, measured by a test that fails above 10 s (ADR 0061). | `Exports/ChromiumHost.cs`, `ExportGuideJob.cs`, `ExportPerformanceTests.cs` |

### WP-15 Analytics (v1.0)

ANL-01, ANL-02, ANL-03, ANL-06: **Done (M19, ADR 0063).** Readings counted on the server when a guide's page is served
(viewer, link, embed), without the owner, repeats within half an hour, robots and prefetches; readers told apart a day
at a time by a keyed hash under a salt deleted after its day; anonymous by default, named or off per workspace; daily
counts kept with the guide, single readings for 90 days; a guide's report for its editors (readers' names for its
managers in named mode), the workspace's for admins, the API and "Most viewed" in the library (LIB-06). ANL-07 (no
third-party trackers) is done and enforced by the CSP.

### WP-16 API and webhooks (v1.0)

| Item | Status | What exists |
|---|---|---|
| EXT-01 Public API | Done (M20) | `/api/v1` covers guides, steps, folders, tags, pages, access and links, comments, versions, reviews, exports, analytics, recordings, the audit log, and the members, invitations and teams of a workspace; tokens and keys with scopes (ADR 0037); the reference at `/developers/api` (Swagger UI, served by Nabu) from `/openapi/v1.json` (ADR 0064). |
| EXT-02 Versioning policy | Done (M20) | Version 1 only grows; breaking changes wait for `/api/v2`, run beside v1 for twelve months; `apiMinorVersion` counts additions; deprecated calls send `Deprecation` and `Link` headers and keep working (ADR 0064, `docs/api.md`). |
| EXT-03 / INT-08 Webhooks | Done (M20) | Per workspace, for Owners and Admins (page and API): the five events, Standard Webhooks signatures with a key shown once and rotated with a day of overlap, eight tries over 24 hours then a log with "send again", tests limited to 10 in 10 minutes, and only public addresses unless the operator lists a host, checked on the address connected to (ADR 0065). |

### WP-17 Branding, localisation and accessibility (v1.0)

| Item | Status | What exists |
|---|---|---|
| BRD-01 Logo and primary colour | Done (M21) | The logo in the navigation bar and the colour on the workspace's pages, share links and embeds, made readable in light and dark mode by a colour sheet cached for good (ADR 0066). |
| BRD-04 "Powered by Nabu" | Done (M21) | "Made with Nabu" under shared guides, a setting on the Branding section; the source code link stays (ADR 0002, ADR 0066). |
| BRD-06 Themes | Done (M4) | Light, dark or match device from the user menu (ADR 0030); every page checked in both by axe in M21 (ADR 0067). |
| L10N-01, L10N-03, L10N-06 | see WP-1 and WP-13 | |
| A11Y-01 WCAG 2.2 AA | Done (M21) | Every page, signed in and out, in light and dark mode, with its dialogs and panels open, passes axe-core's WCAG 2.2 AA rules in the end-to-end suite; Bootstrap's outline buttons and coloured links made readable in dark mode; a screen reader pass on the release checklist (ADR 0067). |
| A11Y-02 Keyboard | Done (M21) | In the image editor Tab selects each box and annotation in turn (announced, never trapping the focus) and Alt with the arrow keys resizes; the step-by-step viewer no longer moves Tab's start into the guide; a keyboard-only end-to-end test (ADR 0067). |
| A11Y-03 Labels and alt text | Done (M21) | "Screenshot of step 3: Click the Save button", from the step's text, in the viewer, share links, embeds, pages, the editor and the PDF, HTML, Word and Markdown exports (`ScreenshotText`, ADR 0067). |
| A11Y-06 Reduced motion | Done (M21) | `nabu.reducedMotion()` stops the folder tree's and the sortable lists' animations; Bootstrap and the analytics chart already did; tested by emulating the setting (ADR 0067). |

### WP-18 Windows desktop recorder (v1.0)

DSK-01 to DSK-07, DSK-10, DSK-11, DSK-14 and OSS-13: **Not started.** There is no `desktop/` folder. The recorder will
upload through the recording API, so it depends on the v1.1 recording API from WP-8 (D8).

### WP-19 Performance, hardening and release (v1.0)

| Item | Status | What exists |
|---|---|---|
| NFR-03 Search under 500 ms at 100,000 guides | Done (M23) | Measured with 100,000 guides and 300,000 steps: permissions worked out per folder, every word of a guide in one full-text-indexed column kept by triggers, each searched word looked up once into a temporary table, the page's IDs before its details; every list and search under 400 ms for an Owner and an Editor (ADR 0070). |
| NFR-09 ASVS L2 | Done (M23) | Every level 1 and 2 requirement of ASVS 5.0.0 recorded in `docs/security/asvs-l2.md` (203 of 253 met, 10 by configuration, 29 not applicable, 9 partly, 2 open). The review's gaps were closed (ADR 0073): no composition rules, guessable passwords turned down, PBKDF2 210,000, hashed recovery codes, idle and absolute session limits, a new session at every sign-in, signing in again before sensitive changes, the provider's `auth_time`, `user sign-out`, prefixed cookies, a year of HSTS, `no-store`, `Clear-Site-Data`, no TRACE. Open: a breached-password check (needs a decision: Q14) and antivirus scanning. |
| NFR-12 Dependabot, scan, SBOM | Done (M23) | Dependabot for NuGet, npm, Actions and Docker; `eng/dependencies.py check` on every push, every Monday and before each release (OSV for the `wwwroot/lib` libraries), with three reviewed exceptions in Quill and Fabric.js; CycloneDX SBOMs on each release and the image (ADR 0072). |
| NFR-16 ADRs | Done | 18 ADRs; v1 adds more. |
| OSS-07 Docs site | Not started | Markdown in `docs/`. |
| OSS-08 Store packages | Partly (M23) | Chrome, Edge and Firefox packages on every release, checked as store-ready in CI and before each release (`eng/stores.py`: manifest, version, the stores' limits, icons, nothing they refuse, Firefox's data declaration, a reviewer's explanation for every permission). The listing, permissions, data declarations, privacy policy, reviewer notes and per-release steps are in `docs/extension-stores.md`. Publishing needs the maintainer's store accounts (Q11); the Chrome Web Store charges a one-time registration fee. |
| OSS-10 DCO / CLA | Not started | Question Q9. |
| OSS-12 Community links | Not started | Channels to be created by the maintainer. |
| NFR-08 Job retries (done) | Done | See "Finishing the partly-done MVP items" below for what v1 adds. |

### Finishing the partly-done MVP items named in the brief

These are completed, not rebuilt.

- **GEN-07 thumbnails and web images.** Keep `RenderStepImagesJob` and the Skia renderer. Add WebP renditions at 400
  (today's thumbnail), 800, 1280 and 1920 px of the flattened image; key them by content (D3) so copies and versions
  share them; render in the background after every image or layer change, not only after generation; serve `srcset`
  and `sizes` in the viewer, editor, library, Pages and the extension side panel. AVIF is optional in the brief and
  SkiaSharp does not encode it, so it is left out (no new dependency).
- **IMG-08 non-destructive annotations.** Keep `StepView` JSON. Version 2 adds the annotation layers (WP-10), the
  suggested crop (GEN-05) and pending redactions (WP-5). Version 1 JSON is still read; it is rewritten to version 2
  only when a step is next saved. The renderer version is bumped so cached renditions are rebuilt.
- **SEC-11 rate limiting.** Keep the fixed-window policies. Add: `share-link-password` (per link and per IP),
  `api` (per token, separate from cookie users), `webhook-test`, a per-account limit on password-reset and
  confirmation emails, and limits on 2FA code attempts on top of Identity lockout. Counters stay in memory per server
  (scaling out is DEP-11, `v2`).
- **NFR-08 durable jobs.** Already meets the requirement. v1 needs: jobs that run at a time of day (daily digests in
  each user's time zone, the nightly analytics roll-up, trash purge), a per-type retry schedule (webhooks retry for 24
  hours; today's back-off is capped at 1 hour and 5 attempts), per-type concurrency limits (OCR and AI are CPU or
  quota heavy), resumable long jobs that re-enqueue themselves with a cursor (re-keying, renditions, bulk actions),
  progress reporting for any job (today only exports), and a failed-jobs list with "retry" on the admin dashboard.
- **DEP-06 storage.** Keep `IBlobStore`, the encryption decorator and the health check. Add `AzureBlobStore` (managed
  identity or connection string, paged listing), the `Storage:LocalDisk:RootPath` / `Storage:AzureBlob:*` settings
  (the old `Storage:RootPath` keeps working, with a warning), and `nabu storage migrate` with hash checks.
- **CAP-17 delete last step.** Keep the popup button; add the hotkey (CAP-12).

---

## 3. MVP designs that must change, and how existing data moves

Every change below is a forward-only migration, tested from a v0.1 database (DEP-13). Long data changes run as
resumable jobs, not inside a migration. No user data is dropped; where a table is replaced, its rows are copied in
one migration and the old table is removed only in a later release, after the upgrade test has checked the copy.

### D1. From "private unless shared" to folders, grants and inherited permissions (WP-1, WP-2, WP-3)

- **Now:** a guide is private to its owner; Owners and Admins see every guide; `GuideShares` gives one member View or
  Edit; the role caps the result (ADR 0003, ADR 0011).
- **v1:** `IPermissionService` resolves (user, action, item) for guides, pages, folders, comments, exports and media.
  The effective level is the highest of the role default and every user or team grant on the item and its ancestors,
  minus the role default inside a Restricted folder. The service caches per request and exposes an `IQueryable`
  filter so library, search and API filtering happen in SQL (NFR-03).
- **Items.** Folders, grants, tags, favourites, trash, comments, versions, approvals, share links, exports and view
  events reference an `(ItemType, ItemId)` pair, so Pages (v1.0) reuse all of it. Guides and pages each keep their own
  table.
- **Migration, with no change to who can see what on upgrade:** each existing guide moves into its owner's
  **personal space** (proposed: a Restricted folder per member, with Manage granted to that member), so no guide
  becomes visible to anyone new. Each `GuideShares` row becomes a `Grants` row (User, View or Edit). The rule for
  Owners and Admins stays as it is today. This depends on question Q1.
- **Roles:** `Guest` is added as `-1` so stored values (0 to 3) and the `>=` comparisons stay valid.
- **Routes:** the existing guide policies keep their names but call the new service, so the IDOR suite keeps working
  and is extended to folders, pages, comments and teams.

### D2. Content-addressed, immutable images (WP-1)

- **Now:** `guides/{guideId}/{random}.webp`; the media endpoint finds the guide from the key prefix; duplicating a
  step copies the file; `StorageCleanupTask` sweeps unreferenced files by scanning tables.
- **v1:** image blobs are `sha256/{hash}.{ext}` and never change once written. Because a blob can now belong to many
  guides, versions and pages, **a signed media URL names the item it is served for** (for example
  `/media/sha256/ab….webp?ctx=g{guideId}&aud=…&exp=…&sig=…`, with `ctx` covered by the signature). The authoriser
  checks that the item still references the blob and that the audience may still see the item.
- **Reference counting:** a `BlobReferences` table (hash, owner type, owner id) is written in the same transaction as
  the row that uses the image (steps, versions, pages, logos, avatars, comments' images if any). Version snapshots are
  JSON, so scanning them would be slow; explicit references keep clean-up cheap. The clean-up job deletes a blob only
  when nothing has referenced it for longer than the trash retention period.
- **Migration:** a resumable job reads each step's original, hashes it, writes `sha256/…` if missing, updates the row
  (in batches; an editor open during the switch gets one 409 and reloads), and records the reference. Old keys keep
  working until the job finishes: the media endpoint serves both forms. Old files are removed by the clean-up job
  after the grace period. With encryption on, read-and-rewrite also moves each blob to its new associated data.
- **Not content-addressed:** exports (short-lived files, `exports/`), recording uploads (deleted after generation,
  `recordings/`) and OCR intermediates.
- **Trade-off to record:** with encryption at rest, someone who holds only the blob storage can see which images
  are identical and confirm a guessed image by its hash. The brief asks for `sha256/{hash}`, so this is accepted and
  documented; a keyed hash would close it at the cost of portability between servers.

### D3. Renditions keyed by content (WP-1)

`StepRenditions` (key: step and kind) becomes `ImageRenditions` keyed by a hash of (base image hash, presentation
layers, renderer version, width). Copied steps and versions share renditions. Renditions are a cache, so nothing is
migrated: they are rebuilt in the background and old rendition files are swept.

### D4. What editors see once redaction exists (WP-5, PRV-07)

- **Now:** people who can edit a guide receive the **original** screenshot, with blur regions as movable layers
  (ADR 0011, ADR 0015).
- **The brief:** only an Admin-only area may hold the unredacted original, or nothing at all; everyone else gets the
  flattened, redacted image.
- **Proposed model:** each step image has a *redacted base* (redactions burnt in) that editors annotate, and an
  *original* held either in the Admin-only area or not at all. Auto and manual blurs start as **pending redactions**:
  every image served, including to editors, already has them blurred; the editor shows them as dashed boxes with
  Keep and Remove. "Remove" re-renders from the original on the server. When the review is finished (Review all, on
  publish, or after a set time), redactions are flattened into the base and, under "keep no original", the original
  is deleted. Highlight, crop and the WP-10 annotations stay as editable layers over the base.
- **Migration:** existing blur layers become pending manual redactions, so editors can still change them; existing
  workspaces get "keep original (Admins only)" so nothing is lost on upgrade. This needs question Q2.

### D5. Step and guide model additions

- `Guide`: `FolderId`, `Language` (existing guides: `en`), `PublishedVersionId`, `DeletedByUserId`; `GuideStatus`
  gains `InReview = 2` and `Archived = 3` (existing values unchanged).
- `Step`: a `Kind` (step, section header, callout) or a separate section table, decided in an ADR; `SourceGuideId` /
  `SourceStepId` for EDT-11; `Language`-independent fields unchanged.
- `Recording`: `Source` (extension or desktop) and app metadata; `RecordingEvent` gains a client-generated ID (D8).
- `Workspace`: `Slug`, `PrimaryColour` (built in M17 as `BrandColour`, with `ExportFooter`), `ShowPoweredBy`,
  `AnalyticsMode`, `TrashRetentionDays`, `OriginalsPolicy`, sharing policy fields, `RequireTwoFactor`. Existing workspaces get a slug made from their name (made unique) and
  `TrashRetentionDays` from `Storage:DeletedGuideRetentionDays`.
- `NabuUser`: `DeactivatedUtc`, notification preferences, an erased marker.

### D6. Trash replaces the hidden-then-purged delete (LIB-08)

Guides deleted before the upgrade were invisible to everyone; after the upgrade they appear in the trash and can be
restored until their retention ends. The purge moves from `StorageCleanupTask` into a trash job that also handles
folders and pages. `Storage:DeletedGuideRetentionDays` becomes the default for new workspaces.

### D7. Domain events and the outbox (WP-1)

Services raise events and an `OutboxMessages` row is written in the same `SaveChanges`. One dispatcher (a job) fans
out to audit, notifications, webhooks and analytics. Export progress over SignalR stays direct: it is not a domain
event.

### D8. Recording API v1.1 (WP-8, WP-18)

- **Now:** the extension numbers events at upload; the server is idempotent per `(recording, sequence)`; one request
  per screenshot.
- **v1:** each step gets a client-generated UUID when it is captured; uploads are idempotent per UUID; screenshots
  over a threshold go up in chunks that can resume (offset-based). The client sends the order explicitly.
  `source=desktop` adds app and process metadata. The v0.1 endpoints stay working for v0.1 extensions (EXT-02).
- **Migration:** `RecordingEvents` gains a nullable client ID with a unique index per recording; existing rows keep
  their sequence.

### D9. Server-side sessions (SEC-12)

Moving the cookie ticket into SQL Server (`ITicketStore`) makes existing cookies unreadable, so **everyone is signed
out once** when they upgrade. Extension tokens are not affected. This goes in `docs/upgrading.md`.

### D10. Audit log that the application cannot change (ADM-04, ADM-09)

Decided (Q4): **the audit log has its own database, and the running app cannot change it.**

- The Compose file and the docs run the app as `sa`, which can do anything. From v0.5 the web app runs under its own
  login: owner of the `Nabu` database (so migrations at start-up keep working), and in the separate audit database
  (`NabuAudit` by default, `ConnectionStrings:Audit`) only `INSERT` and `SELECT` on the audit tables. It is not a
  server administrator, so it cannot grant itself more.
- A provisioning command (`nabu db provision`) creates the audit database, the logins and the permissions, and applies
  the audit schema. It runs with an administrator connection (`sa`) that only the installer has: a one-off service in
  Compose, a step of the IIS script, or by hand. The web app is never given that connection.
- An `INSTEAD OF UPDATE, DELETE` trigger on the audit tables is a second line of defence. At start-up the app checks
  its own permissions on the audit database and refuses to start if it could update or delete audit rows.
- Audit entries are written by the outbox dispatcher, not in the business transaction, so a separate database costs
  nothing in consistency. Each entry carries its outbox message ID under a unique index, so a retried delivery is
  written once.
- GDPR erasure must "anonymise audit entries" without updating them. Audit rows hold user IDs only; names come from
  the main database when the log is shown or exported, and an erased user is shown as "Deleted user #id". IP addresses
  and user agents are personal data, so they live in a side table in the main database, keyed by audit entry ID,
  which erasure can clear.
- **Upgrading** needs one extra step: set a password for the new app login in `.env` (`NABU_DB_PASSWORD`) and run
  the provisioning service once. Compose stops with a message naming the setting if it is missing. This goes in
  `docs/upgrading.md`.

### D11. Exports

`ExportFiles.GuideId` becomes an item reference (guides and pages). PDF moves from one Chromium per export to one warm
browser with a new isolated context per export (needed for NFR-05; supersedes that part of ADR 0017). The guide file
format goes to schema version 2 when a guide has sections or callouts; version 1 is still written for guides that
have neither. The workspace export (EXP-08) is a separate, fuller format that keeps layers and permissions.
*As built (M17, ADR 0061):* the warm browser is in place. Pages are not exported yet (ADR 0059), so
`ExportFiles.GuideId` still names a guide; it becomes an item reference when they are.

### D12. Search and paging (NFR-03)

`OFFSET` paging and a `COUNT(*)` per page are replaced by keyset paging and a capped count ("1,000+"). Full-text
indexes are added for Pages and for tag names. The `LIKE` fallback stays for installs without Full-Text Search; the
500 ms target applies with Full-Text Search.

### D13. Localisation

Every string moves to `.resx`. Generated step text uses the guide's language; existing guides get `en`. Email
templates are rendered in the recipient's culture with dates in their time zone.

### D14. Workspace in the URL (USR-11)

Library and admin pages move under `/w/{slug}/…`; guide and page links stay ID-based. Old library URLs redirect. The
`X-Nabu-Workspace` header stays for API clients.

### D15. Configuration

| Old | New | Upgrade |
|---|---|---|
| `Storage:RootPath` | `Storage:LocalDisk:RootPath` | Old key still read, with a start-up warning |
| `Storage:DeletedGuideRetentionDays` | Workspace setting `TrashRetentionDays` | Seeds the setting |
| `ConnectionStrings:Default` as `sa` | `ConnectionStrings:Default` and `:Audit` as Nabu's own login; `:Admin` for `db provision` only | `NABU_DB_PASSWORD` in `.env`; Compose provisions (ADR 0023) |

`eng/check-config-secrets.py` already catches `Password`, `Secret`, `ApiKey` and `Token`; it must also catch
`ConnectionString` outside `ConnectionStrings` (for `Storage:AzureBlob:ConnectionString`).

---

## 4. Conflicts, gaps and ambiguities in the requirements

| # | Finding | Proposed handling |
|---|---|---|
| C1 | WP-3 speaks of a "role default" and of Restricted folders stopping it, but the MVP has no default visibility (guides are private). The default per role, and whether Admins pass Restricted folders, are not stated. | Question Q1 |
| C2 | PRV-07 says only an Admin-only area may hold originals; the MVP gives originals to editors (ADR 0011). The Keep/Remove review needs the original until the review ends. | D4, question Q2 |
| C3 | WP-10 asks for one rendering module shared by the editor, viewer and exports. The editor is JavaScript in the browser; viewer and export images are rendered in C# with Skia. | Question Q3 |
| C4 | ADM-04 forbids the app to change audit rows, but the app's database login is `sa`. ADM-09 asks to anonymise audit entries. | D10, question Q4 |
| C5 | BRD-04 lets admins hide "Powered by Nabu", but the footer's source-code link is what satisfies AGPL section 13 (ADR 0002). | The setting hides only the "Powered by" line; the source-code link always stays. |
| C6 | ADM-08 is `v1` in section 16 but section 30 lists "managed extension policies" under v1.x. | Follow the brief (v0.5) and fix section 30. |
| C7 | WP-8's "CAP-10" bullet (keyboard shortcuts) is CAP-26 since requirements 0.3; CAP-10 is done. | Track it as CAP-26. |
| C8 | Guests "see only items shared with them directly". Is a grant on a folder "direct"? | A guest can receive grants on items or folders; they see what those grants reach, only through a flat "Shared with me" list, never the tree, search or member list. |
| C9 | COL-02: the typeahead lists only people who can see the item, yet the author is warned when a mentioned person cannot. | The typeahead lists people with access; typing the name of another workspace member is accepted and shows the warning. Guests and non-members never resolve. |
| C10 | GEN-06 is v0.5 but its editing (EDT-08) is v1.0. | v0.5 generates sections and lets editors rename or remove them; drag between sections and the rest of EDT-08 come in v1.0. |
| C11 | PAG-03 "current published version" for guides in folders without an approval policy, which have no published snapshot. | Without the policy, a Page embeds the guide as it is now; with it, the published version. A reader who cannot see an embedded guide sees a placeholder, never its content. |
| C12 | DEP-09 uses `BACKUP DATABASE`, which writes to SQL Server's file system (another container), and is not available on Azure SQL, which section 28.2 recommends. | Compose gets a backup volume shared by both containers; for Azure SQL the docs point to its own backups and `nabu backup` copies blobs and the manifest only. *Done (ADR 0086):* the manifest records the point in time to restore the databases to, and `restore --files-only` puts the files back after Azure's restore. |
| C13 | SEC-03 has both a system setting (`LocalAccounts:Require2fa`) and a workspace policy. | The system setting is a floor; a workspace can require 2FA on top. A person in such a workspace must enrol before entering it. |
| C14 | SEC-04 reuses the Microsoft rules, which accept an invitation when the email claim matches (ADR 0003). Generic providers may not verify email addresses. | For generic OIDC, an invitation is matched only when `email_verified` is true. |
| C15 | EXP-08 imports "into a new or existing workspace". IDs and people differ between servers. | Imported items get new IDs; owners and grants are matched to members by verified email address, otherwise given to the importing admin; a report lists what was mapped. |
| C16 | DEP-12 air-gapped vs Microsoft sign-in, Graph and cloud AI, which need the internet. | The air-gapped test runs with local accounts, Keycloak and Mailpit on the same internal network, and Ollama or the fake AI provider. |
| C17 | The AI prompts are "template files that admins can override": where the overrides live is not stated. | Defaults ship as files; workspace admins override them in the UI (stored in the database) with "reset to default". |
| C18 | New IDs SEC-18, SEC-19 and ADM-11 are not in the requirements document. | Add them (as ADR 0003 did for SEC-16 and SEC-17) in the first v1 commit. |

---

## 5. Plan

### Release v0.5: Team-ready

| # | Milestone | Main IDs | Depends on |
|---|---|---|---|
| M0 | Upgrade test harness: a v0.1 database with representative data, a CI job that migrates it and checks every row; feature flags; ADR 0019 (v1 interpretation, new IDs); requirements doc housekeeping | DEP-13 | Q5 |
| M1 | Domain events and the outbox; audit sink storage (append-only table, app login) | WP-1.2, ADM-04 (storage) | Q4 |
| M2 | Items, folders, grants, teams, Guest role, `IPermissionService`; every route, query, media URL, export and hub moved onto it; personal-space migration; permission matrix test | WP-1.1, LIB-03 (model), USR-05/06/07 (model) | Q1 |
| M3 | Content-addressed images, media URL context, reference counting, re-key job, responsive renditions, `srcset` | WP-1.3, WP-1.4, GEN-07, NFR-04, NFR-08 additions | M2 |
| M4 | Localisation and theming plumbing: `.resx`, JS bundle, culture and time zone everywhere, colour modes and CSS variables | L10N-01 (plumbing), L10N-06, BRD-06 (plumbing) | |
| M5 | Library: jsTree folders, tags, filters and sort in the query string, favourites, trash and retention, status, bulk actions with progress, sections and auto zoom at generation | LIB-03..10, GEN-05, GEN-06 | M2, M4 |
| M6 | Users and teams UI, guests, deactivation with reassignment, workspace slug URLs and navbar switcher | USR-05..08, USR-11 | M2 |
| M7 | Authentication: TOTP, generic OIDC providers, PATs and API keys, server-side sessions, SEC-18, SEC-19, ADM-11, remaining rate limits | SEC-03, SEC-04, SEC-08, SEC-11, SEC-12, SEC-18, SEC-19, ADM-11 | M1 |
| M8 | Comments, mentions, notifications (bell, immediate and digest email), transfer ownership | COL-01..03, COL-05, COL-06 | M1, M2 |
| M9 | Redaction pipeline: OCR, detectors, text masking, custom rules, originals policy, review UI | PRV-03, PRV-05..07, PRV-10 | M3, Q2 |
| M10 | Administration: dashboard, sharing policies, audit UI and CSV, GDPR export and erase | ADM-01, ADM-03, ADM-04, ADM-09 | M1, M7 |
| M11 | Extension v1: recording API v1.1, offline queue, chunked uploads, multi-tab, hotkeys, countdown, iframes, Shadow DOM, site lists, shortcuts, strict mode, managed schema, Firefox build, side panel | CAP-09, 11..17, 19, 26, NFR-06, NFR-07, PRV-04, ADM-08, GUI-01, GUI-02 | M2, M9 |
| M12 | Storage and deployment: Azure Blob and `storage migrate`, backup and restore, workspace export and import, IIS script, Linux guide, OpenTelemetry, air-gapped E2E, `upgrading.md` | DEP-02, 03, 06, 09, 10, 12, 13, EXP-08 | M3 |
| M13 | v0.5 acceptance run, release notes, tag `v0.5.0` | all v0.5 criteria | |

### Release v1.0: Parity

| # | Milestone | Main IDs |
|---|---|---|
| M14 | Editor: undo/redo, callouts, sections, merge and split, replace or re-capture screenshots, insert from another guide, shortcuts; annotation layers and the shared renderer; high-contrast presets | EDT-06..11, EDT-13, IMG-04..07, A11Y-04 |
| M15 | Versions with diff and restore; approvals and published versions | EDT-12, COL-04 |
| M16 | Pages: blocks, video and files, live guide embeds, table of contents, templates | PAG-01..05 |
| M17 | Sharing and exports: password links, expiry, embeds, viewer modes, print view, revoke all, HTML, Word, branded exports, warm Chromium | SHR-04..07, SHR-10, SHR-11, EXP-03, EXP-04, BRD-02, NFR-05 |
| M18 | AI: providers, suggestions with diffs, vision labels, document generation, admin limits and usage, redaction guarantee | AI-01..08, L10N-03 (AI part) |
| M19 | Analytics: view events, roll-ups, reports, privacy modes | ANL-01..03, ANL-06 |
| M20 | Public API completion, OpenAPI UI, versioning policy, webhooks with signing, retries and SSRF protection | EXT-01..03, INT-08 |
| M21 | Branding, localised step templates (English only for now, proved end to end with a test-only pseudo-locale), accessibility (axe, keyboard E2E) | BRD-01, BRD-04, BRD-06, L10N-01 (no second language yet), L10N-03, A11Y-01..03, A11Y-06 |
| M22 | Desktop recorder (separate solution, Windows CI): capture, UI Automation, capture modes, DPI, excluded apps, redaction, upload, MSIX with `.appinstaller` updates (no MSI), enterprise policy through the registry | DSK-01..07, DSK-10 (MSIX only), DSK-11, DSK-14, OSS-13 |
| M23 | Performance (100,000 guides), ASVS L2 record, Dependabot, vulnerability gate, SBOM, store packages, contributor sign-off check (once decided), community links; v1.0 acceptance run and tag | NFR-03, NFR-09, NFR-12, OSS-08, OSS-10, OSS-12 |

M22 only needs the v1.1 recording API from M11, so it can run alongside M14 to M21 if a Windows build environment is
available.

### ADRs expected

Numbering continues from 0018. Titles may merge or split as the work shows.

| # | Decision | Milestone |
|---|---|---|
| 0019 | How the v1 brief maps onto the requirement IDs (new IDs, conflicts C1 to C18) | M0 |
| 0020 | Feature flags for unfinished features | M0 |
| 0021 | Upgrade testing from v0.1 and v0.5 databases | M0 |
| 0022 | Domain events and the transactional outbox | M1 |
| 0023 | Audit log: append-only enforcement, database logins, anonymisation | M1 |
| 0024 | Items: one model for guides and pages (folders, grants, trash, comments, sharing) | M2 |
| 0025 | Permission model: roles, grants, teams, inheritance, Restricted folders, guests, no deny rules | M2 |
| 0026 | Folder storage: parent ID with materialised path (vs closure table) | M2 |
| 0027 | Content-addressed images, media URLs with an item context, reference counting | M3 |
| 0028 | Responsive renditions | M3 |
| 0029 | Localisation: resources, the JavaScript bundle, culture and time zone, translation workflow | M4 |
| 0030 | Theming and colour modes | M4 |
| 0031 | Trash, retention and purge | M5 |
| 0032 | Bulk actions as jobs with live progress | M5 |
| 0033 | Sections and callouts in the step model | M5 |
| 0034 | Workspace URLs and several workspaces per person | M6 |
| 0035 | Deactivating users and reassigning content | M6 |
| 0036 | Two-factor authentication and generic OpenID Connect providers | M7 |
| 0037 | Personal access tokens and API keys | M7 |
| 0038 | Server-side sessions | M7 |
| 0039 | Entra certificate credentials and secret-expiry warnings | M7 |
| 0040 | Comments, mentions and Markdown-lite | M8 |
| 0041 | Notifications, preferences and email digests (scheduled jobs) | M8 |
| 0042 | Redaction pipeline: OCR engine, detectors, text masking | M9 |
| 0043 | Originals policy and what editors see | M9 |
| 0044 | Administration: audit log, dashboard, sharing policies, GDPR export and erasure | M10 |
| 0045 | Recording API v1.1: client step IDs, chunked uploads, offline queue | M11 |
| 0046 | Extension capture in frames, Shadow DOM and several tabs; site lists | M11 |
| 0047 | Strict mode and managed extension configuration | M11 |
| 0048 | Firefox build and reproducible builds | M11 |
| 0049 | Extension side panel and how relevant guides are found | M11 |
| 0050 | Azure Blob storage and storage migration | M12 |
| 0051 | Backup and restore vs workspace export (formats) | M12 |
| 0052 | Windows Server / IIS deployment | M12 |
| 0053 | OpenTelemetry | M12 |
| 0054 | Air-gapped operation and its test | M12 |
| 0055 | Annotation model and the shared renderer | M14 |
| 0056 | Editor command stack (undo/redo) | M14 |
| 0057 | Versions: snapshots in the open format, diffs | M15 |
| 0058 | Approvals and published versions | M15 |
| 0059 | Pages: blocks, live references, templates, video | M16 |
| 0060 | Share-link passwords, expiry, embeds and viewer modes | M17 |
| 0061 | HTML and Word exports; a warm Chromium (supersedes part of 0017) | M17 |
| 0062 | AI providers, prompts, structured output, redaction guarantee, limits | M18 |
| 0063 | Analytics events, privacy modes and roll-ups | M19 |
| 0064 | Public API, OpenAPI UI and versioning policy | M20 |
| 0065 | Webhooks: signing, retries, SSRF defence | M20 |
| 0066 | Branding and colour contrast | M21 |
| 0067 | Accessibility testing | M21 |
| 0068 | Desktop recorder architecture | M22 |
| 0069 | Desktop installer (MSIX) and enterprise policy | M22 |
| 0070 | Search at 100,000 guides | M23 |
| 0071 | Contributor sign-off (DCO or CLA) | M23 |
| 0072 | Dependency scanning and SBOM | M23 |
| 0073 | Hardening to OWASP ASVS 5.0 level 2 | M23 |

### Libraries

From the brief's table, each licence is checked again before it is added and recorded in `THIRD-PARTY-NOTICES.md`:
jsTree, Chart.js, DiffPlex, SkiaSharp (already used), Tesseract wrapper and `tessdata`, QRCoder,
Microsoft.Extensions.AI with the OpenAI, Azure OpenAI and Anthropic packages, Azure.Storage.Blobs and Azure.Identity
(already used), OpenTelemetry, CycloneDX, axe-core for Playwright, CsWin32, Duende.IdentityModel.OidcClient,
DevExpress (desktop only). The Open XML SDK is in section 29 of the requirements.

Not in the brief's table, needed or useful (question Q10): an OpenAPI UI (Scalar.AspNetCore or Swashbuckle's UI),
System.CommandLine for the `nabu` commands, Markdig (or a small hand-written parser) for Markdown-lite comments,
Testcontainers' Keycloak and Azurite modules (tests only), Mozilla's `web-ext` (Firefox build and lint, build only)
and an OFL-licensed font bundled for annotation text labels so the editor and the server draw text alike.

---

## 6. Risks

| Risk | Effect | Mitigation |
|---|---|---|
| The desktop recorder needs Windows and a DevExpress licence; this development environment is Linux without either. | M22 code cannot be compiled or tested here. | A `windows-latest` workflow with the DevExpress feed and licence in repository secrets (Q11); the recorder's logic (event queue, coordinate maths, redaction, upload) goes in a library with no WPF or DevExpress dependency, tested on any OS. |
| The `Tesseract` .NET wrapper ships native binaries for Windows; on Linux it expects specific `libtesseract` and Leptonica versions. | OCR may not load in the Docker image. | Prove it in the image at the start of M9. Fallback: run the `tesseract` command-line program from the image's packages (Apache-2.0) and read its TSV word boxes (Q12). |
| Scope: 135 items in 24 milestones. | Many sessions; each milestone ends with tests, docs, a commit and a pull request. | Feature flags keep `main` releasable between milestones. |
| The 100,000-guide test needs about 2 million steps. | Slow to seed in CI. | A scheduled or manual workflow, not every push; seeding by bulk insert. |
| The Ollama acceptance test downloads a model. | Slow, needs network at CI time. | A small model in a scheduled job; pull-request CI uses the recording fake provider. |
| Store submissions and code signing need accounts and certificates only the maintainer has. | OSS-08 and DSK-10 can be prepared but not finished by me. | CI produces unsigned, store-ready packages and signs when secrets exist; a checklist covers the manual steps. |

---

## 7. Questions for the maintainer

Q1 to Q15 are answered; the decisions are in section 8. Q16 is open.

| # | Question | Recommendation | Needed by |
|---|---|---|---|
| Q1 | **Role defaults.** What does each role get on items in unrestricted folders, and do Owners and Admins pass Restricted folders? Should roles still cap grants (a Viewer with an Edit grant cannot edit)? | Owner and Admin: Manage everywhere, Restricted included (today's behaviour; also needed for reassignment, GDPR erasure and support). Editor: View, plus creating items in the folder; Edit comes from grants (the v0.5 acceptance test "giving a team Edit on a folder lets its members edit" implies Edit is not the default). Viewer: View. Guest: nothing. Caps stay: Viewers and Guests reach at most Comment. Existing guides move to their owner's personal space, so nothing becomes visible to anyone new. | M2 |
| Q2 | **Originals and editors (PRV-07).** Accept the model in D4 (editors work on a redacted base; pending redactions can be removed until the review ends; then flattened)? And the default policy for new workspaces? | Accept D4. Default "keep the original, Admins only" for new and upgraded workspaces; "keep no original" is a deliberate choice an admin makes. | M3 (key design), M9 |
| Q3 | **One renderer for annotations.** (a) One JavaScript canvas module: the editor runs it, and the server runs it in the warm Chromium to make reader images. Chromium then becomes required for any server that shows images, where today it is needed only for PDF. (b) One documented layer format drawn by two small renderers (JavaScript in the editor, Skia on the server) with a bundled font, kept identical by shared golden-image tests in CI. | (b): no new hard runtime dependency, faster background rendering, and "always match" is enforced by tests. (a) if you want one implementation at any cost. | M14 |
| Q4 | **Audit log enforcement.** Run the app under its own least-privileged database login (denied UPDATE and DELETE on the audit table), with migrations under an owner login? This changes Compose, the IIS script and existing installs (they keep working on `sa`, with a warning, until switched). | Yes, plus a trigger as a second line. Names and emails in an updatable actors table, and IP addresses in an updatable side table, so GDPR erasure never touches an audit row. | M1 |
| Q5 | **Upgrade baseline.** Tag `2b11f4c` as `v0.1.0`, so the upgrade CI job can build that exact version and seed a v0.1 database with it? | Yes (or tell me another commit). | M0 |
| Q6 | **Second language** for L10N-01. | One you can get reviewed by a native speaker. German is a good stress test for layout (long words). | M21 (plumbing in M4 needs only English) |
| Q7 | **Docs site tool.** DocFX (MIT, .NET Foundation, builds offline, API reference from the code) or Material for MkDocs (MIT; its team announced in late 2025 that it is moving to maintenance in favour of a new tool, Zensical; to be re-checked). | DocFX. | M23 |
| Q8 | **MSI toolset.** WiX v4 and later are MS-RL; from v6 FireGiant's Open Source Maintenance Fee applies to some users of the released binaries. Options: WiX with the fee if it applies to you; WiX 3.14 (end of life); or MSIX only, deployed by Intune or a GPO script, with the MSI dropped from DSK-10. I will re-check the current terms before you decide. | Decide after reading the current WiX terms; MSIX-only is the fallback. | M22 |
| Q9 | **DCO or CLA.** | DCO (a `Signed-off-by` check on pull requests), unless you plan to sell Nabu under another licence, which needs a CLA. | M23 |
| Q10 | **Libraries outside the brief's table:** an OpenAPI UI (Scalar.AspNetCore or Swashbuckle's UI, MIT, served locally), System.CommandLine (MIT) for `nabu` commands, Markdig (BSD-2-Clause) or a hand-written Markdown-lite parser, Testcontainers Keycloak and Azurite modules (MIT, tests only), `web-ext` (MPL-2.0, Firefox build tool), and one OFL font for annotation labels. | Approve all; Markdig only if you prefer it to about 150 lines of own parser. | M7 onwards |
| Q11 | **Windows build and signing.** Can the repository have the DevExpress NuGet feed and licence key as secrets, a code-signing certificate for MSIX/MSI, and later the store developer accounts (Chrome, Edge, Firefox)? | Needed for M22 and OSS-08; without them CI builds unsigned packages and skips the recorder. | M22, M23 |
| Q12 | **OCR fallback.** If the Tesseract .NET wrapper does not load reliably on Linux, may OCR call the `tesseract` command-line program installed in the image instead (no new .NET dependency)? | Yes. | M9 |
| Q13 | **AI client libraries (asked 2026-12-08).** M18 needs Microsoft.Extensions.AI (MIT) with the OpenAI (MIT), Azure OpenAI (MIT) and Anthropic client packages. They send prompts, step text and redacted screenshots to the provider an admin configures (off by default; with Ollama or LM Studio nothing leaves your network). The brief asks for a decision before adding a dependency that sends data outside the server. | Approve, with AI off until an admin chooses a provider, and a test that only redacted images ever reach it (AI-08). | M18 |
| Q14 | **Breached and common passwords (asked 2026-12-08).** ASVS 6.2.12 asks that new passwords be checked against breached ones, and 6.2.4 against at least the 3,000 most common. (a) Have I Been Pwned's range API: Nabu would send the first five characters of the SHA-1 of a new password (k-anonymity; the password never leaves), which is data leaving the server. (b) Ship a list: the usable public lists (the "ten million passwords" corpus and SecLists or zxcvbn's lists drawn from it) come with a public-domain dedication or CC BY-SA terms, not an OSI licence. (c) Leave both to operators (`Identity:Password:BlockListPath`), as now. | (a) as an operator setting, off by default, and (b) the 17,950 passwords of 8 or more characters from zxcvbn-ts (an MIT package whose data keeps its public-domain dedication), if you accept that dedication. | M23 or v1.1 |
| Q15 | **Time frames for fixing vulnerable dependencies (asked 2026-12-08).** ASVS 15.1.1 asks for documented time frames. `SECURITY.md` now says: critical 7 days, high 14 days, medium 30 days or the next release, low the next release. | Confirm, or give the time frames you can keep. | M23 |
| Q16 | **The AGPL and DevExpress (asked 2026-12-09).** Nabu is AGPL-3.0-only, and the released desktop recorder includes DevExpress WPF (DSK-14), which is not open source. Distributing the two combined needs the copyright holders' additional permission (AGPL section 7), for example a linking exception for DevExpress in `LICENSE` and the recorder's files, or another licence for the recorder. Contributors' code is covered only if they agree to it, which ties in with OSS-10 (Q9). | Add a linking exception for the DevExpress components to the recorder now, while the maintainer holds all of its copyright, and decide on a DCO or CLA before outside contributions to `desktop/`. | Before the first recorder release |
| Q17 | **Admins and Owners' sign-ins (asked 2026-12-10).** SEC-12 says Admins can revoke any user's sessions. Nabu follows the rule of every member change (ADR 0075): an Admin signs out any member but an Owner, and Owners sign out anyone. Should an Admin also be able to end an Owner's sign-ins? | Keep it: an Admin who could sign Owners out could lock them out of the workspace. | M26 |
| Q18 | **Who reads failed sign-ins that match no account (asked 2026-12-10).** They belong to no workspace (ADR 0084). Nabu shows them to the Owners of the server's only workspace, or of the one named in `Audit:ServerWorkspace`; on a server with several workspaces and none named, nobody sees them. | Keep it, so one organisation never sees another's visitors; the operator names a workspace when they want them. | M26 |
| Q19 | **Scanning the Docker image (asked 2026-12-10).** NFR-12's scan covers NuGet, npm and `wwwroot/lib`. The image's operating-system packages (Debian's, Chromium, Tesseract) are in its SBOM and kept current by Dependabot and each build, but nothing checks them for advisories. Scanning them needs a new CI tool, Grype or Trivy (both Apache-2.0), run on the built image and failing on high or critical advisories that have a fix. Add one? | Yes, Grype in the Docker image workflow, against the SBOM it already makes (ADR 0072, amended). | M27 |

---

## 8. Decisions (2026-12-07)

| # | Decision | Effect on the plan |
|---|---|---|
| Q1 | The recommended role defaults: Owners and Admins Manage everywhere, Restricted folders included; Editors View plus create, Edit through grants; Viewers View; Guests nothing; Viewers and Guests capped at Comment; existing guides move to their owner's personal space. | M2 as planned (ADR 0025). |
| Q2 | Originals are kept, visible to Admins only. The D4 model applies: editors work on the redacted image; pending redactions can be removed until the review ends. "Keep the original, Admins only" is the default for new and upgraded workspaces. "Keep no original" stays available as a workspace setting, because PRV-07 and the v0.5 acceptance criterion 5 require it. | M3 and M9 (ADR 0043). |
| Q3 | One layer format, two renderers (JavaScript in the editor, Skia on the server), a bundled OFL font, and shared golden-image tests in CI. Chromium stays optional (PDF only). | M14 (ADR 0055). |
| Q4 | The audit log has its own database, which the running app cannot modify (D10). | M1 (ADR 0023); Compose, the IIS script and `upgrading.md` gain a provisioning step. |
| Q5 | `2b11f4c` is the v0.1 baseline. The upgrade job pins that commit. It is not tagged: pushing a `v0.1.0` tag starts the Release and Docker image workflows (a GitHub release and a published image), which is the maintainer's call. | M0 (ADR 0021). |
| Q6 | No second language for now. All strings still move to resources (L10N-01 plumbing), and a test-only pseudo-locale proves that every string is translatable. | L10N-01 stays open; v1.0 acceptance criterion 11 is met only for English and the pseudo-locale. |
| Q7 | No documentation site for now. | OSS-07 deferred; docs stay Markdown in `docs/`. |
| Q8 | No WiX. | DSK-10 ships MSIX with `.appinstaller` auto-update only. DSK-11 settings come from the policy registry key (set by Intune or Group Policy) rather than MSI properties. v1.0 acceptance criterion 2 ("a silent MSI install with `SERVERURL`") is replaced by a silent MSIX install with policy settings. |
| Q9 | Neither a DCO nor a CLA for now. | OSS-10 stays open; `CONTRIBUTING.md` asks for no sign-off. |
| Q10 | All the listed libraries are approved (licences re-checked when added). | |
| Q11 | Yes. Instructions for the repository secrets (DevExpress feed and licence, code-signing certificate, store accounts) go in `docs/`. | `docs/ci-secrets.md` in M0. |
| Q12 | If the Tesseract wrapper does not load reliably on Linux, OCR uses the `tesseract` command-line program. | M9. |
| Q13 | Approved: Microsoft.Extensions.AI with the OpenAI, Azure OpenAI and Anthropic clients, with AI off on the server and in every workspace until an admin turns it on. | M18 (ADR 0062). |
| Q14 | (a): the Have I Been Pwned check as an operator setting, off by default. No password list is shipped. | ASVS 6.2.12 is met when the operator turns the check on; 6.2.4 stays partly met (operators load a list with `Identity:Password:BlockListPath`). |
| Q15 | Confirmed as written: critical 7 days, high 14 days, medium 30 days or the next release, low the next release. | ASVS 15.1.1 met (`SECURITY.md`). |

---

## 9. Progress

Updated at the end of each milestone. Feature checkboxes in the requirements document are ticked only when an item is
finished end to end (including its UI); most v0.5 items span several milestones.

| Milestone | State | What landed |
|---|---|---|
| M0 | Done | Upgrade harness with a v0.1 baseline made by the v0.1 code, CI job (DEP-13, ADR 0021); feature flags (ADR 0020); requirements 0.4 (ADR 0019); CI secrets guide |
| M1 | Done | Domain events and the transactional outbox (ADR 0022); the audit log in its own database that the app cannot change, `db provision`, Compose `provision` service (ADM-04 storage, ADR 0023) |
| M2 | Done | `IPermissionService` used by every guide route, page, library and search query, image URL, share link and export (WP-1.1); folders with paths and Restricted boundaries, grants, teams, the Guest role (data model for LIB-03, USR-05 to USR-07); personal spaces and the shares-to-grants upgrade; permission matrix test (ADRs 0024 to 0026) |
| M3 | Done | Step images stored once under `sha256/{hash}.webp` and shared by copies, registered before use and deleted only under a lock a day after nothing shows them; media URLs name the guide they serve (`ctx`); resumable re-key job for v0.1 images (the first job that re-queues itself with a cursor, the NFR-08 pattern for long work), checked by the upgrade test; renditions stored by what they show at 400/800/1280/1920 px and full size, with `srcset` in the viewer, share-link viewer and library (GEN-07, NFR-04, ADRs 0027 and 0028). Also fixed the end-to-end test seeds broken by M2 (guides need a folder). |
| M4 | Done | Every text through `IStringLocalizer` with the English text as the key: pages, page models, endpoints, services, emails, exports, Identity, model binding and validation messages (498 server strings), and scripts through `nabu.t()` from a cached `/i18n/{culture}.js` (105 strings); languages are discovered from satellite assemblies; `ResourceFilesTests` keeps the English `.resx` exact and `ScriptTextTests` finds text outside `t()`; `PseudoLocaleTests` crawls every page in a test-only pseudo-language with zero findings (L10N-01 plumbing). Dates and numbers in each person's culture and time zone in pages, scripts, emails (recipient's culture; an invitation in the inviter's, naming the zone) and exports (requester's language) (L10N-06). Colour modes: light, dark or match device from the user menu, applied before painting; existing accounts keep light (BRD-06). ADRs 0029 and 0030. |
| M5 | Done | Trash (LIB-08, ADR 0031): one entry per deletion (a guide, or a folder with everything in it), a check constraint tying `DeletedUtc` to the entry, restore that never widens access (into the restorer's personal space when the folder is in the trash), "Delete forever", retention per workspace and a purge task replacing the guide purge of the storage clean-up; guides deleted before the upgrade appear in the trash. Folder commands (LIB-03, ADR 0026 amended): create (the creator gets Manage), rename, move with the subtree's paths and boundaries rewritten, Restricted on and off, moving guides; a tree lock per workspace; folder IDOR suite. Tags (editors make them by typing, admins rename and delete them), favourites, the four statuses with archived guides left out by default (LIB-04, LIB-07, LIB-10). The library page: a jsTree folder tree (keyboard, dragging folders and guides), folder view with breadcrumb and folder menu, favourites view, filters and order in the query string refreshed in place (LIB-05; LIB-06 without "most viewed", which needs ANL-01). Bulk actions on up to 500 guides as a resumable job with per-guide checks at processing time, live progress over `/hubs/bulk-actions` and a report of skipped guides; move, tag, delete, share or unshare a person, export one zip (LIB-09, ADR 0032). Auto zoom and section headings at generation, headings renamed and removed in the editor, guide file schema 2 (GEN-05, GEN-06, EDT-08 partly, ADR 0033). Two helpers built sections and the bulk-action back end on branches that were reviewed and merged. |
| M6 | Done | Tag colours and a date range in the library filters (LIB-04, LIB-05). Teams page for admins (USR-05); access to folders and guides for people and teams at View, Comment, Edit or Manage, from the guide share dialog and a new folder share dialog that shows what is inherited from the folders above, capped by role, audited, both IDOR suites extended (USR-06, ADR 0025 amended); Guests invited like anyone else and limited to a "Shared with you" library with no folder tree, member list or search beyond it (USR-07). Deactivation (USR-08, ADR 0035): a deactivated membership counts as none everywhere (an EF Core named query filter), the person's guides, personal space and the access that comes with them go to a chosen editor or above in one transaction, and their account, sessions and extension tokens end with their last membership; reactivation; audited. Workspace addresses (USR-11, ADR 0034): library and admin pages under `/w/{slug}` with permanent slugs given from names (backfilled at start, safe with several servers), old addresses redirected (405 for stale form posts), links that keep the page's workspace, the workspace header on API calls from pages, and a navbar switcher. Two helpers built USR-08 and USR-11 on branches that were reviewed and merged. |
| M7 | Done | Certificates instead of the client secret for the Entra app registration, for sign-in (a client assertion signed by the certificate) and Graph email, from a PFX file or the Windows store (SEC-19); owners and admins warned from 30 days before the secret or certificate expires, and emailed daily from 7 days before (ADM-11, ADR 0039). Two-factor sign-in with an authenticator app, which a workspace or the server can require of everyone who signs in with a password, and an operator command for lost phones (SEC-03); sign-in with other OpenID Connect providers, tested against Keycloak (SEC-04); password pages that do not exist without local accounts (SEC-18); ADR 0036 and `docs/sign-in.md`. Server-side sessions listed and ended from any browser (SEC-12, ADR 0038); personal access tokens and workspace API keys with scopes, one workspace per token and service accounts for keys (SEC-08, ADR 0037); per-token API limits and per-account reset email limits (SEC-11). |
| M8 | Done | Comments on a guide or one of its steps, in threads one level deep, with Markdown-lite rendered and sanitised by Nabu's own renderer, edited by their author, deleted by their author or someone who manages the guide (audited), and threads resolved and reopened (COL-01, COL-03, ADR 0040); @mentions offered from the people who can see the guide, never giving access, with a warning for members who cannot see it (COL-02, C9). A bell in the navbar kept up to date over SignalR, a notifications page, and email at once or in a daily digest at each person's local hour, chosen per type (COL-06, NFR-08, ADR 0041); transferring a guide to another editor, with the previous owner keeping Edit and a guide in their personal space moving to the new owner's (COL-05). |
| M9 | Done | Sensitive data found by strict detectors (checksums for cards, IBANs and national IDs) in step text and, with Tesseract on the server, in screenshots; blurred as detected regions before a guide is saved, and masked in recorded steps' text (PRV-03, PRV-06, PRV-10, ADR 0042). Editors work on images with everything blurred drawn in; only Owners and Admins open the stored screenshot, audited; detected regions are kept or removed in the image editor, and Finish review, publishing or the review time flattens them, keeping the original for owners and admins or not at all (PRV-07, ADR 0043). The Redaction page: detectors, formats, the originals policy, review time, custom rules and a tester (PRV-05 patterns; selectors wait for the extension in M11). |
| M10 | Done | The workspace's audit log for Owners and Admins, with its members' sign-ins, filtered by dates, person and kind of event, downloaded as CSV that cannot run formulas, and read by security tools with the new `audit:read` scope (ADM-04); a dashboard of members, guides, screenshot storage and recent activity (ADM-01); workspace switches for links that anyone can open and for guests, which keep what there was and restore it (ADM-03); people download their data, and their data is erased by themselves, by the owner of the workspace they were deactivated in, or by the operator, anonymising the account that guides and the audit log refer to (ADM-09); the admin pages in one Administration menu; ADR 0044. |
| M11 | Done | M11a: recording API v1.1 with the client's ids for recordings and steps, explicit order and screenshots in resumable chunks; an offline queue in the extension that keeps recordings until the server has them and retries; following tabs and windows; key presses, tab switches and screenshots on request as steps (never a key in a password field); hotkeys, a countdown and an indicator kept out of screenshots (CAP-09, CAP-11, CAP-12, CAP-13, CAP-26, NFR-06, NFR-07, ADR 0045). Built by a helper on a branch that was reviewed and merged. M11b: recording in frames and open Shadow DOM (CAP-14, CAP-15, ADR 0046); blocked and allowed sites from the workspace, the person and the organisation (CAP-16); the workspace's recording policy, selector rules and strict mode, which blurs sensitive data on the computer before upload, proved with OCR on the uploaded bytes (PRV-04, PRV-05, ADR 0047); managed configuration for Chrome, Edge and Firefox (ADM-08); a Firefox package with reproducible builds (CAP-19, ADR 0048); the side panel with guides for the current site and search (GUI-01, GUI-02, ADR 0049). Also built by a helper on a branch, reviewed and merged; `web-ext` lint waits for a decision on its CC0 data packages. |
| M12 | Done | Azure Blob storage with the server's identity or a connection string, and `storage migrate` with a hash check (DEP-06, ADR 0050); `backup` and `restore` of both databases and every file (DEP-09); workspace export and import, people matched by confirmed email, the file checked as untrusted (EXP-08, ADR 0051); OpenTelemetry, off until switched on, with no secrets in paths (DEP-10, ADR 0053); one PowerShell script that installs and upgrades on Windows Server with IIS, with no database password, and a Windows CI workflow (DEP-02, ADR 0052); preparing a Linux host and nightly backups (DEP-03); a CI job that runs the Compose install on networks with no route out (DEP-12, ADR 0054); `upgrading.md` covers v0.5 (DEP-13). Acceptance checks: every feature that keeps files works on Azure, and a backup restores onto a fresh install. |
| M13 | Done (tag waits for the maintainer) | The v0.5 acceptance criteria mapped to their tests in `docs/release-checklist.md`, with one new end-to-end test for criterion 10 (the network cut halfway through an upload and restored); criterion 11 is end to end in Chromium and, for the full flow, in Firefox (Edge, and frames, Shadow DOM, tabs, hotkeys and site lists in Firefox, by the shared code's unit tests); version 0.5.0 everywhere (`eng/changelog.py --check-version`); release notes in `CHANGELOG.md` (dated on release day). |
| M14 | Done | Annotations as layers of the step's view (version 2): arrows, rectangles, ellipses, lines, freehand strokes, text labels, numbered badges and spotlights, in a palette of seven colours and two high-contrast presets with a halo, in three sizes (IMG-04, IMG-05, IMG-06, A11Y-04; IMG-07 waits for the branding settings of M21). One style in C#, sent to the editor; two painters, SkiaSharp on the server and the canvas in the browser, kept identical by a golden image and an end-to-end pixel comparison; Inter Bold shipped with Nabu (ADR 0055). Undo and redo of text edits, moves, deletes, added steps and image changes, replayed through the API and saved like any change; keyboard shortcuts with a list behind `?`, and the arrow keys in the image editor (EDT-06, EDT-13, ADR 0056). Callouts (tip, note, warning, danger) as rows between steps, shown as labelled notes on the page, in the PDF, the Markdown and the guide file (EDT-07); headings added from the editor and moved alone or with their steps (EDT-08). Steps merged with the next or split at the cursor (EDT-09); a new screenshot through the browser's screen sharing, by upload or paste, or none (EDT-10); steps copied from another readable guide of the workspace, with what was blurred drawn in (EDT-11, ADR 0043 amended). IMG-07 keeps a fixed palette until the branding settings of M21. |
| M15 | Done | Versions (EDT-12, ADR 0057): kept after ten quiet minutes of editing, before the first change of a guide that has none, by name, and around a restore; thinned out with age (named and restore versions stay). Snapshots are compressed JSON; screenshots are shared with the guide, kept alive by the versions that show them, and never copied. Compared row by row (matched by id, moves found) and word by word with DiffPlex, with the screenshots that changed side by side; restored in one transaction, deleted and purged rows included, with a version of the guide as it was and one of the result. Blurs drawn in stay drawn in: a screenshot flattened since is no longer shown or kept by any version of the guide, nor brought back. History panel in the editor; API under `/api/v1/guides/{id}/versions`. Approvals (COL-04, ADR 0058): a folder requires 0 to 10 approvals (the most of it and the folders above); people who can edit send the guide as it is, with blurs drawn in, to reviewers who can edit it; the approval that reaches the count publishes that version, while readers (viewers, share links, their exports and library) keep the version approved last, or nothing before the first; one request for changes closes a review; notifications and audit; guides readers could see keep what they saw when a folder starts to require approvals; `Features:Approvals` removed. |
| M16 | Done | Pages (PAG-01 to PAG-05, ADR 0059): items like guides, in folders with the guides' permissions, trash, audit, IDOR suite, deactivation hand-over and personal-data rules. Blocks of headings, sanitised rich text, guides shown live as each reader may read them (the published version in approvals folders, a note naming nothing for a guide someone cannot see, C11), YouTube (nocookie) and Vimeo (dnt) players that load only when the reader presses play, MP4 uploads with range requests, images encoded again and files only ever downloaded, all served from the page's own addresses; a table of contents of headings and guides; six templates in the person's language; an editor that saves each change with per-block row versions (the rich-text boxes now shared with the guide editor); "New page" and the pages of each view in the library; workspace files at schema version 2 with pages. Videos up to 90 MB, `web.config` and the Nginx guide at 100 MB; `Features:Pages` removed. |
| M17 | Done | Share links with a password (hashed; a sealed cookie per unlocked link; wrong guesses counted per link) and a last day; admins turn off every link, or every link anyone can open (SHR-04, SHR-05, SHR-11); `/embed/{token}` framed only by the sites admins list; all steps, step by step or text only; printing (SHR-06, SHR-07, SHR-10; ADR 0060). Word (Open XML SDK, checked against the schema) and HTML (one file holding its images) exports; the workspace's logo, colour (numbers kept readable at 4.5:1) and footer text on PDF, Word and HTML; one Chromium kept running, a context per export, and the stored WebP images used as they are: a 50-step guide of full-HD screenshots in 4 s, measured by a test (EXP-03, EXP-04, BRD-02, NFR-05; ADR 0061). The workspace file carries the branding and the embed sites. |
| M18 | Done | AI (AI-01 to AI-08, ADR 0062), off on the server and in every workspace until turned on: OpenAI-compatible endpoints (OpenAI, Ollama, LM Studio, vLLM), Azure OpenAI and Anthropic through Microsoft.Extensions.AI (Q13), the server's provider or a workspace's own when the server allows it, keys encrypted; suggestions for step text, a guide's title, description and summary, tips, warnings and prerequisites, shown word by word and applied only when accepted, after a version is kept; names for controls marked "label unknown" read from a flattened crop of the screenshot; a draft page made from up to 10 guides, a template's outline and an instruction, ending with the guides as live blocks (AI-06); a monthly token allowance per workspace, every call logged and in the person's data download; only masked text and flattened screenshots ever sent, proved by a fake provider that records every request; with AI off no control, page, route or client exists (`AiOffTests`); answers in the guide's or the person's language (L10N-03); prompts as versioned files, replaceable per server or workspace. |
| M19 | Done | Analytics (ANL-01, ANL-02, ANL-03, ANL-06; ADR 0063): readings counted on the server when a guide's page is served, without the owner, repeats, robots or prefetches; readers told apart a day at a time by a keyed hash under a salt deleted after its day; anonymous by default, named or off per workspace, applied to what was recorded before; daily counts kept with the guide, single readings for 90 days; a guide's report (Chart.js, with the figures as a table), the workspace's most and least read guides, the API, and "Most viewed" in the library (LIB-06); readings in people's data and erased with them. |
| M20 | Done | The people of a workspace in the API (members with roles, deactivation and reactivation, invitations, teams; Owners and Admins, `workspace:admin`), an API reference at `/developers/api` drawn by Swagger UI from the server's own document, and a versioning policy: version 1 only grows, `apiMinorVersion` 3, deprecated calls marked in the document and answering with `Deprecation` and `Link` headers, the v0.1 `/shares` calls the first (EXT-01, EXT-02; ADR 0064, `docs/api.md`). Webhooks (EXT-03, INT-08; ADR 0065): the five events, steps announced with the automatic version after ten quiet minutes, Standard Webhooks signatures with a key shown once and a day of overlap when it changes, eight tries in 24 hours then a log with "send again", tests limited to 10 per person in 10 minutes (SEC-11's `webhook-test`), public addresses only unless the operator lists a host, checked on the address connected to, no proxy and no redirects; deliveries on workers of their own (job lanes, NFR-08), so a slow receiver holds up nothing else. |
| M21 | Done | Branding (BRD-01, BRD-04, IMG-07; ADR 0066): the workspace's logo in the navigation bar and its colour on the app's pages, share links and embeds, from a same-origin sheet per colour cached for a year and made readable in light and dark mode (4.5:1); "Made with Nabu" under shared guides, a setting, with the source code link kept (AGPL); the brand colour first in the annotation palette; migration `WorkspaceCredit`. Step text and guide titles in the language of the person who recorded (L10N-03 templates; ADR 0029 amended): one template per sentence in the shared resource, generated in the recorder's profile culture, key names translated, a broken translation falling back to English, proved with the pseudo-language standing in for a translation; the AI part waits for M18. Accessibility (A11Y-01, A11Y-02, A11Y-03, A11Y-06; ADR 0067): axe-core's WCAG 2.2 AA rules on every page signed in and out, in light and dark mode, with dialogs and panels open (`Deque.AxeCore.Playwright`, tests only), which found dark-mode contrast in Bootstrap's outline buttons and coloured links, now fixed; the image editor by keyboard (Tab selects, Alt and the arrows resize, announced) and a keyboard-only end-to-end test, which found the step-by-step viewer moving Tab's start into the guide, now fixed; alt text from the step's text in the viewer, the editor and every export; reduced motion in the folder tree and sortable lists, tested. |
| M22 | Done (UI tests to be confirmed on Windows) | The Windows desktop recorder (DSK-01 to DSK-07, DSK-10, DSK-11, DSK-14, CAP-13; ADRs 0068 and 0069) in its own solution (OSS-13): low-level hooks posting to a queue, UI Automation names after the screenshot, the monitor, window or region captured with Windows.Graphics.Capture, Per-Monitor V2 coordinates, its own windows left out of every capture, excluded apps (password managers by default), redaction on the computer, the offline queue and the v1.1 recording API, a DevExpress WPF tray app, MSIX with `.appinstaller` updates (no MSI, Q8), Group Policy and Intune settings through an ADMX template. The core and the Windows layer build and test without DevExpress, on Linux too; the UI tests run on the Windows runner and report without failing the job until they have been green for a while. See Q16 on the licence. |
| M23 | Done | Dependency scanning and SBOMs (NFR-12, ADR 0072): Dependabot for NuGet, npm, Actions and Docker; every dependency checked against published advisories on every push, every Monday and before each release, the `wwwroot/lib` libraries through OSV, with accepted advisories that carry a reason and a review date (three found and checked in Quill and Fabric.js); CycloneDX SBOMs of the server, the extension and the web libraries on each release, and an SBOM and provenance attestation on the Docker image. Search at 100,000 guides (NFR-03, ADR 0070): a test of 100,000 guides found 1 to 12 seconds where 500 ms was asked; permissions are now worked out per folder, approvals checked only where a folder requires them, every word of a guide kept in one full-text-indexed column by triggers (migration `GuideSearchText`), each searched word looked up once into a temporary table with its own plan, and a page's details read for its 24 guides only: every list and search under 400 ms, for an Owner and for an Editor; the test runs in a workflow of its own. OWASP ASVS 5.0 level 2 (NFR-09, ADR 0073): every level 1 and 2 requirement recorded in `docs/security/asvs-l2.md`; passwords without composition rules but checked against Nabu's word list, keyboard patterns and the person's own name (and an optional operator list), hashed with 210,000 iterations and upgraded at sign-in; recovery codes hashed; sign-ins end after 14 days unused or 30 days in all, in the browser and the extension; every sign-in gets a new session key; ending sessions, creating tokens and changing sign-in methods need a sign-in from the last 15 minutes (with `prompt=login` and the provider's `auth_time`); `user sign-out` for the operator; every cookie prefixed, a year of HSTS, `no-store` by default, `Clear-Site-Data` at sign-out, no TRACE, API calls over plain HTTP refused. |
| M24 | Done (the Windows job to pass in CI) | Closing the gaps found when the brief was checked again on 2026-12-09. Extension: frames registered while recording (CAP-14, ADR 0013), the side panel matching on the address without its query (GUI-01), re-capture refused while recording (EDT-10), "Press Tab" steps for keyboard users, Firefox 161 tested with system access for the test browser only. Security and administration (ADR 0075): link rules for guides and pages, sites of a link's own, the person's data export written to a temporary file and `user export`, "Review all" for blurred areas, "sign out everywhere", automatic accounts from an OpenID Connect provider only for listed domains, the Have I Been Pwned check as an operator setting, off (Q14). Editor (ADR 0077): callouts inside a step's text and Word callouts as shaded tables, collapsible sections, which screenshot a merged step keeps, copied rows remembering where they came from (migration `CopiedStepSources`), a version kept on publishing. Platform: `X-Nabu-Signature` on webhooks, `Sunset` ready for deprecated calls (EXT-02, none sent yet), `storage migrate --from` and a `nabu` command in the image, backup checksums checked before a restore, IIS answering only on 127.0.0.1 or an internal address with `-ProxyMode`, and the install script setting up email, without which Nabu does not start (DEP-02; the Windows job is still to pass in CI), an upgrade test from a v0.5 database (DEP-13), the search test at the 95th percentile of 20 runs over 2,000,000 steps (NFR-03). Pages with the guides' features (ADR 0074): callouts and dividers, guides pinned to a version, external videos switchable off (`Pages:AllowExternalVideos`), workspace templates, tags, favourites, moving, access, bulk actions and paging, status, versions, reviews, comments, ownership transfer, share links and embeds under the same link rules, PDF, Word and HTML exports, webhook events, analytics and image renditions, all through the guides' code, and the permission matrix covering pages. SQL Server 2025 for the Docker install's database image (ADR 0004 amended; a one-way upgrade of the databases, in `upgrading.md`). |
| M25 | Done (the Windows, Edge, air-gapped and Ollama jobs to pass in CI) | A second check of the brief, item by item, on 2026-12-09 and 10. Extension: the side panel finds guides by the host of any step, from a stored computed column (GUI-01, ADR 0076 amended); `lockServerUrl` lets an organisation suggest its server without locking it (ADM-08, ADR 0082). Desktop recorder: a region picked at the start (DSK-03), UI tests across Notepad, excluded apps and the region picker (WP-18), signing out revokes the refresh token (DSK-06), the signed MSIX and `.appinstaller` on each release (DSK-10), and its ASVS record. Editor: paste to replace a screenshot (EDT-10), single-letter keys (EDT-13), undo of status changes and of a replaced screenshot (EDT-06), a version name kept optional, side-by-side text and page version comparisons (EDT-12), a suggested crop around the click (GEN-05). Deployment: Docker secrets as files (`SecretFiles:Path`, ADR 0081), `appsettings.Production.json` and Chromium for IIS (DEP-02), upgrading v0.5 to v1.0, the image's SBOM, the whole end-to-end suite air-gapped (DEP-12) and the extension tests in Edge. Security and administration: exports checked again for the guides a page holds, titles and targets masked (PRV-06), guests limited to "Shared with you" (USR-07), workspace API keys as Admins (SEC-08), access for people and teams in bulk (LIB-09), comments kept as "Deleted user" and a member's data downloaded, deactivated and erased in one go (ADM-09, ADR 0044 amended), live connections closed with the sign-in (ADR 0035 amended). Pages, exports and analytics (ADR 0080): pages found by their blocks' text with full-text search, the published version shown to readers (PAG-03), page files through signed `/media` URLs (PAG-02), external videos off when air-gapped, "Made with Nabu" in exports, print views (SHR-10), dates in the reader's time zone (L10N-06), the viewer's mode counted (ANL-01), analytics fed from the outbox (ADR 0012, 0063 amended), keyset paging with `nextCursor` (NFR-03). Acceptance: criterion 11 in Firefox (`FirefoxRecordingTests`: tabs, a shortcut, the countdown and indicator, frames, Shadow DOM, blocked sites) and the hotkeys unit-tested in one module; criterion 3 with a real Ollama server and a small model (`OllamaTests`, its own CI job). Migrations `StepPageHost`, `ExportEmbeddedGuides`, `PageSearchText`, `BulkAccessChanges`, `GuideViewMode`, `ViewEventId`; the upgrade tests from v0.1 and v0.5 pass. |
| M26 | Done (the Windows jobs to pass in CI) | A third check of the brief, work package by work package, on 2026-12-10. Approvals and pages (ADRs 0058, 0059, 0070 and 0074 amended): asking for changes needs a comment, and readers of folders that require approvals search the version they read, not the draft (COL-04, migration `PublishedSearchTextCol04` and a job that fills it for earlier versions); the table of contents in share links, embeds and exports (PAG-04); pages exported as Markdown (EXP-02); unlisted Vimeo videos (PAG-02). Security and administration (ADR 0084): the scopes as the brief names them, `admin` and page scopes the guide scopes no longer reach, with a data migration so no token loses access (SEC-08, migration `AdminScopeAndPageScopesForGuideTokens`); the trash in the API (LIB-08, `apiMinorVersion` 6); export progress checked against the permission service before each push (WP-1); what others did to a person in their data, without naming who (ADM-09); failed sign-ins that match no account, for the Owners of the server's workspace (ADM-04, `Audit:ServerWorkspace`); wrong link passwords counted per link and address (SHR-04). Each sign-in of the extension or the desktop recorder listed with its browser and address and signed out alone (SEC-12, ADR 0038 amended). Desktop recorder (ADR 0085): the keyboard focus followed and masked password steps (DSK-02), excluded apps blacked out of screenshots (DSK-07), packaged apps named (DSK-01), the tray menu kept out of captures (CAP-13), its texts in a resource file for translators (L10N-01), a silent install script that writes the policy (DSK-11), its packages scanned and its SBOM attached on release (NFR-12). Library: filtered by the desktop app a guide was recorded in (LIB-05, migration `GuideSourceApp`), and its Next link pages by keyset cursor (NFR-03). Editor: a key for each image editor tool (EDT-13). Platform: webhook names that lead only to private addresses refused when saved (EXT-03), Chromium started with the server (NFR-05), `storage migrate` comparing files already in the target (DEP-06), logs exported with their trace (DEP-10), the secrets check covering Compose files and PowerShell scripts, `Microsoft.Bcl.Cryptography` pinned past GHSA-jhxf-6qff-p2jg (NFR-12). The extension's popup, options and side panel pass axe in light and dark mode (A11Y-01). Acceptance: v1.0 criterion 3 checked at the network level with AI off, the server's and a workspace's own prompts reaching the provider (AI-02), v0.5 criterion 4 with all five kinds through the server's OCR, and criterion 9's daily digest through SMTP and Graph. The upgrade tests from v0.1 and v0.5 pass. |
| M27 | Done (the Windows jobs to pass in CI) | A fourth check of the brief, sentence by sentence against the code and its tests, on 2026-12-10. Nothing was missing outright; what was partly done or untested is now done and tested. Failed background work (NFR-08, ADR 0022 amended): jobs carry their workspace (migration `JobWorkspace`), the operator lists and retries failed jobs (`jobs list`, `jobs retry`), Owners and Admins see their workspace's failed work on the dashboard, naming the guide or page it was for, with Try again (audited), a failed guide generation can be tried again for 7 days, and events whose delivery failed for good are delivered again, once each. The extension's own text (L10N-01, ADR 0049 amended): the recording indicator, the badge, the popup's last step and every error are messages for translators, sent from the service worker as message keys, and a test fails on English written into the code. Editor: an end-to-end test presses every key of the shortcuts list (EDT-13), the pixel comparison of the two painters covers all eight kinds of annotation, each compared on its own (IMG-04 to IMG-07), callouts inside a step's text are tested end to end (EDT-07); four bugs found and fixed: Esc while drawing closed the image editor and lost its changes, the focus fell out of the image editor when a focused button turned off (A11Y-02), Ctrl+Z in a text box nobody had typed in emptied it, and a split right after typing used the old cursor (EDT-09). Tests added for what had code but no test: the published version in guide embeds and in pages' links, embeds and exports (COL-04), a workspace's own AI provider only while the server allows it (AI-01, AI-07), structured answers asked for with a JSON schema (AI-02), the Entra certificate from the Windows store by thumbprint and Graph email's signed client assertion (SEC-19; fixed: a store the server cannot open now names the setting instead of failing with the platform's error), the per-request permission cache (WP-1.1), the dashboard's invitations waiting and deactivated members (ADM-01), the popup's pending uploads with Retry now and Discard (CAP-09). CI: the Desktop recorder workflow installs the signed MSIX silently with a policy and checks it (DSK-11, v1.0 criterion 2). The image's operating-system packages are not scanned for advisories (ADR 0072 amended, Q19). |
| M28 | Done (not tried against Azure itself) | Azure SQL Database (section 28.2, C12, ADR 0086): `db provision` finds the engine and, on Azure SQL Database, creates no database (its tier is its price) but stops with the command to make it, creates the login with a password only, and gives a Microsoft Entra identity (`Database:AppLogin`, `Authentication=Active Directory ...`) contained users with the same audit rights; backups on Azure SQL copy the files and record the point in time for Azure's restore, and `restore --files-only` puts the files back after it; `docker-compose.azure-sql.yml` with no SQL Server container, the admin only in provision and tools, its web service checked against `docker-compose.yml`'s in CI; `Install-Nabu.ps1` and `Invoke-NabuCommand.ps1` with SQL authentication (`-SqlAdminCredential`, `-SqlAuthentication SqlPassword`) and Azure's certificate checked. Tests take the Azure paths on SQL Server with the engine faked. |
| M29 | Done (Windows/IIS and the strict tunnel not tried) | Post-quantum ML-KEM (NFR-09, ADR 0087), with .NET 10's built-in `MLKem`, no new package: the Docker image on Ubuntu 26.04 (OpenSSL 3.5), with `--post-quantum-check` and a CI job running the ML-KEM tests there; X25519MLKEM768 TLS from Kestrel and Nginx with OpenSSL 3.5, and the Cloudflare tunnel post-quantum only (`TUNNEL_POST_QUANTUM`); files and the key ring at rest sealed with ML-KEM-768 and the storage key together (NBE2, `Storage:Encryption:MlKemPrivateKeyPath`), older files still read; `nabu keys new-ml-kem`; backups (`Backup:MlKemPublicKeyPath`, the tools service in SQL Server's group to seal its `.bak` files) and workspace files (`--seal-to`) sealed to a public key, opened only with the private key. Not done: re-sealing existing files, signing (ML-DSA). Q: should Dependabot track the .NET base image (a written-out tag and digest instead of the ARG)? |

### Where v1.0 differs from the brief (2026-12-10)

Each of these is a maintainer decision or recorded in an ADR, and the release checklist says how it is checked.

- **No MSI** (Q8, no WiX): the MSIX installs silently and takes its server from policy (DSK-11, ADR 0019).
- **No second language and no docs site** (Q6): every page is checked in a pseudo-language, and the files are ready
  for translators; the documentation is the Markdown in `docs/`.
- **Rendering**: two painters, SkiaSharp on the server and the canvas in the editor, kept identical by a pixel test,
  not one module (ADR 0055). Strict mode blurs in memory before upload rather than with overlays in the page (PRV-04,
  ADR 0047).
- **Privacy**: while a recording waits for review with "keep none", its owner still sees the unblurred screenshot
  (PRV-07, ADR 0043); a page shared by link leaves out the guides its reader cannot open.
- **Share link cookie**: an unlocked link is remembered for 12 hours, for that link only, and the link is checked again
  on every request (SHR-04, ADR 0060).
- **Pages**: no undo in the page editor (EDT-06 is the guide editor's; pages have versions).
- **The desktop recorder** uses the access token only and does not read the ID token, so it does not validate it.
- **Webhook test calls** are sent at once, not through the outbox: they are not events.
- **Extension sign-ins** (SEC-12) show the address the sign-in began from; the extension's token refreshes do not
  update it (ADR 0038 amended).
- **Failed sign-ins that match no account** (ADM-04) go to the Owners of the server's workspace; on a server with
  several workspaces the operator names it in `Audit:ServerWorkspace`, and until then nobody sees them (ADR 0084).
- **The extension's hotkeys** cannot be pressed by browser automation: the commands are unit-tested in one module, and
  the end-to-end tests start the same functions from the popup.
- **The v0.5 database** for the upgrade test is made from the v0.1 baseline taken to v0.5's last migration, as no v0.5
  build was tagged (ADR 0021).
- **Not run here**: the 100,000-guide search (CI's "Performance" workflow), the desktop recorder's UI tests and the
  IIS install (Windows runners), and anything needing the maintainer's accounts (release checklist, manual checks).
  GitHub Actions did not run on this branch: the account's billing stopped every job.
