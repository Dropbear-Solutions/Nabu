# Release checklists

What was checked before each release, how, and what a maintainer still has to do by hand. Automated tests run in CI on
every push (OSS-05).

## v1.0 — Parity

The acceptance criteria of the v1 build brief for v1.0, and the tests that show each one. Checked on 9 December 2026
on the branch of the release pull request: the unit tests, the integration tests of each area and the end-to-end tests
of the editor, accessibility, exports and sharing were run locally, and CI runs everything on every push. Where a
criterion is not met as the brief words it, the row says so and why.

| # | Criterion | Evidence |
|---|---|---|
| 1 | **Desktop recorder:** 10 steps across Notepad, Settings and the WPF test app; correct control names; password values never stored; excluded apps give no screenshots; no recorder window in a screenshot; highlights within ±4 px at 100 %, 150 % and 200 % on two monitors | `RecorderUiTests` on the Windows runner (workflow "Desktop recorder"; a failing UI test fails the job): `WP_18_eleven_steps_across_the_test_app_and_Notepad_are_named_for_their_controls_and_never_keep_the_password` (step kinds, programs, control names, no password in any file), `DSK_07_WP_18_an_excluded_app_is_one_step_with_no_screenshot_and_is_never_looked_into` (excluded in settings and by policy; nothing captured or read), `A_recording_of_the_test_app_describes_its_controls_and_never_keeps_the_password`, `Clicks_land_within_four_pixels_of_the_control_at_every_scale`, the region tests (`DSK_03_…`), `The_recorders_own_windows_are_left_out_of_every_capture`; excluded apps also in the core tests (`RecorderSessionTests.DSK_07_an_excluded_app_becomes_one_used_step_and_is_never_captured_or_read`, `SettingsTests`) and the server's `DesktopRecordingTests`. **Not automated:** the control names in Windows' Settings app (the UI test switches to it as a step, but its window belongs to ApplicationFrameHost and its pages change between Windows builds; by hand, below); 150 %, 200 % and two monitors, which the runner does not have: the run's summary lists them as skipped, and they are run at a Windows computer as "Every scale" in [desktop-recorder.md](desktop-recorder.md#every-scale) describes |
| 2 | **Desktop deployment:** a silent MSI install with `SERVERURL`; policy settings applied and locked; the MSIX updates itself from the `.appinstaller` feed | **No MSI** (maintainer decision Q8, no WiX; ADR 0019): the MSIX installs silently with `Install-NabuRecorder.ps1` (`Add-AppxProvisionedPackage`) or Intune, and the server address comes from policy. When the signing secrets are set, the "Desktop recorder" workflow runs the script against the package it has just signed, with a server, the lock and strict mode, and checks the policy in the registry and the provisioned package (DSK-11). `PolicyTemplateTests` (the ADMX writes what the recorder reads); `SettingsTests` (`The_computers_policy_sets_and_locks_the_server_over_the_persons_choice`, strict mode locked on by policy). The release workflow attaches the signed MSIX and `Nabu.Recorder.appinstaller` to the GitHub release when the DevExpress licence and signing secrets are set, and says so and skips them when they are not (DSK-10, ADR 0082); the `.appinstaller` points at the latest release (or `DESKTOP_UPDATE_BASE_URL`). The update itself is checked by hand (below): it needs two signed releases |
| 3 | **AI:** with Ollama, suggestions appear as diffs and apply only when accepted; with AI off, no AI controls and no AI calls; the token limit stops AI; the recording fake provider proves only redacted images and masked text were sent | `AiTests` (suggestions change nothing until accepted, keep a version first; the monthly limit; only masked text and flattened crops reach the provider, through a fake provider that records every request); `AiOffTests` (no control, page or route, and no AI client is ever made); `The_editor_shows_the_AI_panel_while_AI_is_on`. With Ollama itself: `OllamaTests` (CI job "AI with a real Ollama server"): an `ollama/ollama` container with a small open model (qwen2.5:0.5b), set up as docs/ai.md says, rewords badly written steps; each suggestion comes with its diff, the guide is unchanged until one is accepted, accepting changes that step only after keeping a version, and the call is logged with the tokens Ollama counted. Run locally on 10 December 2026, 3 times, all passed |
| 4 | **Versions:** restoring an older version works and makes a new one; the diff shows text and image changes; versions share images | `GuideVersionTests` (`Restoring_a_version_brings_back_its_rows_and_screenshots_without_copying_them_and_makes_a_new_version`, `Comparing_shows_text_word_by_word_and_what_happened_to_each_row_and_screenshot`); end to end, `EditorTests.Versions_are_saved_compared_word_by_word_and_restored_from_the_history_panel` |
| 5 | **Approvals:** in a folder requiring 2 approvals, viewers keep the published version during review; the second approval publishes | `ApprovalTests` (integration and end to end: `In_a_folder_requiring_two_approvals_readers_keep_the_published_version_until_the_second_approval_publishes_the_new_one`); pages too, through the same review code |
| 6 | **Pages:** two embedded guides, a video and a table of contents; a source guide's change shows on the page; a pinned version does not change | `PageTests` (integration and end to end), including videos from YouTube, Vimeo or an upload that load nothing until asked, and a guide pinned to a version |
| 7 | **Exports:** the HTML export opens offline; the Word export has headings, images, callouts and branding; a 50-step PDF in under 10 seconds | `ExportTests` (`Html_export_is_one_page_that_holds_its_flattened_screenshot_and_runs_nothing`, `Word_export_is_a_valid_document_of_the_guide_with_its_flattened_screenshot`, branded PDF, Word and HTML); `DocumentExportTests` (Word validated against the Open XML schema, callouts as shaded tables); `ExportPerformanceTests` (50 steps, about 4 seconds, timed on its own). Opening the file in Word itself is checked by hand |
| 8 | **Sharing:** a password link, an expiry date, an embed only on the allowed domain, all three viewer modes, the print view and "revoke all" | `LinkProtectionTests` (passwords, lockout, expiry, `Admins_turn_off_every_link_or_every_link_anyone_can_open_in_one_go`); `EmbedAndViewerModeTests` and `EmbedTests` (end to end: a listed site shows the guide, any other site gets nothing; list, one step at a time, text only); `DocumentExportTests.The_print_view_carries_the_logo_and_colour_and_its_pages_the_footer_text`; the Print button opens the PDF's print view for the reader or the link (`EmbedAndViewerModeTests.SHR10_print_opens_the_print_view_the_pdf_is_made_from_for_the_reader_or_the_link_ADR_0080`, and end to end `ExportTests.SHR10_print_opens_the_print_view_the_pdf_is_made_from_which_prints_itself_ADR_0080`) |
| 9 | **Analytics:** views counted; Anonymous stores no user IDs; Off stores nothing | `AnalyticsTests` (integration, unit and end to end), including `Anonymous_analytics_take_names_off_what_was_recorded_and_off_deletes_it_but_keeps_the_counts`; `AnalyticsLimitTests` (the server's ceiling) |
| 10 | **API and webhooks:** a read-scope token cannot write; the OpenAPI document is complete; a webhook arrives signed, is retried after a failure and is refused for a private IP | `ApiTokenTests` (`Every_API_endpoint_declares_the_scope_a_token_needs`, scopes enforced); `PlatformTests.OpenApi_document_describes_the_api`, `ApiReferenceTests`; `WebhookTests` (signed as Standard Webhooks and with `X-Nabu-Signature`, retried for a day, `Webhooks_reach_public_addresses_only_unless_the_operator_allows_the_host`, checked again at delivery) |
| 11 | **Localisation:** switching to the second language translates the interface and the step text; dates in the user's time zone | **No second language yet** (maintainer decision Q6): `PseudoLocaleTests` switch every page to a pseudo-language and find no untranslated text; `TranslationFilesTests` keep the files ready for Weblate or Crowdin (docs/translating.md); `StepTextLanguageTests` (step text in the recording person's language); time zones in `EmailCultureTests` and `ProfileTests` |
| 12 | **Accessibility:** axe-core finds no serious or critical issue on the main pages; the keyboard-only record → edit → share test passes | `AccessibilityTests` (every page, light and dark mode, including the v1.0 ones: the workspace's AI settings, the editor's AI panel with a suggestion and the AI document dialog, with a fake AI provider; templates; a webhook with its delivery log; a page's analytics; and signed out: registration, an invitation, a share link's password page and the first-account page); `KeyboardJourneyTests.Records_edits_and_shares_a_guide_with_the_keyboard_alone` |
| 13 | **Branding:** logo, colours, dark mode and "Powered by" in the app, viewer and exports; a low-contrast colour shows a warning | `BrandingTests` (unit and end to end), `AppBrandingTests` (`BRD_01_the_settings_page_warns_about_a_colour_text_cannot_be_read_in_and_still_saves_it`, "Made with Nabu" turned off), `ColourModeTests`, `ExportTests` (branded exports, "Made with Nabu" in PDF, Word and HTML and gone when turned off), `PageExportTests`, `DocumentExportTests` (`BRD04_exports_say_made_with_nabu_at_their_foot_only_when_the_workspace_says_so_ADR_0080`) |
| 14 | **Performance:** the 100,000-guide search under 500 ms at p95 | `SearchPerformanceTests` in the "Performance" workflow ("Search at 100,000 guides", about 2,000,000 steps, the 95th percentile of 20 runs); run locally at 5,000 and 20,000 guides only |
| 15 | **Air-gapped:** the full E2E suite on a Compose network with no outbound access | CI job "End-to-end tests with no route to the internet", `eng/airgap/run-e2e.sh`: the whole end-to-end suite runs in a test runner image (the tests, the extension, Chromium, Firefox, geckodriver, Tesseract) beside SQL Server on a Compose network with `internal: true`, after the script proves that neither container reaches the internet (ADR 0054). Run locally on 9 December 2026: all 47 tests passed in 22 minutes (the 48th, which takes the README's screenshots, runs only when asked for). Also the CI job "Air-gapped install (no route to the internet)", `eng/airgap/run.sh`: the real image and Compose files through day one (the first account, an API token, a recorded guide read by OCR on the server, a PDF export with the Chromium in the image, an invitation to the local mail server). Not covered, as they need the internet by nature: Microsoft sign-in and Graph email (stand-ins in the integration tests), cloud AI providers (a fake provider), playing YouTube and Vimeo videos (the test answers for YouTube itself) |
| 16 | **Upgrade:** v0.1 and v0.5 databases upgrade with no data loss | `UpgradeFromV01Tests` (a baseline made by the v0.1 code) and `UpgradeFromV05Tests` (the v0.1 baseline taken to v0.5's last migration and given v0.5 data, as no v0.5 build was ever tagged; ADR 0021), in the CI job "Upgrade from v0.1 and v0.5" |
| 17 | **Release:** the SBOM published, no high or critical issue in the scan, the docs site built, store packages produced, the ASVS L2 checklist complete | `release.yml` attaches CycloneDX SBOMs for the server, the extension, the web libraries and the Windows desktop recorder, and `docker-publish.yml` the Docker image's (operating system packages included, made from BuildKit's attestation by `eng/dependencies.py image-sbom`); `release.yml` also builds the store packages (docs/extension-stores.md); the "Known vulnerabilities" job fails on any published advisory, not only high or critical ones, unless it is checked and listed in `eng/accepted-advisories.json` with a reason; [the ASVS Level 2 review](security/asvs-l2.md). **No docs site** (maintainer decision Q7, ADR 0019): the guides stay Markdown in `docs/` |

### For the maintainer

- Check that CI is green on the release commit, including "Install on Windows Server with IIS" (DEP-02 changed again:
  IIS now answers only on 127.0.0.1 or `-BindingAddress`; settings now in `appsettings.Production.json`; Playwright's
  Chromium when there is no Edge), "Desktop recorder", the "Performance" workflow, and the CI jobs new on 9 December
  2026, none of which has run on GitHub yet: "End-to-end tests with no route to the internet" and "End-to-end tests of
  the extension in Microsoft Edge", and the one new on 10 December 2026, "AI with a real Ollama server". After the tag, check that the "Docker image" workflow attached the image's SBOM
  to the release.
- At a Windows computer: run the desktop UI tests at 150 % and 200 % and on two monitors ("Every scale" in
  [desktop-recorder.md](desktop-recorder.md#every-scale)); record a few steps in Windows' Settings app and check their
  control names; install the signed MSIX from the release's `.appinstaller` file, and after the next release (or a
  test release in a fork) see it update. Before the first release, set the signing secrets and
  `WINDOWS_SIGNING_PUBLISHER` (docs/ci-secrets.md), or the release has no desktop package.
- Open a Word export in Word, and try AI with Ollama (docs/ai.md) before announcing AI support.
- Decide on the questions still open: DCO or CLA (OSS-10), the forum or chat for the README's Community section
  (OSS-12), and whether `Sunset` should be sent on the deprecated `/shares` calls (EXT-02; a date is needed).
- Submit the extension to the stores by hand (OSS-08, docs/extension-stores.md).
- On release day, date the notes with `python3 eng/changelog.py --version 1.0.0 --update CHANGELOG.md`, then tag
  `v1.0.0` on the merge commit.

## v0.5 — Team-ready

The acceptance criteria of the v1 build brief for v0.5, and the tests that show each one. Checked on 8 December 2026 on
the branch of the release pull request, with the whole test suite run locally (CI on GitHub could not start any job:
the account's billing; see "For the maintainer").

| # | Criterion | Evidence |
|---|---|---|
| 1 | **Permissions:** the permission matrix test passes; a Viewer without a grant cannot see a Restricted folder's guides in the library, search, API, media URLs, exports or the extension's side panel | `PermissionMatrixTests` (every role, level and place); `GuideIdorTests` and `FolderIdorTests` (every route, media and export); `LibraryTests` (search); the side panel reads the same guides API (`ExtensionSidePanelTests`; `PermissionMatrixTests.The_extension_side_panel_lists_exactly_the_guides_a_member_can_see_on_the_site_GUI_01`) |
| 2 | **Teams:** Edit for a team on a folder lets its members edit in every subfolder; removing a member takes the access away at once | `TeamAccessTests.A_teams_edit_on_a_folder_edits_guides_in_its_subfolders_until_the_member_leaves_the_team_criterion_2`; `PermissionMatrixTests` (team grants at every level); `TeamSharingTests` (end to end) |
| 3 | **Guests** see only what is shared with them and get 404 on the library, search and member list | `TeamAccessTests.Guests_see_only_what_is_shared_with_them`; `PermissionMatrixTests.A_guest_has_no_library_search_or_member_list_and_sees_exactly_what_is_shared_with_them_USR_07`; `TeamSharingTests` (end to end, with axe) |
| 4 | **Auto-redaction:** an email, a phone number, a Luhn-valid card, an IBAN and an API key are blurred in screenshots and masked in step text; with **strict mode**, a network capture proves the unredacted pixels never reached the server | `RedactionPipelineTests` (the server's detectors, OCR and text masking); `ExtensionStrictModeTests`: the test server keeps every request body as it arrives, and every uploaded screenshot is read with Tesseract: none of the values is readable (also in `FirefoxExtensionTests`) |
| 5 | **Originals:** with "keep no original" no role can recover the unredacted image; with "keep original" only Admins can | `RedactionReviewTests` (integration and end to end) |
| 6 | **Audit log:** sign-ins, shares, exports, deletions, permission and settings changes appear; the CSV export works; the app cannot update or delete audit rows | `AuditLogTests` (including `The_app_can_add_and_read_entries_but_never_change_or_remove_them`); `AuditLogPageTests` |
| 7 | **Two-factor:** enrolment, sign-in, recovery codes and the "require 2FA" policy | `TwoFactorTests`; `TwoFactorRequirementTests` |
| 8 | **Other sign-in providers:** a generic OIDC provider (Keycloak in Testcontainers); with local accounts off, password pages and endpoints answer 404 | `OpenIdConnectProviderTests`; `MicrosoftOnlyTests` |
| 9 | **Comments and notifications:** an @mention makes an in-app notification and an email (at once or in the digest, as preferred), through Graph and SMTP | `NotificationTests` (integration and end to end); `NotificationEmailTests`; `EmailDeliveryTests` (Graph and SMTP through the job queue); `MentionEmailDeliveryTests`: a comment with an @mention, written through the API, reaches a real SMTP server (Mailpit) and Graph's `sendMail` (a fake of Graph), with the comment's text and link |
| 10 | **Resilience:** the network cut halfway through an upload, then restored; the recording completes with no duplicate or missing step | `ExtensionRecordingTests.A_recording_survives_the_network_going_away_halfway_through_its_upload`: the test server cuts every step upload after the second; the extension keeps the recording, tries again by itself once the network is back, and the guide has every step once, in order. Also the uploader's and queue's unit tests, and `RecordingApiV11Tests` (steps are idempotent) |
| 11 | **Firefox:** the full recording flow; hotkeys, iframes, Shadow DOM, multi-tab and site deny lists in Chrome, Edge and Firefox | Firefox (Selenium WebDriver and geckodriver, as Playwright cannot load Firefox extensions): `FirefoxExtensionTests` (the full flow, in strict mode) and `FirefoxRecordingTests` (a countdown that Esc cancels, the indicator on screen and in no screenshot, the page's own shortcut, a tab that was already open and back, a screenshot on request; a frame from another site with selectors and boxes, open and closed Shadow DOM; a blocked site that cannot be recorded, pauses recording with a banner and is never followed or captured), on sites of their own that Firefox finds on the test machine. Chromium: `ExtensionRecordingTests` (hotkeys and shortcuts, several tabs) and `ExtensionFramesAndSitesTests` (frames, Shadow DOM, blocked sites). Edge: the same extension tests (`Extension*Tests`, 9 tests) in Microsoft Edge with `NABU_E2E_CHANNEL=msedge`, CI job "End-to-end tests of the extension in Microsoft Edge" (GitHub's Ubuntu runner has Edge); run locally in Edge 158 on Linux, 9 passed. They load the Chromium test build, as the Edge package is the Chromium build with Edge's manifest. The browsers' own extension hotkeys cannot be pressed from a test in any of the three: the tests send the message each hotkey sends (`nabu/screenshot`, `nabu/start`), and what each hotkey does, the same in every browser, is unit-tested (`shortcuts.test.ts`, against the hotkeys the manifest declares). A key a test sends reaches the page, not the browser's own shortcuts: in Firefox, Alt+Shift+S from WebDriver is recorded as a key press. Firefox 162 with geckodriver 0.36, run locally on 10 December 2026: the 4 Firefox tests passed 5 times in a row |
| 12 | **Storage and backup:** every feature on Azure Blob (Azurite); `storage migrate` with hashes checked; `backup` then `restore` onto a fresh install gives identical content; a workspace export imports into a new workspace intact | `AzureFeatureTests` (recordings, guides, renditions, exports, workspace files, backups and deletion; and, for the v1.0 features, a page's image, video and file, the workspace logo, Word and HTML exports with the logo, and the personal-data zip with the person's picture, all kept in and read from Azurite); `AzureBlobStoreTests` (including `storage migrate`); `BackupTests`; `WorkspaceTransferTests` |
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
- [ ] **The extension in Google Chrome and Microsoft Edge as released** (CI loads the test build into Playwright's
      Chromium, and into Edge on Linux), and the
      store listings if it will be published there.
- [ ] **Cloudflare Tunnel** with a real tunnel token (the Nginx option was run end to end).
- [ ] **A screen reader pass** (A11Y-01, ADR 0067): sign in, record, edit and read a guide with NVDA on Windows and
      VoiceOver on macOS. axe-core and the keyboard tests run in CI; a person hears what they cannot check.
- [ ] **Tag the release**: follow "Releases" in [CONTRIBUTING.md](../CONTRIBUTING.md) to tag `v0.1.0`; the Release
      and Docker image workflows do the rest.
