# Nabu — Feature & Requirements List

An open-source, self-hostable alternative to Scribe: record a process once, get a step-by-step guide with screenshots automatically.

> Named after the Mesopotamian god of scribes and writing. Tick items off (`- [x]`) as they ship.

---

## How to read this document

### Priority tags

| Tag | Meaning |
|---|---|
| `MVP` | Must ship in the first public release (v0.1). Without it the product does not work. |
| `v1` | Needed to be a credible Scribe replacement (feature parity). |
| `v2` | Goes beyond Scribe; differentiators. |
| `Idea` | Worth exploring; no commitment. |

### Origin tags

| Tag | Meaning |
|---|---|
| *(none)* | Comparable to a feature Scribe offers. |
| `+` | Related feature Scribe does not offer (or offers only partially) — a chance to stand out. |

Each feature has an ID (e.g. `CAP-03`) so issues, PRs and commits can reference it.

---

## Contents

1. [Browser capture (extension)](#1-browser-capture-extension)
2. [Desktop capture app](#2-desktop-capture-app)
3. [Step processing & guide generation](#3-step-processing--guide-generation)
4. [AI features](#4-ai-features)
5. [Privacy & redaction](#5-privacy--redaction)
6. [Guide editor](#6-guide-editor)
7. [Screenshot & image editor](#7-screenshot--image-editor)
8. [Pages (combined documents)](#8-pages-combined-documents)
9. [Library, organisation & search](#9-library-organisation--search)
10. [Sharing & publishing](#10-sharing--publishing)
11. [Export & import](#11-export--import)
12. [Collaboration & review](#12-collaboration--review)
13. [In-app guidance](#13-in-app-guidance)
14. [Users, teams & permissions](#14-users-teams--permissions)
15. [Authentication & security](#15-authentication--security)
16. [Administration & governance](#16-administration--governance)
17. [Analytics & insights](#17-analytics--insights)
18. [Workflow intelligence](#18-workflow-intelligence)
19. [AI agent context (MCP & API)](#19-ai-agent-context-mcp--api)
20. [Integrations](#20-integrations)
21. [Extensibility & developer platform](#21-extensibility--developer-platform)
22. [Branding & customisation](#22-branding--customisation)
23. [Localisation](#23-localisation)
24. [Accessibility](#24-accessibility)
25. [Self-hosting & deployment](#25-self-hosting--deployment)
26. [Non-functional requirements](#26-non-functional-requirements)
27. [Open-source project requirements](#27-open-source-project-requirements)
28. [Minimum requirements](#28-minimum-requirements)
29. [Suggested tech stack](#29-suggested-tech-stack)
30. [Release roadmap summary](#30-release-roadmap-summary)

---

## 1. Browser capture (extension)

- [x] **CAP-01** Start / pause / resume / stop recording from the toolbar popup — `MVP`
- [x] **CAP-02** Capture every click with a screenshot of the visible tab at that moment — `MVP`
- [x] **CAP-03** Record the clicked element's metadata: tag, label/text, ARIA role, name, CSS selector, bounding box — `MVP`
- [x] **CAP-04** Record text entry as a step ("Type *value* into *Email*") without capturing keystrokes one by one — `MVP`
- [x] **CAP-05** Mask password fields automatically (never record their values) — `MVP`
- [x] **CAP-06** Record page navigation (URL changes, new tabs, SPA route changes) — `MVP`
- [x] **CAP-07** Draw a highlight (circle/box) around the click target on the screenshot — `MVP`
- [x] **CAP-08** Upload the recording to the server when it stops, then open it in the editor — `MVP`
- [x] **CAP-09** Offline buffer: keep the recording locally if the server is unreachable and retry later — `v1` (ADR 0045; the popup's "Pending uploads" with Retry now and Discard tested end to end)
- [x] **CAP-10** Record dropdown/select changes and checkbox/radio toggles — `MVP`
- [x] **CAP-11** Capture across multiple tabs and windows in one recording — `v1` (ADR 0045)
- [x] **CAP-12** Hotkey to start/stop recording and to take a manual screenshot step — `v1` (ADR 0045)
- [x] **CAP-13** Recording indicator / countdown overlay that is left out of screenshots — `v1` (ADR 0045)
- [x] **CAP-14** Capture inside iframes (same-origin, plus cross-origin where permissions allow) — `v1` (ADR 0046)
- [x] **CAP-15** Capture Shadow DOM elements (web components) — `v1` (open shadow roots; a closed one records its host; ADR 0046)
- [x] **CAP-16** Per-site allow/deny list (e.g. never record on banking domains) — `v1` (the workspace's, the person's and the organisation's; ADR 0046)
- [x] **CAP-17** Discard or delete the last step while still recording — `MVP`
- [x] **CAP-18** Chrome and Edge support (Manifest V3) — `MVP`
- [x] **CAP-19** Firefox support — `v1` (Firefox 142 or later; ADR 0048)
- [ ] **CAP-20** Safari support — `Idea`
- [ ] **CAP-21** `+` Capture hover menus and tooltips (dwell detection) — `v2`
- [ ] **CAP-22** `+` Capture the DOM snapshot alongside the image, so screenshots can be re-rendered or redacted later — `v2`
- [ ] **CAP-23** `+` Optional short video clip or animated GIF for each step — `v2`
- [ ] **CAP-24** `+` Voice narration while recording, transcribed into step notes — `v2`
- [x] **CAP-25** `+` Point the extension at any self-hosted server URL (multi-server profiles) — `MVP`
- [x] **CAP-26** Record keyboard shortcuts (e.g. Ctrl+S) — `v1` (never in a password field, PRV-01)

## 2. Desktop capture app

- [x] **DSK-01** Windows recorder: capture global mouse clicks and the window under the cursor — `v1` (ADR 0068)
- [x] **DSK-02** Use UI Automation to read the clicked control's name, type and window title — `v1` (v1.0: the keyboard focus is followed, and leaving a password control is a masked step; ADR 0085)
- [x] **DSK-03** Capture the full screen, active window or a chosen region per step — `v1`
- [x] **DSK-04** Multi-monitor and mixed-DPI support — `v1` (two monitors with different scaling still to be checked by hand on Windows, see the release checklist)
- [x] **DSK-05** Tray icon with start/stop/pause and a global hotkey — `v1`
- [x] **DSK-06** Upload to the server and hand off to the web editor — `v1`
- [x] **DSK-07** Recognise apps and exclude chosen ones from capture (e.g. password managers) — `v1` (v1.0: excluded apps are blacked out of monitor and region screenshots; ADR 0085)
- [ ] **DSK-08** macOS recorder (Accessibility API, Screen Recording permission); a separate app, since WPF/DevExpress is Windows-only — `v2`
- [ ] **DSK-09** Linux recorder (X11 first, Wayland via portal); a separate app, as above — `Idea`
- [x] **DSK-14** Desktop UI built with WPF + DevExpress v26.1 (ribbon/toolbar, tray, settings and step preview) — `v1` (ADR 0068; kept in its own solution, OSS-13)
- [x] **DSK-10** Signed installer (MSIX / MSI) with auto-update — `v1` (v1 ships MSIX only; the MSI is deferred by the maintainer, ADR 0019; ADR 0069)
- [x] **DSK-11** Silent / unattended install for enterprise deployment (Intune, GPO) — `v1` (ADR 0069; v1.0: `Install-NabuRecorder.ps1` installs silently and writes the policy; ADR 0085)
- [ ] **DSK-12** `+` Fully offline "local only" mode: save guides as files and never contact a server — `v2`
- [ ] **DSK-13** `+` Import recordings from Windows Steps Recorder (PSR) `.mht` files — `v2`

## 3. Step processing & guide generation

- [x] **GEN-01** Turn raw events into an ordered list of steps (screenshot + instruction text) — `MVP`
- [x] **GEN-02** Template-based step text that works with **no AI**: "Click **Save**", "Type *x* into **Email**", "Navigate to *url*" — `MVP`
- [x] **GEN-03** Merge noise: combine double-clicks and focus-then-type pairs, and drop clicks on blank areas — `MVP`
- [x] **GEN-04** Auto-generate a guide title from the domain and the first or last actions — `MVP`
- [x] **GEN-05** Zoom/crop each screenshot to the region around the click target (keeping the original) — `v1` (v0.5: a crop in the step's view at generation, the same rule as the editor's "Zoom to highlight"; on for new workspaces, an admin setting; ADR 0033)
- [x] **GEN-06** Detect and group steps into sections (e.g. by page or app change) — `v1` (v0.5: section headings where a recording changes page or site, renamed and removed in the editor; ADR 0033)
- [x] **GEN-07** Generate thumbnails and web-optimised images (WebP/AVIF) in the background — `MVP`
- [ ] **GEN-08** `+` Spot repeated identical sequences and offer to collapse them ("Repeat for each row") — `v2`
- [ ] **GEN-09** `+` Rule-based rewriting packs per app (e.g. friendlier wording for SAP, Salesforce, Dynamics) — `Idea`

## 4. AI features

> Principle: every AI feature is **optional and pluggable**. The product must stay fully usable without any AI provider configured.

- [x] **AI-01** Provider abstraction: OpenAI-compatible endpoints, Azure OpenAI, Anthropic, and local models (Ollama / LM Studio) — `v1` (off by default; OpenAI-compatible, Azure OpenAI, Anthropic and Ollama/LM Studio, ADR 0062)
- [x] **AI-02** Rewrite step text into clear, natural instructions — `v1`
- [x] **AI-03** Generate a guide title, description and summary — `v1`
- [x] **AI-04** Vision model reads the screenshot to name unlabeled controls (icons, canvas apps) — `v1`
- [x] **AI-05** Suggest tips, warnings and prerequisites for a guide — `v1`
- [x] **AI-06** Generate a full document (SOP, training manual, policy) from one or more guides plus a prompt — `v1` (a draft page from up to ten guides, the outline of a built-in template or one of the workspace's own, and an instruction, ending with the guides as sources, ADR 0062)
- [x] **AI-07** Admin settings: choose the provider per workspace, set token/cost limits, and turn AI off entirely — `v1` (ADR 0062)
- [x] **AI-08** Send only redacted screenshots and text to AI providers — `v1` (ADR 0062)
- [ ] **AI-09** `+` Ask questions about a guide or the whole library in chat, with answers citing specific steps — `v2`
- [ ] **AI-10** `+` Translate guides with AI (see Localisation) — `v2`
- [ ] **AI-11** `+` Tone presets: concise, beginner-friendly, formal SOP, compliance — `v2`
- [ ] **AI-12** `+` Generate quiz questions from a guide for training — `v2`
- [ ] **AI-13** `+` Text-to-speech narration and auto-generated video walkthroughs — `Idea`

## 5. Privacy & redaction

- [x] **PRV-01** Never capture password field values — `MVP`
- [x] **PRV-02** Manual blur/pixelate of any region in the editor — `MVP`
- [x] **PRV-03** Auto-detect and blur emails, phone numbers, card numbers, IBANs, national IDs and API keys (regex + OCR) — `v1` (ADRs 0042, 0043)
- [x] **PRV-04** Blur at capture time (sensitive data never leaves the device) when "strict mode" is on — `v1` (ADR 0047)
- [x] **PRV-05** Admin-defined redaction rules: custom regexes and CSS selectors to always mask — `v1` (regexes on the server and, in strict mode, on the device; selectors in the extension; ADR 0047)
- [x] **PRV-06** Redact the matching text in step descriptions as well as images — `v1` (ADR 0042)
- [x] **PRV-07** Store the unredacted original separately with restricted access, or not at all (configurable) — `v1` (ADR 0043)
- [ ] **PRV-08** `+` Redaction audit: a report showing which steps were auto-redacted and why — `v2`
- [ ] **PRV-09** `+` Face detection and blurring (video calls, webcam feeds) — `v2`
- [x] **PRV-10** `+` Fully local OCR/PII detection (no cloud calls), e.g. Tesseract or ONNX models — `v1` (ADR 0042)

## 6. Guide editor

- [x] **EDT-01** Edit step text with rich formatting (bold, links, lists, inline code) — `MVP`
- [x] **EDT-02** Delete, reorder (drag and drop) and duplicate steps — `MVP`
- [x] **EDT-03** Add a manual step (text only, or with an uploaded/pasted image) — `MVP`
- [x] **EDT-04** Edit the guide title and description — `MVP`
- [x] **EDT-05** Autosave with an "unsaved changes" indicator — `MVP`
- [x] **EDT-06** Undo / redo — `v1` (ADR 0056)
- [x] **EDT-07** Callout blocks: Tip, Note, Warning, Danger — `v1` (ADR 0033; callouts inside a step's text tested end to end)
- [x] **EDT-08** Section headers / step groups — `v1` (added, renamed, moved alone or with their steps, and removed; ADR 0033)
- [x] **EDT-09** Merge two steps, or split one into two — `v1`
- [x] **EDT-10** Replace a step's screenshot (re-capture, upload or paste) — `v1` (re-capture through the browser's screen sharing; a screenshot can also be removed)
- [x] **EDT-11** Insert another guide's steps into this guide — `v1` (copies, with what was blurred drawn in; ADR 0043)
- [x] **EDT-12** Version history with diff and restore — `v1` (ADR 0057)
- [x] **EDT-13** Keyboard shortcuts throughout the editor — `v1` (ADR 0056; v1.0: a key for each image editor tool; every key of the shortcuts list pressed by an end-to-end test)
- [ ] **EDT-14** `+` "Re-record from step N" to update part of a guide after a UI change — `v2`
- [ ] **EDT-15** `+` Variables / placeholders (e.g. `{{CustomerName}}`) filled in when viewing or exporting — `v2`
- [ ] **EDT-16** `+` Conditional branches ("If you see X, go to step 7") — `v2`
- [ ] **EDT-17** `+` Real-time co-editing (presence indicators, live cursors) — `Idea`

## 7. Screenshot & image editor

- [x] **IMG-01** Move or resize the click highlight, or remove it — `MVP`
- [x] **IMG-02** Crop and zoom — `MVP`
- [x] **IMG-03** Blur / pixelate region — `MVP`
- [x] **IMG-04** Arrows, rectangles, ellipses, lines and freehand — `v1` (ADR 0055)
- [x] **IMG-05** Text labels and numbered badges — `v1` (ADR 0055)
- [x] **IMG-06** Highlight/spotlight (dim everything except a region) — `v1` (ADR 0055)
- [x] **IMG-07** Annotation colour and theme presets that follow the workspace branding — `v1` (ADR 0055; the workspace's colour first in the palette, ADR 0066)
- [x] **IMG-08** Non-destructive editing (annotations stored as layers, original kept) — `MVP`
- [ ] **IMG-09** `+` Magnifier/loupe callout — `v2`
- [ ] **IMG-10** `+` "Simplify UI" mode: blocks out irrelevant UI so screenshots survive minor redesigns — `v2`
- [ ] **IMG-11** `+` Swap text shown in the screenshot (fix a typo in the UI capture without re-recording) — `Idea`

## 8. Pages (combined documents)

- [x] **PAG-01** Create a Page that combines several guides with rich text between them — `v1` (ADR 0059)
- [x] **PAG-02** Embed video (YouTube, Vimeo, uploaded MP4), images and files — `v1` (ADR 0059; v1.0: unlisted Vimeo videos too)
- [x] **PAG-03** Embedded guides update automatically when the source guide changes — `v1` (ADR 0059)
- [x] **PAG-04** Table of contents generated from headings — `v1` (ADR 0059; v1.0: in share links, embeds and exports too)
- [x] **PAG-05** Page templates: SOP, onboarding checklist, training manual, runbook, IT ticket response — `v1` (ADR 0059; admins also save pages as the workspace's own templates, ADR 0074)
- [ ] **PAG-06** `+` Checklist mode: readers tick off steps, and progress is saved per user — `v2`
- [ ] **PAG-07** `+` Learning paths: ordered sets of Pages with completion tracking — `v2`

## 9. Library, organisation & search

- [x] **LIB-01** Personal library listing all guides — `MVP`
- [x] **LIB-02** Full-text search across titles, descriptions and step text — `MVP`
- [x] **LIB-03** Folders (nested) — `v1` (v0.5: a folder tree with create, rename, move, Restricted and delete to the trash; guides dragged onto folders; ADRs 0026, 0031)
- [x] **LIB-04** Tags — `v1` (v0.5: editors tag guides and make tags by typing, with suggestions; admins rename, colour and delete them)
- [x] **LIB-05** Filters: owner, date, app/domain, tag, status — `v1` (v0.5: owner, a date range of the last update, app or site, tag and status, in the query string, on the page and in the API; v1.0: the desktop app a guide was recorded in)
- [x] **LIB-06** Sort by name, created, updated, most viewed — `v1` (v0.5: name, created and updated; most viewed with analytics, ADR 0063)
- [x] **LIB-07** Favourites / pinned guides — `v1` (v0.5: a star on each guide and a Favourites view)
- [x] **LIB-08** Trash with restore (soft delete, configurable retention) — `v1` (v0.5: guides and folders, retention per workspace, Undo after deleting; ADR 0031; v1.0: listed, restored and deleted forever through `/api/v1/trash`; ADR 0084)
- [x] **LIB-09** Bulk actions: move, tag, delete, change permissions, export — `v1` (v0.5: on up to 500 selected guides as a resumable job with live progress and a report of skipped guides; "change permissions" shares with or unshares a person, teams and folders come with M6; ADR 0032)
- [x] **LIB-10** Guide status: Draft, In review, Published, Archived — `v1` (v0.5: chosen in the editor; archived guides are left out of the library unless filtered for)
- [ ] **LIB-11** OCR search (find text that only appears inside screenshots) — `v2`
- [ ] **LIB-12** `+` Semantic (AI embedding) search: "how do I reset a user's MFA" — `v2`
- [ ] **LIB-13** `+` Duplicate guide detection — `v2`
- [ ] **LIB-14** `+` "Stale" flag: guides not reviewed in N days, or whose app changed — `v2`

## 10. Sharing & publishing

- [x] **SHR-01** Share a guide with specific users or teams (view / edit) — `MVP`
- [x] **SHR-02** Share link with access levels: workspace only, anyone with the link — `MVP`
- [x] **SHR-03** Clean, responsive read-only viewer — `MVP`
- [x] **SHR-04** Password-protected links — `v1` (ADR 0060)
- [x] **SHR-05** Link expiry dates — `v1` (ADR 0060)
- [x] **SHR-06** Embed a guide in other sites via iframe (with configurable allowed domains) — `v1` (ADR 0060)
- [x] **SHR-07** Viewer modes: scrolling list, step-by-step slideshow, compact text only — `v1` (ADR 0060)
- [ ] **SHR-08** Public help centre: publish chosen folders as a branded, searchable public site — `v2`
- [ ] **SHR-09** `+` QR code for each guide (for posters at physical workstations) — `v2`
- [x] **SHR-10** `+` Print-optimised view — `v1` (ADR 0060)
- [x] **SHR-11** `+` Revoke all public links in one click (incident response) — `v1` (ADR 0060)

## 11. Export & import

- [x] **EXP-01** Export to PDF — `MVP`
- [x] **EXP-02** Export to Markdown (with an images folder, zipped) — `MVP` (v1.0: pages too)
- [x] **EXP-03** Export to self-contained HTML — `v1` (ADR 0061)
- [x] **EXP-04** Export to Word (.docx) — `v1` (ADR 0061)
- [ ] **EXP-05** Export to PowerPoint (.pptx), one step per slide — `v2`
- [ ] **EXP-06** Export to Confluence storage format, and to Notion via API — `v2`
- [ ] **EXP-07** Export to SCORM / xAPI package for LMS platforms — `v2`
- [x] **EXP-08** Full workspace backup/export (JSON + images) for portability — `v1` (ADR 0051)
- [x] **EXP-09** Open, documented guide file format (`.json` + assets in a zip) — `MVP`
- [ ] **EXP-10** `+` Import from Scribe exports (HTML/PDF/Markdown) — `v2` (PDF and Word done: "Import from Scribe" in the library and `POST /api/v1/guides/import`, ADR 0090; HTML and Markdown to come)
- [ ] **EXP-11** `+` Import from Tango, Folge, and Windows Steps Recorder — `v2`
- [ ] **EXP-12** `+` Export as an automation script (Playwright / Selenium test stub) — `v2`
- [ ] **EXP-13** Custom export templates (headers, footers, cover page, document control table) — `v2`

## 12. Collaboration & review

- [x] **COL-01** Comments on a guide and on individual steps — `v1` (ADR 0040)
- [x] **COL-02** @mentions with notifications — `v1` (ADRs 0040, 0041)
- [x] **COL-03** Resolve or reopen comment threads — `v1` (ADR 0040)
- [x] **COL-04** Review / approval workflow before publishing (assign reviewers, approve/reject) — `v1` (ADR 0058; v1.0: asking for changes needs a comment; readers search the version they read)
- [x] **COL-05** Transfer ownership of a guide — `v1` (ADR 0041)
- [x] **COL-06** Email and in-app notifications, with user notification preferences — `v1` (ADR 0041)
- [ ] **COL-07** `+` Reader feedback: "Was this helpful?" and "Report an issue on this step" — `v2`
- [ ] **COL-08** `+` Scheduled review reminders (e.g. every 6 months, for compliance) — `v2`
- [ ] **COL-09** `+` Suggested edits mode (like track changes) — `Idea`

## 13. In-app guidance

- [x] **GUI-01** Extension side panel shows guides relevant to the current site — `v1` (ADR 0049)
- [x] **GUI-02** Search the library from the extension — `v1` (ADR 0049)
- [ ] **GUI-03** `+` Interactive walkthrough: overlay highlights each step's element on the live page, using the stored selectors — `v2`
- [ ] **GUI-04** `+` Detect when a live page no longer matches a guide (selector broken), and flag the guide as stale — `v2`
- [ ] **GUI-05** `+` Pin notes and tips to specific elements on internal web apps — `Idea`

## 14. Users, teams & permissions

- [x] **USR-01** User accounts with profile (name, avatar, timezone, language) — `MVP`
- [x] **USR-02** Workspaces (tenants) — `MVP`
- [x] **USR-03** Roles: Owner, Admin, Editor, Viewer — `MVP`
- [x] **USR-04** Invite users by email, with invitation expiry — `MVP`
- [x] **USR-05** Teams / groups — `v1` (v0.5: admins make teams and choose who is in them; teams are given access to folders and guides like people)
- [x] **USR-06** Folder-level permissions inherited by guides — `v1` (v0.5: View, Comment, Edit or Manage for people and teams on folders and guides, inherited down to the next Restricted folder; the share dialog shows what is inherited)
- [x] **USR-07** Guest / external viewer accounts — `v1` (v0.5: invited as Guests; they see only what is shared with them, at most Comment, with no folder tree, member list or search beyond it)
- [x] **USR-08** Deactivate a user and reassign their content — `v1` (v0.5: from the members page, choosing who receives their guides, personal space and the access that comes with them; their access ends at once, and their account too when it was their last workspace; reactivation; audited)
- [ ] **USR-09** SCIM 2.0 user and group provisioning — `v2`
- [ ] **USR-10** `+` Custom roles with granular permissions — `v2`
- [x] **USR-11** `+` Multiple workspaces per user, with a workspace switcher — `v1` (v0.5: library and admin pages under `/w/{slug}` with permanent slugs, old addresses redirected; a switcher in the navbar; guide and share links unchanged)

## 15. Authentication & security

- [x] **SEC-01** Email + password login with secure hashing — `MVP`
- [x] **SEC-02** Password reset and email verification — `MVP`
- [x] **SEC-03** Two-factor authentication (TOTP) — `v1` (v0.5: any authenticator app, ten recovery codes and "remember this browser"; a workspace or the server can require it of everyone who signs in with a password; the server's operator can reset it for a lost phone)
- [x] **SEC-04** OpenID Connect SSO with other providers (Google, Okta, Keycloak, Authentik); Microsoft Entra ID is SEC-16 — `v1` (v0.5: any number of providers from configuration; a new account only through an invitation to an address the provider has verified; providers linked and unlinked from the profile)
- [ ] **SEC-05** SAML 2.0 SSO — `v2`
- [ ] **SEC-06** Windows / Active Directory integrated auth (on-prem installs) — `v2`
- [ ] **SEC-07** Passkeys / WebAuthn — `v2`
- [x] **SEC-08** Personal access tokens and API keys with scopes — `v1` (v0.5: four scopes; a token can be limited to one workspace; workspace API keys act as service accounts that never sign in; v1.0: `admin`, and page scopes apart from guide scopes; ADR 0084)
- [x] **SEC-09** Extension login via device-code or OAuth PKCE flow (no password stored in the extension) — `MVP`
- [x] **SEC-10** Encryption in transit (TLS) required; encryption at rest for blobs supported — `MVP`
- [x] **SEC-11** Rate limiting and brute-force lockout — `MVP` (v0.5: also per API token, at most three password reset emails per account an hour, and wrong two-factor and recovery codes count towards lockout)
- [x] **SEC-12** Session management: list active sessions and revoke them — `v1` (v0.5: browsers and browser extensions; a password change or reset signs the others out at once; v1.0: each extension or desktop sign-in with its browser and address, signed out alone; ADR 0038)
- [ ] **SEC-13** IP allow-list per workspace — `v2`
- [x] **SEC-14** Security headers, CSP, CSRF protection and output encoding — `MVP`
- [x] **SEC-15** Signed, time-limited URLs for images (no guessable public image links) — `MVP`
- [x] **SEC-16** "Sign in with Microsoft" (Microsoft Entra ID): users identified by tenant + object ID, tenant allow-list, automatic provisioning, account linking only while signed in — `MVP`
- [x] **SEC-17** Password and lockout policy set in `appsettings.json` (or environment variables), shown and enforced identically in the browser and on the server — `MVP`
- [x] **SEC-18** Microsoft-only sign-in: with local accounts turned off, every password, registration, reset and two-factor page and endpoint answers 404, and the server refuses to start with no sign-in method — `v1` (v0.5: other OpenID Connect providers count as sign-in methods too)
- [x] **SEC-19** The Entra ID app registration can use a certificate (PFX file or Windows certificate store) instead of a client secret, for sign-in and Graph email — `v1` (v0.5: PFX file or Windows store by thumbprint; the sign-in code is redeemed with a signed client assertion; Compose overlay for a Docker secret)
- [x] **SEC-20** `+` Honey traps: decoy addresses, a hidden link and a hidden form field, and planted accounts, API tokens and guides; whoever triggers one is blocked by account, IP address or both, on the server and on a Cloudflare Zero Trust list, and an email goes to a configured address with a configured prefix; one switch for all of it — `v1` (off by default; blocks can be undone on the web or the command line; ADR 0091)

## 16. Administration & governance

- [x] **ADM-01** Admin dashboard: users, storage use, guide counts — `v1` (ADR 0044)
- [x] **ADM-02** Workspace settings: name, logo, default sharing policy — `MVP`
- [x] **ADM-03** Policy: disable public links or external sharing workspace-wide — `v1` (ADR 0044: links for anyone and guests)
- [x] **ADM-04** Audit log (logins, shares, exports, deletions, permission changes), exportable as CSV — `v1` (ADRs 0023, 0044; v1.0: failed sign-ins that match no account, for the Owners of the server's workspace; ADR 0084)
- [ ] **ADM-05** Data retention policies (auto-archive or delete after N days) — `v2`
- [ ] **ADM-06** Storage quotas per user or workspace — `v2`
- [ ] **ADM-07** Legal hold (prevent deletion) — `Idea`
- [x] **ADM-08** Central extension configuration through managed browser policies (server URL, redaction rules) — `v1` (ADR 0047; unit-tested, as an end-to-end test would need machine-wide browser policies)
- [x] **ADM-09** `+` GDPR tools: export a user's data and permanently erase it — `v1` (ADR 0044; v1.0: the export lists what others did to the person, without naming who; ADR 0084)
- [x] **ADM-10** Email provider (Microsoft Graph or SMTP) configured in `appsettings.json`; the admin UI shows the active provider and sender and can send a test email — `MVP`
- [x] **ADM-11** Warn admins before the Entra ID client secret expires (banner from 30 days before, daily email from 7 days before) — `v1` (v0.5: also for certificates, whose expiry is read from them; a secret's expiry date is a setting)

## 17. Analytics & insights

- [x] **ANL-01** View counts per guide — `v1` (ADR 0063)
- [x] **ANL-02** Unique viewers, and who viewed (for internal guides) — `v1` (ADR 0063: unique viewers per day; who viewed when the workspace names readers)
- [x] **ANL-03** Most-viewed and least-viewed guides — `v1` (ADR 0063)
- [ ] **ANL-04** Search terms with no results (content gap report) — `v2`
- [ ] **ANL-05** Step drop-off (where readers stop in step-by-step mode) — `v2`
- [x] **ANL-06** Privacy setting: anonymous analytics only, or turn analytics off — `v1` (ADR 0063: anonymous by default)
- [x] **ANL-07** `+` Built-in, privacy-friendly analytics (no third-party trackers) — `MVP` (v0.1: no third-party scripts or trackers, enforced by the CSP; view counts arrive with ANL-01)

## 18. Workflow intelligence

> Scribe's newer direction: learning from captured workflows. All of these are opt-in.

- [ ] **WFI-01** `+` Time taken per step and per guide, measured from the recordings — `v2`
- [ ] **WFI-02** Spot bottlenecks: steps that are slow or repeated across many recordings — `v2`
- [ ] **WFI-03** Find recordings of the same process done different ways (process variants) — `v2`
- [ ] **WFI-04** Suggest automation candidates (repetitive, rule-based sequences) — `v2`
- [ ] **WFI-05** `+` Process map view (flowchart generated from recordings) — `Idea`
- [ ] **WFI-06** `+` Export event logs in XES/CSV for process-mining tools — `Idea`
- [ ] **WFI-07** Opt-in "passive capture" mode with clear consent, visible indicator and admin controls — `Idea`

## 19. AI agent context (MCP & API)

- [ ] **AGT-01** MCP server exposing tools to search guides, fetch a guide as Markdown, and list steps — `v2`
- [ ] **AGT-02** Respect permissions: the agent only sees what its token's user can see — `v2`
- [ ] **AGT-03** Guide-to-agent format: steps with selectors and structured actions (JSON) for computer-use agents — `v2`
- [ ] **AGT-04** `+` `llms.txt` / Markdown endpoints for published help centres — `v2`
- [ ] **AGT-05** `+` Agent-written guides: let an AI agent submit a recording of what it did, for human review — `Idea`

## 20. Integrations

- [ ] **INT-01** Microsoft Teams: share guide cards in channels/chats, search via messaging extension — `v2`
- [ ] **INT-02** Slack: unfurl guide links, `/guide` search command — `v2`
- [ ] **INT-03** Confluence: embed or publish guides to pages — `v2`
- [ ] **INT-04** SharePoint / OneDrive: publish exports, embed in SharePoint pages — `v2`
- [ ] **INT-05** Notion: export guides — `v2`
- [ ] **INT-06** Service desks (ServiceNow, Jira Service Management, Zendesk, Freshdesk): insert guide links into ticket replies and knowledge bases — `v2`
- [ ] **INT-07** LMS: SCORM export (see EXP-07), plus Moodle integration — `v2`
- [x] **INT-08** Generic webhooks (see EXT-03) — `v1`
- [ ] **INT-09** Zapier / Make / n8n connectors — `Idea`
- [ ] **INT-10** `+` Git sync: mirror guides as Markdown into a Git repo (docs-as-code) — `v2`

## 21. Extensibility & developer platform

- [x] **EXT-01** Public REST API (OpenAPI/Swagger documented) covering guides, steps, folders, users and sharing — `v1`
- [x] **EXT-02** API versioning and deprecation policy — `v1`
- [x] **EXT-03** Webhooks: guide created, updated, published, deleted, commented — `v1`
- [ ] **EXT-04** Plugin system for exporters, AI providers, storage providers and redaction detectors — `v2`
- [ ] **EXT-05** Client SDKs (C#, TypeScript) — `v2`
- [ ] **EXT-06** CLI tool: export, import, backup and admin tasks — `v2`
- [ ] **EXT-07** Theming / custom CSS for the viewer — `v2`

## 22. Branding & customisation

- [x] **BRD-01** Workspace logo and primary colour in the app and viewer — `v1` (ADR 0066)
- [x] **BRD-02** Branded exports (logo, colours, footer text) — `v1` (ADR 0061)
- [ ] **BRD-03** Custom domain for the public help centre — `v2`
- [x] **BRD-04** Remove "Powered by Nabu" (setting, not a paywall) — `v1` (ADR 0066: "Made with Nabu" on shared guides, turned off in the settings; the source code link stays)
- [ ] **BRD-05** Custom email templates — `v2`
- [x] **BRD-06** Light / dark theme for the app and viewer — `v1` (v0.5: light, dark or match device, chosen in the user menu; ADR 0030)

## 23. Localisation

- [ ] **L10N-01** UI fully translatable (resource files, community translations via Weblate/Crowdin) — `v1` (v1 ships English only: a second language is deferred by the maintainer, ADR 0019. v0.5: every string is in `.resx` resources and a pseudo-language test proves it, ADR 0029; v1.0: the extension's and the desktop recorder's text too, all in `crowdin.yml`, and tests fail on text written into the code; ticked when a translation project is opened)
- [ ] **L10N-02** Right-to-left language support — `v2`
- [x] **L10N-03** Step text generated in the user's chosen language (template + AI) — `v1` (templates in the language of the person who recorded, M21, ADR 0029; AI text in the guide's stored language, M18, ADR 0062)
- [ ] **L10N-04** Translate a guide into other languages, keeping linked language versions — `v2`
- [ ] **L10N-05** Viewer automatically shows the reader's language version when one exists — `v2`
- [x] **L10N-06** Locale-aware dates, numbers and time zones — `v1` (v0.5: pages, scripts, emails and exports follow each person's culture and time zone; exports date guides in ISO form; ADR 0029)

## 24. Accessibility

- [x] **A11Y-01** Web app and viewer meet WCAG 2.2 AA — `v1` (v1: every page signed in and out, light and dark, dialogs open, passes axe-core's WCAG 2.2 AA rules in CI; dark mode outline buttons and links made readable; a screen reader pass is on the release checklist; ADR 0067; v1.0: the extension's popup, options and side panel too)
- [x] **A11Y-02** Full keyboard navigation in the editor and viewer — `v1` (v1: Tab selects boxes and annotations in the image editor and Alt+arrows resize them; the viewer keeps Tab's start at the top; a keyboard-only end-to-end test; ADR 0067)
- [x] **A11Y-03** Screen-reader labels; alt text on screenshots auto-generated from step text — `v1` (v1: "Screenshot of step 3: Click the Save button" in the viewer, share links, embeds, pages, the editor and every export; ADR 0067)
- [x] **A11Y-04** High-contrast annotation presets — `v1` (ADR 0055)
- [ ] **A11Y-05** Exported PDFs are tagged (accessible PDF/UA where possible) — `v2`
- [x] **A11Y-06** Respect reduced-motion settings — `v1` (v1: Bootstrap's transitions, the folder tree, dragged steps and blocks and the analytics chart stay still; tested; ADR 0067)

## 25. Self-hosting & deployment

- [x] **DEP-01** Docker image and `docker-compose.yml` (app + SQL Server, no ports published to the host — see DEP-15) — `MVP`
- [ ] ~~**DEP-02** Single-command install on Windows Server (IIS) with documentation~~ — removed (ADR 0088): Nabu installs from the repository with Docker Compose only
- [x] **DEP-03** Linux install guide (Docker host, exposed through DEP-16 or DEP-17) — `v1` (`docs/install.md`)
- [ ] **DEP-04** Kubernetes Helm chart — `v2`
- [x] **DEP-05** Database migrations run automatically on startup (with an option to run them manually) — `MVP`
- [x] **DEP-06** Pluggable file storage: local disk (Docker volume) or Azure Blob — `MVP` (local disk) / `v1` (Azure Blob) — local disk shipped in v0.1; Azure Blob and `storage migrate` in v0.5 (ADR 0050)
- [x] **DEP-07** Health check endpoints (`/health/live`, `/health/ready`) — `MVP`
- [x] **DEP-08** Configuration through environment variables and `appsettings.json` — `MVP`
- [x] **DEP-09** Built-in backup and restore commands (database + files) — `v1` (ADR 0051)
- [x] **DEP-10** OpenTelemetry logs, metrics and traces — `v1` (ADR 0053)
- [ ] **DEP-11** Horizontal scaling (stateless web nodes, shared storage, distributed cache) — `v2`
- [ ] ~~**DEP-12** Air-gapped install (no outbound internet needed, local AI optional)~~ — removed (ADR 0088): the install is reached through a Cloudflare Tunnel, which needs the internet; Nabu itself still needs none at runtime
- [x] **DEP-13** Upgrade guide and documented zero-data-loss upgrade path between versions — `v1` (`docs/upgrading.md`, ADR 0021)
- [ ] **DEP-14** Optional hosted demo instance — `Idea`
- [x] **DEP-15** Internal-only networking: the web and SQL Server containers sit on an internal Docker network and publish no host ports — `MVP`
- [x] **DEP-16** Cloudflare Tunnel option: `cloudflared` container (Compose profile) connects the internal web server to Cloudflare using a tunnel token; TLS ends at Cloudflare; optional Cloudflare Access in front of the admin pages — `MVP`
- [ ] ~~**DEP-17** Nginx proxy option: the web container joins an existing external proxy network (e.g. Nginx Proxy Manager), which handles the TLS certificate~~ — removed (ADR 0088): the Cloudflare Tunnel (DEP-16) is the only way in
- [x] **DEP-18** Reverse-proxy awareness: forwarded headers (`X-Forwarded-For`/`-Proto`, `CF-Connecting-IP`) trusted only from known proxy networks; a `PublicBaseUrl` setting used for all generated links, share URLs and OIDC redirects — `MVP`

## 26. Non-functional requirements

### Performance

- [x] **NFR-01** Recording adds no noticeable lag to clicking (< 50 ms per captured event on the main thread) — `MVP`
- [x] **NFR-02** A guide with 50 steps opens in the editor in < 2 s on a typical connection — `MVP`
- [x] **NFR-03** Search returns results in < 500 ms for libraries up to 100,000 guides — `v1` (v1: measured with 100,000 guides and 300,000 steps for an Owner and an Editor; every list and search under 400 ms; ADR 0070; v1.0: the library's pages by keyset cursor)
- [x] **NFR-04** Images are lazy-loaded and served at responsive sizes — `v1` (v0.5: viewer, share-link viewer and library use `srcset` over 400 to 1920 px WebP renditions; the editor loads the original by design, ADR 0028)
- [x] **NFR-05** PDF export of a 50-step guide completes in < 10 s — `v1` (ADR 0061; measured by a test: 4 s)

### Reliability

- [x] **NFR-06** No recording is lost on network failure (local queue + retry) — `v1` (ADR 0045)
- [x] **NFR-07** Uploads are resumable / chunked for large recordings — `v1` (ADR 0045)
- [x] **NFR-08** Background jobs (thumbnails, OCR, AI, exports) are retried and survive restarts — `v1` (delivered in v0.1: the build brief requires a durable job queue; v1.0: failed jobs listed and retried by the operator (`jobs list`, `jobs retry`) and by Owners and Admins on the dashboard; events whose delivery failed are delivered again, ADR 0022)

### Security & privacy

- [x] **NFR-09** OWASP ASVS Level 2 as the target — `v1` (v1: every level 1 and 2 requirement of ASVS 5.0.0 recorded in `docs/security/asvs-l2.md`, 203 of 253 met as shipped, 10 by documented configuration, 29 not applicable; the gaps the review found closed (ADR 0073); 2 open (breached-password check, antivirus) and 9 partly met, each with what would close it)
- [x] **NFR-10** Extension asks for the minimum permissions; host permissions are requested only when recording starts — `MVP`
- [x] **NFR-11** No telemetry sent to the project maintainers by default (opt-in only) — `MVP`
- [x] **NFR-12** Dependency scanning and a published SBOM for each release — `v1` (v1: Dependabot; every NuGet, npm and `wwwroot/lib` dependency checked against published advisories on every push, every Monday and before each release, with reviewed exceptions; CycloneDX SBOMs attached to each release and the Docker image; ADR 0072)
- [x] **NFR-13** Responsible disclosure policy (`SECURITY.md`) — `MVP`

### Maintainability

- [x] **NFR-14** Automated unit and integration tests in CI; editor end-to-end tests with Playwright — `MVP`
- [x] **NFR-15** Consistent code style enforced with `.editorconfig` and analyzers — `MVP`
- [x] **NFR-16** Architecture decision records (ADRs) kept in the repo — `v1`

## 27. Open-source project requirements

- [x] **OSS-01** Choose a licence: **AGPL-3.0** (stops closed SaaS forks) or **MIT/Apache-2.0** (maximum adoption) — `MVP`
- [x] **OSS-02** `README.md` with screenshots, quick start and feature list — `MVP`
- [ ] **OSS-03** `CONTRIBUTING.md`, `CODE_OF_CONDUCT.md`, issue and PR templates — `MVP`
- [ ] **OSS-04** Public roadmap (GitHub Projects) that uses the IDs in this document — `MVP`
- [x] **OSS-05** CI/CD with GitHub Actions: build, test, lint, Docker publish, extension packaging — `MVP`
- [x] **OSS-06** Semantic versioning and an automated changelog — `MVP`
- [ ] **OSS-07** Documentation site (user, admin and developer guides) — `v1` (deferred by the maintainer, ADR 0019; the guides stay Markdown in `docs/`)
- [ ] **OSS-08** Published to the Chrome Web Store, Edge Add-ons and Firefox Add-ons — `v1`
- [ ] **OSS-09** Trademark and name clearance for the project name — `MVP`
- [ ] **OSS-10** Contributor licence agreement (CLA) or Developer Certificate of Origin (DCO) — `v1`
- [x] **OSS-11** Third-party licence audit (e.g. check the PDF library and DevExpress licences are compatible with the chosen project licence) — `MVP`
- [ ] **OSS-12** Discussion forum / Discord / Matrix community channel — `v1`
- [x] **OSS-13** Desktop recorder kept in its own solution, so the server and extension build with free tools only; the README explains the DevExpress licence needed for recorder work — `v1` (`desktop/Nabu.Recorder.sln`, ADR 0068)

---

## 28. Minimum requirements

### 28.1 Minimum viable product (v0.1) — definition of done

The first release must let one person do the following, end to end, on their own server:

1. Install the server with Docker in under 15 minutes (DEP-01, DEP-05, DEP-07, DEP-08).
2. Create an account and a workspace, and invite a colleague (SEC-01, SEC-02, SEC-16, SEC-17, USR-01 to USR-04).
3. Install the browser extension, point it at their server and sign in (CAP-18, CAP-25, SEC-09).
4. Record a web process; passwords are never captured (CAP-01 to CAP-08, PRV-01).
5. Get a guide with highlighted screenshots and readable step text, **without any AI** (GEN-01 to GEN-04).
6. Edit text, reorder or delete steps, crop and blur screenshots (EDT-01 to EDT-05, IMG-01 to IMG-03, PRV-02).
7. Find the guide again through search (LIB-01, LIB-02).
8. Share it with a colleague or by link, and export it to PDF and Markdown (SHR-01 to SHR-03, EXP-01, EXP-02, EXP-09).

Everything tagged `MVP` above is in scope. Everything else is not.

### 28.2 Server — minimum system requirements

| Item | Minimum | Recommended (≈100 users) |
|---|---|---|
| CPU | 2 vCPU x64 (the SQL Server Linux container image is x64 only) | 4 vCPU |
| RAM | 4 GB (app + SQL Server on one host) | 8–16 GB |
| Disk | 20 GB + screenshot storage | 100 GB SSD + object storage |
| OS | Windows Server 2019+, or Linux with Docker (Ubuntu 22.04+, Debian 12+, RHEL 9+) | Same |
| Runtime | .NET 10 (ASP.NET Core Runtime), or the Docker image | Same |
| Database | SQL Server 2019+ (Express edition is enough for small teams; its 10 GB limit applies to data only, since images are stored outside the database) | SQL Server 2022 Standard, or Azure SQL |
| External access / TLS | Cloudflare Tunnel (free Cloudflare account + a domain on Cloudflare), **or** an Nginx proxy with a valid TLS certificate. HTTPS is required; the web server itself is never exposed directly. | Same; add Cloudflare Access for admin pages |
| Email | SMTP server for invitations and password resets | Same |
| AI (optional) | None | OpenAI-compatible endpoint, or Ollama on a GPU host |

**Storage estimate:** about 150–400 KB per step (WebP original + thumbnail). For example, 1,000 guides × 20 steps ≈ 3–8 GB.

### 28.3 Client — minimum requirements

| Component | Minimum |
|---|---|
| Browser extension | Chrome 120+ or Edge 120+ (Manifest V3); Firefox 142+ from v1 (ADR 0048: the first with `data_collection_permissions`; 128 and 140 ESR are out of support) |
| Desktop recorder (v1) | Windows 10 22H2 or Windows 11, x64 or ARM64; self-contained .NET 10 WPF build with DevExpress v26.1 (no separate runtime or licence needed by end users) |
| Desktop recorder (v2) | macOS 13+ (Screen Recording and Accessibility permissions); separate app, not WPF |
| Web app / viewer | Latest two versions of Chrome, Edge, Firefox and Safari; mobile viewer on iOS 16+ / Android 10+ |
| Screen | 1280×720 minimum for the editor; viewer works down to 360 px wide |

### 28.4 Developer environment — minimum requirements

- .NET 10 SDK
- Node.js 22 LTS (extension build only)
- SQL Server 2019+ (LocalDB, Developer edition, or the Docker image)
- Docker Desktop or Podman
- Visual Studio 2026 / VS Code / Rider
- Git
- DevExpress v26.1 WPF licence — **only** for work on the desktop recorder
- `cloudflared` or an Nginx proxy — only for testing external access

---

## 29. Suggested tech stack

| Layer | Choice | Notes |
|---|---|---|
| Web server | **ASP.NET Core 10** (Razor Pages / MVC + Minimal API endpoints) | One project for UI and API to start with; split later if needed. |
| Front end | **Bootstrap 5.3 + jQuery 3.7** | Use SortableJS for drag-and-drop steps; a lightweight rich-text editor (e.g. Quill or TinyMCE community edition). |
| Image annotation | Fabric.js or Konva.js on a `<canvas>` | Store annotations as JSON layers (IMG-08). |
| Database | **Microsoft SQL Server** via **EF Core 10** | Use SQL Server Full-Text Search for LIB-02 and the vector type in SQL Server 2025 / Azure SQL for semantic search later. |
| Background jobs | `BackgroundService` + queue table | Thumbnails, OCR, AI, exports. |
| File storage | `IBlobStore` abstraction → local disk or Azure Blob | Serve through signed URLs (SEC-15). |
| Authentication | ASP.NET Core Identity + OpenIddict (OIDC server for the extension and API) | Microsoft.Identity.Web for Entra ID; Sustainsys.Saml2 for SAML. |
| Real-time | SignalR | Notifications, export progress, future co-editing. |
| PDF export | Playwright (headless Chromium print-to-PDF) or QuestPDF | **Check QuestPDF's licence terms** for your distribution model (OSS-11). |
| Word / PowerPoint export | Open XML SDK | MIT licensed. |
| OCR | Tesseract (via a .NET wrapper) or Windows.Media.Ocr | Local and private (PRV-10). |
| AI | Microsoft.Extensions.AI (`IChatClient`) | One abstraction for OpenAI, Azure OpenAI, Ollama and others (AI-01). |
| Browser extension | TypeScript, Manifest V3, built with Vite | Must be JavaScript/TypeScript; C# is not an option here. jQuery is not needed inside content scripts — keep them dependency-free and small. |
| Desktop recorder | .NET 10 WPF (Windows) with DevExpress v26.1 | Windows.Graphics.Capture for screenshots. |
| Testing | xUnit, Testcontainers (SQL Server), Playwright | |
| Docker Connections | Internal only web server visible externally through either Cloudflare tunnel or Nginx Proxy | |
| Packaging | Docker (Linux), MSIX/MSI (desktop), zip for IIS | |

**Notes on these choices**

- **DevExpress is commercial.** Anyone who builds the desktop recorder from source needs their own DevExpress v26.1 WPF licence. Compiled apps can be redistributed royalty-free, so end users are not affected. Keep the recorder in its own solution so everyone else can build the server and extension without DevExpress (see OSS-13).
- **WPF is Windows-only.** A macOS or Linux recorder (DSK-08, DSK-09) would be a separate app built with different technology.
- **No ports exposed.** The web container publishes no ports to the host, and the databases are on the operator's own SQL Server. All external traffic comes in through the Cloudflare Tunnel (DEP-15, DEP-16, DEP-18; ADR 0088).

---

## 30. Release roadmap summary

| Release | Theme | Key feature groups |
|---|---|---|
| **v0.1 — MVP** | "Record, edit, share" for web apps | CAP (core), GEN (templates), EDT/IMG basics, PDF + Markdown export, accounts, Docker install behind Cloudflare Tunnel or Nginx proxy |
| **v0.5** | Make it team-ready | Folders, tags, permissions, comments, OIDC SSO, auto-redaction, audit log, Firefox, managed extension configuration, Azure Blob storage |
| **v1.0 — Parity** | Credible Scribe replacement | Windows desktop recorder (WPF + DevExpress), AI (pluggable), Pages, version history, analytics, approvals, Word/HTML export, extension side panel |
| **v1.x** | Enterprise | SAML, SCIM, retention policies, Teams/Slack/Confluence integrations |
| **v2.0 — Beyond Scribe** | Differentiators | Interactive walkthroughs, stale-guide detection, MCP server, workflow intelligence, Git sync, Playwright export, macOS recorder (separate app), translation |

---

## Change log

| Version | Changes |
|---|---|
| 0.5 | Added SEC-20 (honey traps), `v1` (ADR 0091). |
| 0.4 | Aligned with the v1 build brief (ADR 0019): added SEC-18 (Microsoft-only sign-in), SEC-19 (certificate credential for Entra ID) and ADM-11 (client secret expiry warning), all `v1`; managed extension configuration (ADM-08) moved from v1.x to v0.5 in the roadmap; noted the maintainer's deferrals: a second interface language (L10N-01 ships English only), the documentation site (OSS-07) and the MSI installer (DSK-10 ships MSIX only). |
| 0.3 | Aligned with the v0.1 build brief (ADR 0003): added SEC-16 (Microsoft Entra ID sign-in) and SEC-17 (password policy from configuration); CAP-17, GEN-07, IMG-08 and SEC-11 moved to `MVP`; CAP-10 split, with keyboard shortcuts moved to the new CAP-26 (`v1`); SEC-04 narrowed to non-Microsoft providers; ADM-10 reworded to configuration-file email settings with a read-only admin panel; ANL-07 interpretation noted. Licence chosen: AGPL-3.0 (OSS-01). |
| 0.2 | Tech stack updated: background jobs use `BackgroundService` + queue table only (Hangfire dropped); file storage limited to local disk or Azure Blob (S3 dropped); desktop recorder is WPF + DevExpress v26.1 (Avalonia and FlaUI dropped); new Docker Connections row (internal-only web server, exposed through Cloudflare Tunnel or Nginx proxy). Added DEP-15 to DEP-18, DSK-14 and OSS-13; updated DEP-01, DEP-03, DEP-06, DSK-08, DSK-09, OSS-11, minimum requirements and roadmap to match. Corrected the server CPU requirement to x64 (the SQL Server container image is x64 only). |
| 0.1 | First version. |

*Document version 0.4 — a starting backlog. Adjust priorities to your own goals and capacity.*
