# Architecture decision records

Short records of decisions that are hard to reverse. Format: context, decision, consequences.
Add a new numbered file for each decision; supersede rather than edit accepted records.

| # | Decision | Status |
|---|---|---|
| [0001](0001-record-architecture-decisions.md) | Record architecture decisions | Accepted |
| [0002](0002-licence-agpl.md) | Licence: AGPL-3.0 | Accepted |
| [0003](0003-requirements-interpretation-v0.1.md) | How the v0.1 brief maps onto the requirement IDs | Accepted |
| [0004](0004-sql-server-full-text-search-image.md) | SQL Server image with Full-Text Search; Express edition | Accepted |
| [0005](0005-docker-networks-and-proxy-modes.md) | Docker networks, proxy modes and trusted proxies | Partly superseded by 0088 |
| [0006](0006-blob-storage-and-encryption-at-rest.md) | Blob storage and optional encryption at rest | Accepted |
| [0007](0007-front-end-libraries-via-libman.md) | Front-end libraries restored by LibMan, served locally | Accepted |
| [0008](0008-accounts-workspaces-and-invitations.md) | Accounts, workspaces and invitations | Accepted |
| [0009](0009-signed-media-urls-uploads-and-rate-limits.md) | Signed media URLs, image uploads and rate limits | Accepted |
| [0010](0010-microsoft-sign-in-and-extension-tokens.md) | Microsoft sign-in and tokens for the browser extension | Accepted |
| [0011](0011-guide-permissions-and-blur-safe-media.md) | Guide permissions, the 404 rule and blur-safe media | Accepted |
| [0012](0012-recording-upload-and-guide-generation.md) | Recording upload and template-based guide generation | Accepted |
| [0013](0013-browser-extension.md) | The browser extension: permissions, capture, storage and upload | Accepted |
| [0014](0014-library-search-and-viewer.md) | Library search, the viewer and image addresses for pages | Accepted |
| [0015](0015-editor-autosave-and-image-layers.md) | The editor: autosave, concurrency, undoable deletes and image layers | Accepted |
| [0016](0016-sharing-and-share-links.md) | Sharing with people and share links | Accepted |
| [0017](0017-exports.md) | Exports: PDF, Markdown and the Nabu guide file | Accepted |
| [0018](0018-storage-housekeeping-and-key-ring-encryption.md) | Storage housekeeping and key ring encryption | Accepted |
| [0019](0019-requirements-interpretation-v1.md) | How the v1 brief maps onto the requirement IDs | Accepted |
| [0020](0020-feature-flags.md) | Feature flags for unfinished features | Accepted |
| [0021](0021-upgrade-testing.md) | Upgrade testing from released versions | Accepted |
| [0022](0022-domain-events-and-outbox.md) | Domain events and the transactional outbox | Accepted |
| [0023](0023-audit-log-database.md) | The audit log: its own database, which the application cannot change | Accepted |
| [0024](0024-items.md) | Items: one permission model for folders, guides and pages | Accepted |
| [0025](0025-permission-model.md) | Permission model: roles, grants, teams, inheritance, Restricted folders, guests | Accepted |
| [0026](0026-folder-storage.md) | Folder storage: parent ID with a materialised path | Accepted |
| [0027](0027-content-addressed-images.md) | Content-addressed images, media URLs that name their item, and safe clean-up | Accepted |
| [0028](0028-responsive-renditions.md) | Responsive renditions, stored by what they show | Accepted |
| [0029](0029-localisation.md) | Localisation: resources, the script bundle, culture and time zone | Accepted |
| [0030](0030-colour-modes.md) | Colour modes: light, dark or as the device is set | Accepted |
| [0031](0031-trash.md) | Trash, retention and purge | Accepted |
| [0032](0032-bulk-actions.md) | Bulk actions as jobs with live progress | Accepted |
| [0033](0033-sections-and-auto-zoom.md) | Sections and auto zoom: headings as rows of a guide, crops suggested at generation | Accepted |
| [0034](0034-workspace-urls.md) | Workspace addresses: library and admin pages under `/w/{slug}`, the switcher and slugs | Accepted |
| [0035](0035-deactivation.md) | Deactivating a member: no access at once, their content to someone else | Accepted |
| [0036](0036-two-factor-and-openid-connect-providers.md) | Two-factor sign-in (required by a workspace or the server), other OpenID Connect providers, servers without passwords | Accepted |
| [0037](0037-api-tokens-and-keys.md) | Personal access tokens and workspace API keys: scopes, service accounts, one workspace | Accepted |
| [0038](0038-server-side-sessions.md) | Server-side sessions: listed and ended from any browser | Accepted |
| [0039](0039-entra-credentials.md) | Entra ID credentials: certificates instead of secrets, and warnings before they expire | Accepted |
| [0040](0040-comments-and-mentions.md) | Comments, mentions and Markdown-lite | Accepted |
| [0041](0041-notifications-and-digests.md) | Notifications, email preferences and daily digests; transferring a guide | Accepted |
| [0042](0042-detecting-sensitive-data.md) | Detecting sensitive data: detectors, OCR on the server, text masking and custom rules | Accepted |
| [0043](0043-originals-and-the-redaction-review.md) | Originals and the redaction review: what editors see, and when blurs become permanent | Accepted |
| [0044](0044-administration-audit-and-personal-data.md) | Administration: the audit log, the dashboard, sharing policies, and people's data | Accepted |
| [0045](0045-recording-api-v1-1.md) | Recording API v1.1: client step ids, chunked screenshots and the offline queue | Accepted |
| [0046](0046-frames-shadow-dom-and-site-lists.md) | Frames, Shadow DOM, and the sites the extension may record | Accepted |
| [0047](0047-strict-mode-the-recording-policy-and-managed-configuration.md) | Strict mode, the recording policy, and managed configuration | Accepted |
| [0048](0048-firefox-and-reproducible-builds.md) | Firefox, and packages anyone can rebuild byte for byte | Accepted |
| [0049](0049-the-side-panel.md) | The side panel: guides for the site you are on, and the library's search | Accepted |
| [0050](0050-azure-blob-storage-and-storage-migration.md) | Azure Blob storage, and moving files between stores | Accepted |
| [0051](0051-backups-and-the-workspace-file.md) | Backups, and the workspace file: restoring a server vs moving a workspace | Accepted |
| [0052](0052-windows-server-and-iis.md) | Windows Server and IIS: one script to install and upgrade, no database password | Superseded by 0088 |
| [0053](0053-opentelemetry.md) | OpenTelemetry: off until switched on, with no secrets in paths | Accepted |
| [0054](0054-air-gapped-operation.md) | Air-gapped operation, and a CI test on networks with no route out | Partly superseded by 0088 |
| [0055](0055-annotations.md) | Annotations: layers drawn the same way in the editor and on the server, in a font Nabu ships | Accepted |
| [0056](0056-editor-undo-redo-and-shortcuts.md) | The editor's undo and redo (actions replayed through the API), and its keyboard shortcuts | Accepted |
| [0057](0057-guide-versions.md) | Versions of a guide: kept after quiet editing, by name, on publishing and around restores; compared row by row and word by word; restored with blurs drawn in kept so | Accepted |
| [0058](0058-approvals-and-published-versions.md) | Approvals: folders require them; readers get the version approved last, with its blurs drawn in; the last approval publishes | Accepted |
| [0059](0059-pages.md) | Pages: blocks, live guides, templates and video | Accepted |
| [0060](0060-share-link-passwords-expiry-embeds-and-viewer-modes.md) | Share-link passwords, expiry, embeds and viewer modes | Accepted |
| [0061](0061-html-and-word-exports-branding-and-a-warm-chromium.md) | HTML and Word exports, branded exports, and one Chromium kept running | Accepted |
| [0062](0062-ai-providers-suggestions-limits-and-redacted-input.md) | AI: off until the server and a workspace turn it on; OpenAI-compatible, Azure OpenAI and Anthropic through one gateway that sends only masked text and flattened screenshots; suggestions with a diff that change nothing until accepted; monthly token limits and a usage log | Accepted |
| [0063](0063-analytics-readings-privacy-modes-and-daily-counts.md) | Analytics: readings counted on the server, readers told apart a day at a time, three privacy modes, daily counts (0062 is kept for AI, M18) | Accepted |
| [0064](0064-public-api-reference-and-versioning.md) | Public API: the people of a workspace, a reference page drawn by Swagger UI, versioning and deprecation | Accepted |
| [0065](0065-webhooks-signing-retries-and-ssrf-defence.md) | Webhooks: Standard Webhooks signing, a day of retries, only public addresses (SSRF defence) | Accepted |
| [0066](0066-branding-in-the-app-and-on-shared-guides.md) | Branding in the app and on shared guides: the colour made readable, the logo, "Made with Nabu" as a setting, the brand colour for annotations | Accepted |
| [0067](0067-accessibility-testing.md) | Accessibility testing: axe-core on every page in light and dark mode, the keyboard alone, alt text from step text, reduced motion | Accepted |
| [0068](0068-desktop-recorder-architecture.md) | Desktop recorder architecture: a separate solution, hooks that only queue, UI Automation on its own thread, Windows.Graphics.Capture in physical pixels, redaction on the computer, loopback sign-in, the same recording API | Accepted |
| [0069](0069-desktop-installer-msix-and-enterprise-policy.md) | Desktop installer and enterprise policy: a signed MSIX with App Installer updates, no WiX; `Software\Policies\Nabu\Recorder` with an ADMX template for Group Policy and Intune | Accepted |
| [0070](0070-search-at-100000-guides.md) | Search at 100,000 guides: permissions per folder, every word of a guide in one indexed column kept by triggers, each searched word once into a temporary table, a 100,000-guide test | Accepted |
| [0072](0072-dependency-scanning-and-sbom.md) | Dependency scanning and SBOMs: Dependabot, every dependency checked against published advisories (OSV for `wwwroot/lib`), accepted advisories with a review date, CycloneDX SBOMs on each release and image (the image's attached to the release too; the desktop recorder checked and with its own SBOM) | Accepted |
| [0073](0073-asvs-level-2-hardening.md) | Hardening to OWASP ASVS 5.0 level 2: no composition rules but guessable passwords turned down, PBKDF2 210,000, hashed recovery codes, idle and absolute session limits for browsers and the extension, a new session at every sign-in, signing in again before sensitive changes, prefixed cookies, a year of HSTS, `no-store` by default, `Clear-Site-Data` at sign-out; the record is `docs/asvs.md` | Accepted |
| [0074](0074-pages-parity.md) | Pages parity: the guides' features on pages, through code that works on items | Accepted |
| [0075](0075-security-and-administration-gaps.md) | Security and administration gaps: admins sign a member out everywhere without deactivating them, a workspace's policy for public links, embed sites per link, the dashboard's pages and chart, the personal-data zip, the brand colour's contrast warning, and Review all for redactions | Accepted |
| [0076](0076-extension-frames-paused-sites-side-panel-addresses-and-capture-for-a-step.md) | The extension: the recorder in every frame while recording, clicks into frames it cannot reach, Enter that submits, pausing on blocked sites, what the side panel sends, and "Capture for step N" from the editor | Accepted |
| [0077](0077-callouts-inside-steps-and-copied-steps.md) | Callouts inside a step's text: a `div.nabu-callout` in the step's HTML, kept by the sanitiser, shown as a labelled note by every reader and export; Word callouts as shaded tables with a header row (amends 0061). Copied rows remember their source guide and row, shown to editors only by a title they can read | Accepted |
| [0080](0080-pages-exports-analytics-and-search-gaps.md) | Pages, exports, analytics and search: every word of a page in one indexed table; guides on pages in their readers' version; page files through signed media URLs; "Made with Nabu" in exports; Print as the PDF's layout; dates in the person's culture and time zone; the viewer mode of a reading; readings through the outbox (amends 0063); cursors for the library API | Accepted |
| [0081](0081-secrets-from-files.md) | Secrets from files: each file in `/run/secrets` (or `SecretFiles:Path`) is a setting, as Docker secrets are; a file wins over appsettings and environment variables, the command line over a file; names with a dot (certificates) are left alone | Accepted |
| [0082](0082-desktop-region-capture-update-feed-and-unlocked-managed-server.md) | Desktop region capture: the region is drawn in a picker when a recording starts, in physical pixels on one monitor, and a click outside it is a step without a screenshot. Releases attach the signed MSIX and an `.appinstaller` that points at the latest release (amends 0069). The extension's managed `lockServerUrl`: false makes the organisation's server only suggested (amends 0047) | Accepted |
| [0084](0084-security-and-administration-gaps-2.md) | Security and administration gaps (2): the scopes the brief names, `admin` (was `workspace:admin`) and page scopes the guide scopes no longer reach, with a data migration so no token loses access; the trash in the API (list, restore, delete forever, page entries needing the page scopes); export progress checked against the permission service before each push; what others did to a person in their data, without naming who; failed sign-ins that match no account, for the Owners of the server's workspace (`Audit:ServerWorkspace`), with the address a sign-in provider gave | Accepted |
| [0085](0085-desktop-recorder-keyboard-focus-password-steps-and-what-screenshots-show.md) | Desktop recorder: the keyboard focus followed (`EVENT_OBJECT_FOCUS`), Tab, Shift+Tab and Enter end editing, leaving a password control is a masked step that never reads it; a packaged app's steps name the app, not ApplicationFrameHost; excluded apps' windows are blacked out of monitor and region screenshots; every window of the recorder, the tray menu included, is excluded from capture and a click on its tray icon is not a step (amends 0068); the recorder's texts in `Strings.resx` by name, for Crowdin and Weblate (amends 0029); `Install-NabuRecorder.ps1` installs silently and writes the policy (amends 0069) | Accepted |
| [0086](0086-azure-sql-database.md) | Azure SQL Database: no database created there (its tier is its price), logins with a password only and Microsoft Entra identities as contained users (`Database:AppLogin`); backups of the files with the point in time for Azure's restore, and `restore --files-only`; `docker-compose.azure-sql.yml` in place of `docker-compose.yml`; SQL authentication in the IIS scripts | Partly superseded by 0088 |
| [0087](0087-post-quantum-ml-kem.md) | Post-quantum cryptography with .NET's built-in ML-KEM (no library): the Docker image moves to Ubuntu 26.04 (`10.0-resolute`) for OpenSSL 3.5; X25519MLKEM768 wherever TLS ends (Cloudflare Tunnel strictly post-quantum, Nginx with OpenSSL 3.5, Kestrel in the image; Windows documented, not tested); a start-up line and `--post-quantum-check`; files at rest, backups and exports | Accepted |
| [0088](0088-one-install-your-sql-server-and-a-cloudflare-tunnel.md) | One install: Docker Compose from the repository with your own SQL Server (one connection string, which `setup.sh` splits into the server and the administrator's login, so the web server never gets the administrator) and a Cloudflare Tunnel; the SQL Server container, Nginx, the Azure SQL file, the Entra certificate overlay, the air-gapped install and the Windows Server scripts removed; the tests' SQL Server image moves to `eng/sqlserver` | Accepted |
| [0089](0089-emails-in-nabus-look-with-the-logos-sent-inline.md) | Emails in Nabu's look (`EmailLayout`): a white card with Nabu's indigo and logo, an indigo button, and the Dropbear Solutions logo with who makes Nabu at the foot, in tables and inline styles for Outlook, Gmail and Apple Mail; the logos embedded in Nabu.Infrastructure and sent inline (`cid:`) by the SMTP and Graph senders, not linked from the server | Accepted |
| [0090](0090-import-from-scribe.md) | Import from Scribe: its PDF and Word exports read by layout (PdfPig, now on the server, and the Open XML SDK), steps found by their numbers running 1, 2, 3; screenshots stored and checked like uploaded ones, in one request of at most 90 MB; `POST /api/v1/guides/import` and "Import from Scribe" in the library | Accepted |
| [0091](0091-honey-traps.md) | Honey traps, off by default: decoy addresses, a hidden link and form field, planted accounts, API tokens and guides; whoever touches one is blocked by account, IP address or both (a row in `AccessBlocks`, undone in one click), by Nabu itself and through an IP list in Cloudflare Zero Trust that an Access policy refuses; nobody is blocked for what another page made their browser do; alerts by email with a configurable address and prefix, capped with a summary | Accepted |
