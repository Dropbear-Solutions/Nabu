# OWASP ASVS 5.0 level 2: Nabu's record (NFR-09)

Nabu's security target is level 2 of the OWASP [Application Security Verification Standard
5.0.0](https://owasp.org/www-project-application-security-verification-standard/) (May 2025). This page goes through
every level 1 and level 2 requirement and says how Nabu meets it, with the code, test or document that shows it. The
requirement texts below are short paraphrases; the standard's own wording is in its
[CSV](https://github.com/OWASP/ASVS/blob/v5.0.0/5.0/docs_en/OWASP_Application_Security_Verification_Standard_5.0.0_en.csv).
The hardening this review led to is [ADR 0073](../adr/0073-asvs-level-2-hardening.md).

**Scope:** the Nabu server (web pages, API, OpenID Connect server for the extension and the desktop recorder, jobs and
commands) and the browser extension's use of it, as shipped in the Docker image and the Windows Server package, run as
the install guides say. The Windows desktop recorder (M22), a native client, has [its own section](#the-desktop-recorder)
for the requirements that apply to it on the computer. The operator's own infrastructure (proxy, TLS, SQL Server,
backups, firewall) is covered only where Nabu's documentation tells them what to set.

**Status** is one of:

- **Met**: Nabu does it as shipped.
- **Configure**: met when the operator sets what the row names (the shipped deployment files do so where noted).
- **Partly**: part is met; the row says what is not.
- **Open**: not met; the row says why and what would close it.
- **N/A**: Nabu has no such feature.

Reviewed for v1.0 on 8 December 2026, and the desktop recorder on 9 December 2026. Review it again for every minor
release and whenever a chapter's subject changes (a new way to sign in, a new upload type, a new outbound connection).

## Summary

| Chapter | Met | Configure | Partly | Open | N/A |
|---|---|---|---|---|---|
| V1 Encoding and Sanitization | 22 | 0 | 0 | 0 | 5 |
| V2 Validation and Business Logic | 10 | 0 | 1 | 0 | 0 |
| V3 Web Frontend Security | 18 | 0 | 0 | 0 | 1 |
| V4 API and Web Service | 7 | 0 | 1 | 0 | 2 |
| V5 File Handling | 7 | 0 | 0 | 1 | 1 |
| V6 Authentication | 28 | 2 | 1 | 0 | 4 |
| V7 Session Management | 18 | 0 | 0 | 0 | 0 |
| V8 Authorization | 7 | 0 | 0 | 0 | 0 |
| V9 Self-contained Tokens | 6 | 0 | 0 | 0 | 1 |
| V10 OAuth and OIDC | 22 | 0 | 0 | 0 | 7 |
| V11 Cryptography | 12 | 0 | 2 | 0 | 0 |
| V12 Secure Communication | 2 | 5 | 1 | 0 | 1 |
| V13 Configuration | 10 | 3 | 0 | 0 | 0 |
| V14 Data Protection | 8 | 0 | 1 | 0 | 0 |
| V15 Secure Coding and Architecture | 13 | 0 | 0 | 0 | 0 |
| V16 Security Logging and Error Handling | 13 | 1 | 2 | 0 | 0 |
| V17 WebRTC | 0 | 0 | 0 | 0 | 7 |
| **All 253 level 1 and 2 requirements** | **203** | **11** | **9** | **1** | **29** |

Rows marked "–" in the tables are guidance and are not counted. The open and partly met requirements, and what
closes each, are listed under [What is not met](#what-is-not-met). The desktop recorder's rows are counted in
[their own section](#the-desktop-recorder), not in this table.

## V1 Encoding and Sanitization

| ID | L | Requirement | Status | How |
|---|---|---|---|---|
| 1.1.1 | 2 | Decode input to canonical form once, before processing | Met | ASP.NET Core decodes the URL, form and JSON once in model binding; Nabu never decodes again. |
| 1.1.2 | 2 | Encode output as the last step before the interpreter | Met | Data is stored as typed; Razor encodes when it renders, System.Text.Json when it writes. |
| 1.2.1 | 1 | Context-appropriate output encoding | Met | Razor HTML-encodes every value. Rich text is rendered raw only after the server's allow-list sanitiser (SEC-14); comments go through Nabu's Markdown-lite renderer, which escapes (ADR 0040). |
| 1.2.2 | 1 | Encode data in URLs; only safe URL schemes | Met | URLs are built with the routing and `QueryHelpers`; the sanitiser and Markdown-lite allow `http`, `https` and `mailto` links only. |
| 1.2.3 | 1 | Encode data in JavaScript and JSON | Met | Data reaches scripts as encoded `data-` attributes or JSON from the API; inline scripts carry no data (CSP nonces). |
| 1.2.4 | 1 | Parameterised queries | Met | EF Core LINQ; the few raw statements (full-text search, ADR 0070) are constants with parameters, and the EF1002/EF1003 analysers fail the build on interpolated SQL. |
| 1.2.5 | 1 | No OS command injection | Met | The only program started is Tesseract (OCR), with `ProcessStartInfo.ArgumentList`, no shell, and arguments Nabu makes itself (`TesseractOcrEngine`). |
| 1.2.6 | 2 | LDAP injection | N/A | No LDAP. |
| 1.2.7 | 2 | XPath injection | N/A | No XPath. |
| 1.2.8 | 2 | LaTeX | N/A | No LaTeX. |
| 1.2.9 | 2 | Escape regular-expression characters | Met | Input never becomes a regular expression, except the redaction patterns admins write on purpose, which run with a 250 ms timeout (`SensitiveText.PatternTimeout`). Search words become quoted full-text terms (`SearchTerms`). |
| 1.3.1 | 1 | Sanitise WYSIWYG HTML with a library | Met | HtmlSanitizer with an allow-list, before storing and before showing (SEC-14, ADR 0011). |
| 1.3.2 | 1 | No `eval` or dynamic code | Met | No `eval` or `new Function`; the CSP has no `unsafe-eval` (`PlatformTests`). |
| 1.3.3 | 2 | Sanitise before dangerous contexts | Met | Per context: HTML sanitiser, plain-text extraction for search, file names cleaned for downloads and exports. |
| 1.3.4 | 2 | SVG scriptable content | Met | SVG is not accepted: uploaded images are decoded and re-encoded as raster images (SkiaSharp, ADR 0009, 0027). |
| 1.3.5 | 2 | Scriptable template content (Markdown, CSS, XSL) | Met | Markdown-lite is Nabu's own renderer with no HTML pass-through; users cannot supply CSS, XSL or templates. Brand colours are validated hex values (ADR 0066). |
| 1.3.6 | 2 | SSRF protection | Met | The only user-chosen destination is a webhook: `https` only by default, every resolved address checked against private, loopback, link-local and metadata ranges at each delivery, no redirects followed (ADR 0065). Identity providers are operator configuration. |
| 1.3.7 | 2 | Template injection | Met | No user-supplied templates; step text is made from fixed resource strings with user text as arguments only (ADR 0029). |
| 1.3.8 | 2 | JNDI | N/A | Not Java. |
| 1.3.9 | 2 | Memcache | N/A | No memcache. |
| 1.3.10 | 2 | Format strings | Met | Format strings come only from the code and resource files; a malformed translation falls back to English (`TextTemplate`). |
| 1.3.11 | 2 | Mail injection | Met | MimeKit and Microsoft Graph build messages from structured fields and encode headers; addresses are validated. |
| 1.4.1 | 2 | Memory-safe string operations | Met | Managed .NET code. Native code is limited to SkiaSharp and Tesseract (a separate process), both kept up to date by the dependency gate (ADR 0072). |
| 1.4.2 | 2 | Integer overflow | Met | Checked sizes and ranges on every upload and paging parameter; managed arithmetic. |
| 1.4.3 | 2 | Use-after-free | Met | Managed memory; `using` for disposables. |
| 1.5.1 | 1 | XML parsers without external entities | Met | Nabu parses no untrusted XML; .NET's XML readers prohibit DTDs by default. Word files are written, not read. |
| 1.5.2 | 2 | Safe deserialisation | Met | System.Text.Json into fixed types, no type names from input; no `BinaryFormatter`. |

## V2 Validation and Business Logic

| ID | L | Requirement | Status | How |
|---|---|---|---|---|
| 2.1.1 | 1 | Documented input validation rules | Met | Each input model's attributes and checks; the API's are in its OpenAPI document and reference page (ADR 0064). |
| 2.1.2 | 2 | Documented rules for combined items | Partly | Enforced in code and described in the ADRs (recording chunks, approvals, sharing levels); there is no single list. |
| 2.1.3 | 2 | Documented business limits | Met | Upload sizes, rate limits, retention and job limits are in [install.md](../install.md) and ADRs 0009, 0032, 0045. |
| 2.2.1 | 1 | Positive validation | Met | Types, ranges, lengths and allow-lists on every input. |
| 2.2.2 | 1 | Validation on the server | Met | Browser checks (password rules, forms) are conveniences; the server checks again. |
| 2.2.3 | 2 | Related items combined reasonably | Met | For example dates in order, a folder in the same workspace, a step in the same guide. |
| 2.3.1 | 1 | Flows in order | Met | Recording sessions, chunk uploads (ADR 0045), first-run setup, invitations, two-factor set-up and approvals check their state on the server. |
| 2.3.2 | 2 | Limits as documented | Met | As 2.1.3. |
| 2.3.3 | 2 | Transactions | Met | A change and its events are saved in one transaction (outbox, ADR 0022); retries repeat the whole unit. |
| 2.3.4 | 2 | Locking against double use | Met | Row versions on guides, pages and steps; jobs are claimed with row locks (ADR 0032). |
| 2.4.1 | 2 | Anti-automation | Met | Rate limits per address and per person (sign-in, uploads, share links, API; SEC-11), account lockout, bulk work as queued jobs. |

## V3 Web Frontend Security

| ID | L | Requirement | Status | How |
|---|---|---|---|---|
| 3.2.1 | 1 | Responses rendered only in the intended context | Met | Uploaded files are served through signed media links with `Content-Security-Policy: default-src 'none'; sandbox` and `nosniff`; downloads are attachments (ADR 0009). |
| 3.2.2 | 1 | Untrusted text shown as text | Met | Scripts insert text with `.text()` or `textContent`; rich text is sanitised on the server. |
| 3.3.1 | 1 | Secure cookies with `__Host-` or `__Secure-` | Met | Every cookie is `__Host-` (sign-in, two-factor, external sign-in, antiforgery, workspace, TempData, share-link unlock); the OpenID Connect correlation and nonce cookies are `__Secure-` (ADR 0073; `SessionLifetimeTests`, `LinkProtectionTests`). |
| 3.3.2 | 2 | SameSite per purpose | Met | `Lax` for Nabu's cookies; the provider handlers' own cookies use `None`, as a cross-site return needs. |
| 3.3.3 | 2 | `__Host-` unless shared | Met | As 3.3.1; the `__Secure-` cookies live on the callback path. |
| 3.3.4 | 2 | HttpOnly | Met | All of Nabu's cookies are HttpOnly; none is read by scripts. |
| 3.4.1 | 1 | HSTS for at least a year | Met | One year with `includeSubDomains` on every HTTPS response (ADR 0073); the `Hsts` section changes it. |
| 3.4.2 | 1 | CORS restricted | Met | No CORS policy: nothing is shared with other origins (the extension uses its host permission). |
| 3.4.3 | 2 | CSP with `object-src` and `base-uri 'none'` | Met | `default-src 'self'`, script nonces, `object-src 'none'`, `base-uri 'none'`, `frame-ancestors` (SEC-14, ADR 0073; `PlatformTests`). |
| 3.4.4 | 2 | `nosniff` everywhere | Met | `SecurityHeadersMiddleware` on every response. |
| 3.4.5 | 2 | Referrer policy | Met | `same-origin`, so share-link tokens never reach other sites. |
| 3.4.6 | 2 | `frame-ancestors` | Met | `'self'`, plus a workspace's allowed sites on embed pages only (ADR 0060). |
| 3.5.1 | 1 | Cross-site requests rejected | Met | Antiforgery tokens on every form and on API calls made with the sign-in cookie (`ApiAntiforgeryFilter`); `SameSite=Lax`. |
| 3.5.2 | 1 | Preflight-dependent functions | Met | The API takes JSON, which needs a preflight cross-origin, and has no CORS. |
| 3.5.3 | 1 | Sensitive functions not on GET | Met | Every change is a POST, PUT, PATCH or DELETE, signing out included. |
| 3.5.4 | 2 | Separate applications on separate hostnames | Met | Nabu is one application; uploaded content is sandboxed (3.2.1). |
| 3.5.5 | 2 | `postMessage` checked | N/A | Nabu's pages neither send nor receive messages. |
| 3.7.1 | 2 | Supported client technology only | Met | HTML, CSS and JavaScript; no plug-ins. |
| 3.7.2 | 2 | Redirects only to allowed places | Met | Return addresses must be local (`LocalRedirect`); the only external redirects go to configured identity providers and the extension's registered redirect URIs. |
| HSTS preload | – | (guidance) | Configure | `preload` stays off; the domain's owner decides. |

## V4 API and Web Service

| ID | L | Requirement | Status | How |
|---|---|---|---|---|
| 4.1.1 | 1 | Content-Type matches the content | Met | Set by ASP.NET Core with a charset for text; files are served with their checked type and `nosniff`. |
| 4.1.2 | 2 | Only user-facing endpoints redirect to HTTPS | Met | Pages redirect; the API and token endpoints answer 400 over plain HTTP (ADR 0073; `RequireHttpsTests`). |
| 4.1.3 | 2 | Intermediary headers not overridable | Met | Forwarded headers only from configured trusted proxies; public addresses come from `PublicBaseUrl`, never `Host` (DEP-18). |
| 4.2.1 | 2 | No request smuggling | Met | Kestrel and IIS reject conflicting `Content-Length` and `Transfer-Encoding`; the supported proxies normalise requests. |
| 4.3.1 | 2 | GraphQL limits | N/A | No GraphQL. |
| 4.3.2 | 2 | GraphQL introspection | N/A | No GraphQL. |
| 4.4.1 | 1 | WebSockets over TLS | Met | SignalR runs on the same HTTPS origin. |
| 4.4.2 | 2 | WebSocket `Origin` checked | Partly | Not checked by SignalR; a page on another site cannot use a visitor's sign-in for a WebSocket, because the sign-in cookie is `SameSite=Lax` and every hub requires sign-in. |
| 4.4.3 | 2 | WebSocket session tokens follow session rules | Met | Hubs use the sign-in cookie's session. |
| 4.4.4 | 2 | WebSocket tokens from the HTTPS session | Met | As 4.4.3. |

## V5 File Handling

| ID | L | Requirement | Status | How |
|---|---|---|---|---|
| 5.1.1 | 2 | Documented file types and sizes | Met | Screenshots (PNG, JPEG, WebP; up to 25 MB), page videos (MP4, up to 90 MB), avatars and logos ([install.md](../install.md), ADR 0009, 0059, 0066). |
| 5.2.1 | 1 | Size limits | Met | Request size limits per endpoint; chunked recording uploads with per-chunk and per-recording limits (ADR 0045). |
| 5.2.2 | 1 | Extension matches content | Met | Images are decoded and re-encoded (SkiaSharp); videos must start with an MP4 `ftyp` box (`PageService.IsMp4`). |
| 5.2.3 | 2 | Compressed files checked before extraction | N/A | People cannot upload archives; only the operator's `workspace import` reads one, a file they chose. |
| 5.3.1 | 1 | Uploads never executed | Met | Files live in the blob store outside the web root and are served as data. |
| 5.3.2 | 1 | Paths from trusted data | Met | Storage keys are content hashes and IDs Nabu makes (ADR 0026, 0027); no user-supplied name reaches a path. |
| 5.4.1 | 2 | Download file names | Met | Names come from cleaned guide titles, in `Content-Disposition`. |
| 5.4.2 | 2 | File names encoded in headers | Met | ASP.NET Core encodes them (RFC 6266). |
| 5.4.3 | 2 | Antivirus scanning | Open | Not scanned. Images are re-encoded and videos checked, which leaves nothing executable; operators who need scanning scan the storage volume or container. |

## V6 Authentication

| ID | L | Requirement | Status | How |
|---|---|---|---|---|
| 6.1.1 | 1 | Documented brute-force controls without malicious lockout | Met | Lockout for 15 minutes after 5 failures, per account, plus per-address rate limits (ADR 0009, SEC-11; `Identity:Lockout`). Lockout is temporary, so it cannot shut someone out for good. |
| 6.1.2 | 2 | Documented context words | Met | ADR 0073: "nabu", the person's email address and its parts, and their name. |
| 6.1.3 | 2 | Every authentication pathway documented | Met | [sign-in.md](../sign-in.md), ADRs 0008, 0010, 0036 to 0039: password with optional authenticator app, Microsoft, other OpenID Connect providers, the extension's tokens, personal access tokens and API keys. |
| 6.2.1 | 1 | At least 8 characters | Met | 12 by default; below 8 stops the server starting (`PasswordPolicyTests`). |
| 6.2.2 | 1 | Users can change their password | Met | **Change password**. |
| 6.2.3 | 1 | Change needs the current password | Met | Current and new password. |
| 6.2.4 | 1 | Top 3,000 common passwords refused | Partly | Nabu's own word list and pattern checks, plus the operator's list (`Identity:Password:BlockListPath`); a large public list is not shipped (licence decision, ADR 0073). |
| 6.2.5 | 1 | No composition rules | Met | Length and 4 different characters only (ADR 0073). |
| 6.2.6 | 1 | Masked password fields | Met | `type="password"`. |
| 6.2.7 | 1 | Paste and password managers allowed | Met | Nothing blocks paste; `autocomplete` is `current-password` or `new-password`. |
| 6.2.8 | 1 | Passwords checked as typed | Met | No trimming, truncation or case change. |
| 6.2.9 | 2 | 64 characters and more allowed | Met | No maximum beyond the form limit (megabytes). |
| 6.2.10 | 2 | No periodic rotation | Met | Passwords never expire. |
| 6.2.11 | 2 | Context words refused | Met | `GuessablePasswords` (ADR 0073; `GuessablePasswordsTests`). |
| 6.2.12 | 2 | Breached passwords refused | Configure | `Identity:Password:BreachedPasswordCheck:Enabled` (off by default, maintainer decision Q14) checks new passwords against Have I Been Pwned's range API, sending the first five characters of the SHA-1 only, and fails open; or an operator loads a breached-password list as the block list. |
| 6.3.1 | 1 | Brute-force controls in place | Met | As 6.1.1, for passwords, authenticator codes and recovery codes (`TwoFactorTests`). |
| 6.3.2 | 1 | No default accounts | Met | The first account is made with a one-time setup code from the server's log (ADR 0008). |
| 6.3.3 | 2 | Multi-factor sign-in required | Configure | Required server-wide with `Authentication:LocalAccounts:Require2fa=true`, per workspace in its settings, or by signing in through a provider that requires it ([sign-in.md](../sign-in.md)). |
| 6.3.4 | 2 | No undocumented pathways | Met | Every pathway passes the same checks (deactivated, locked out, confirmed; `NabuSignInManager.CanSignInAsync`). |
| 6.4.1 | 1 | Initial codes random and short-lived | Met | Setup code, invitations and password-reset links are random, single-use and expire (resets after 3 hours). |
| 6.4.2 | 1 | No hints or secret questions | Met | None. |
| 6.4.3 | 2 | Password reset keeps multi-factor | Met | A reset leaves two-factor sign-in on; the next sign-in still asks for a code. |
| 6.4.4 | 2 | Lost factor needs identity proofing | Met | No self-service bypass; the operator resets two-factor sign-in after checking who is asking (`user reset-2fa`, [sign-in.md](../sign-in.md)). |
| 6.5.1 | 2 | One-time codes used once | Met | Authenticator codes accepted once (ADR 0036); recovery codes once (`RecoveryCodeStorageTests`). |
| 6.5.2 | 2 | Lookup secrets hashed | Met | Recovery codes are salted PBKDF2 hashes (ADR 0073). |
| 6.5.3 | 2 | Secrets from a CSPRNG | Met | `RandomNumberGenerator` for authenticator keys and recovery codes. |
| 6.5.4 | 2 | At least 20 bits of entropy | Met | Recovery codes about 50 bits; authenticator codes 6 digits. |
| 6.5.5 | 2 | Code lifetimes | Met | 30-second authenticator steps, one step either side accepted for clock drift as RFC 6238 allows. |
| 6.6.1 | 2 | SMS and phone codes | N/A | No phone factors. |
| 6.6.2 | 2 | Out-of-band codes bound to the request | N/A | No out-of-band factors. |
| 6.6.3 | 2 | Out-of-band codes rate limited | N/A | No out-of-band factors. |
| 6.8.1 | 2 | Identities namespaced per provider | Met | Linked by provider and subject; Microsoft as tenant and object ID, never the email address (ADR 0010, 0036). |
| 6.8.2 | 2 | Assertion signatures validated | Met | The OpenID Connect handler validates ID token signatures with the provider's published keys. |
| 6.8.3 | 2 | SAML replay | N/A | No SAML. |
| 6.8.4 | 2 | Provider's strength and recency checked | Met | The ID token's `auth_time` decides whether the sign-in is recent enough for sensitive changes; without it, the moment of sign-in counts (documented fallback, ADR 0073; `MicrosoftSignInTests`). |

## V7 Session Management

| ID | L | Requirement | Status | How |
|---|---|---|---|---|
| 7.1.1 | 2 | Documented timeouts, justified against NIST | Met | 14 days idle, 30 days in all, configurable, and why (ADR 0073). |
| 7.1.2 | 2 | Documented concurrent sessions | Met | No limit; every browser and extension sign-in is listed on **Sessions**, where each can be ended (ADR 0038, 0073). |
| 7.1.3 | 2 | Federated sessions documented | Met | A provider sign-in starts a Nabu session with Nabu's own limits; signing out of Nabu does not sign out of the provider, and Nabu asks the provider again when a change needs a fresh sign-in (ADR 0073). |
| 7.2.1 | 1 | Tokens checked by the server | Met | Server-side sessions (ADR 0038); tokens checked on every request. |
| 7.2.2 | 1 | Tokens generated, not static | Met | Every session, token and key is generated. |
| 7.2.3 | 1 | Reference tokens random, 128 bits | Met | The cookie carries a random session ID sealed with Data Protection (authenticated encryption), so it cannot be guessed or made; personal access tokens and API keys are 256-bit random. |
| 7.2.4 | 1 | New token at every sign-in | Met | A new sign-in ends the browser's old session and starts one under a new key (ADR 0073; `SessionLifetimeTests`). |
| 7.3.1 | 2 | Inactivity timeout | Met | `Identity:Sessions:IdleTimeout`, 14 days. |
| 7.3.2 | 2 | Absolute lifetime | Met | `Identity:Sessions:AbsoluteLifetime`, 30 days, for browsers and the extension. |
| 7.4.1 | 1 | Terminated sessions unusable | Met | Signing out deletes the session; revoked extension authorizations stop their access tokens at once. |
| 7.4.2 | 1 | Sessions end when an account is disabled | Met | Deactivation and deletion end every session and revoke the extension's tokens (ADR 0035). |
| 7.4.3 | 2 | Other sessions end after a factor change | Met | A new or reset password and every two-factor change sign out every other browser and extension. |
| 7.4.4 | 2 | Visible sign-out | Met | **Sign out** in the account menu on every signed-in page. |
| 7.4.5 | 2 | Administrators can end sessions | Met | `user sign-out <email>` and `user sign-out --all --yes` for the operator; **Sign out everywhere** on the Members page and `POST /api/v1/workspace/members/{userId}/sign-out` for workspace owners and admins (ADRs 0073, 0075). |
| 7.5.1 | 2 | Re-authentication before sensitive changes | Met | Adding a password, linking or unlinking a sign-in method, creating tokens and keys, downloading one's data and deleting one's account need a sign-in from the last 15 minutes; password and two-factor changes ask for the password (ADR 0073). |
| 7.5.2 | 2 | View and end sessions after re-authenticating | Met | **Sessions**, with a fresh sign-in to end any but one's own. |
| 7.6.1 | 2 | Relying party and provider sessions behave as documented | Met | As 7.1.3. |
| 7.6.2 | 2 | Sessions start by explicit action | Met | Only by pressing a sign-in button; the extension's sign-in starts when the person asks it to. |
| 7.3.x | – | AAL2 timing | Configure | `IdleTimeout` 00:30:00 and `AbsoluteLifetime` 12:00:00 give NIST AAL2's limits. Guidance, not counted. |

## V8 Authorization

| ID | L | Requirement | Status | How |
|---|---|---|---|---|
| 8.1.1 | 1 | Documented access rules | Met | Roles, folders, shares and guest access (ADR 0011, 0025, 0059). |
| 8.1.2 | 2 | Documented field-level rules | Met | Responses are built per reader; ADR 0025 says what each level sees and changes. |
| 8.2.1 | 1 | Function-level access | Met | Every page and endpoint has a policy; the fallback policy requires sign-in. |
| 8.2.2 | 1 | Object-level access (IDOR) | Met | Every guide, page, folder, step, comment and file goes through the permission service; anything else answers 404 (tests per role). |
| 8.2.3 | 2 | Field-level access | Met | Input models list what each action changes; responses carry nothing a reader may not see. |
| 8.3.1 | 1 | Enforced on the server | Met | Client-side checks only hide buttons. |
| 8.4.1 | 2 | Tenant isolation | Met | Every query is filtered by workspace; another workspace's IDs answer 404 (`GuideIdorTests` and the per-role tests). |
| 8.2.x | – | API scopes | Met | Tokens and keys reach only the endpoints of their scopes (ADR 0037). Guidance, not counted. |

## V9 Self-contained Tokens

| ID | L | Requirement | Status | How |
|---|---|---|---|---|
| 9.1.1 | 1 | Signature or MAC checked first | Met | OpenIddict validates access tokens; media links carry an HMAC-SHA256 signature (ADR 0009). |
| 9.1.2 | 1 | Algorithm allow-list, no `none` | Met | Fixed by Nabu's key configuration (RS256 signatures, AES encryption); unsigned tokens refused. |
| 9.1.3 | 1 | Keys from trusted sources | Met | Nabu's own key ring; `jku`, `x5u` and `jwk` headers are not followed. |
| 9.2.1 | 1 | Validity period checked | Met | `exp` and `nbf`; media links' expiry. |
| 9.2.2 | 2 | Token type checked | Met | OpenIddict refuses an identity or refresh token where an access token is expected. |
| 9.2.3 | 2 | Audience checked | Met | `nabu-api`. |
| 9.2.4 | 2 | Audiences when issuers share keys | N/A | One issuer, one audience. |

## V10 OAuth and OIDC

Nabu is an OpenID Connect **client** (Microsoft and other providers), a **resource server** (the API) and an
**authorization server** for its own browser extension (OpenIddict, ADR 0010).

| ID | L | Requirement | Status | How |
|---|---|---|---|---|
| 10.1.1 | 2 | Tokens only where needed | Met | Pages get no tokens; Nabu keeps no provider tokens (`SaveTokens` off); the extension keeps its own. |
| 10.1.2 | 2 | Values bound to the transaction | Met | State, nonce and PKCE, bound to the browser by the correlation cookie. |
| 10.2.1 | 2 | CSRF protection in the code flow | Met | PKCE and state. |
| 10.2.2 | 2 | Mix-up defence | Met | Each provider has its own callback path, and its issuer is checked. |
| 10.3.1 | 2 | Audience | Met | As 9.2.3. |
| 10.3.2 | 2 | Delegated claims | Met | Scopes decide which endpoints a token reaches (`ApiScopeMiddleware`). |
| 10.3.3 | 2 | Non-reassignable identifiers | Met | `sub` is Nabu's user ID, from Nabu's own issuer. |
| 10.3.4 | 2 | Strength and recency from token claims | N/A | No API action needs them; account changes are not in the API. |
| 10.4.1 | 1 | Exact redirect URIs | Met | The extension's redirect URIs are configured and matched exactly (`ExtensionClientOptionsValidator`). |
| 10.4.2 | 1 | Codes used once | Met | OpenIddict; a reused code revokes its tokens. |
| 10.4.3 | 1 | Short-lived codes | Met | 5 minutes. |
| 10.4.4 | 1 | Only needed grants | Met | Authorization code and refresh token only. |
| 10.4.5 | 1 | Refresh token replay | Met | Rolling refresh tokens; reuse revokes the chain. |
| 10.4.6 | 2 | PKCE, no `plain` | Met | Required, S256 only. |
| 10.4.7 | 2 | Dynamic client registration | N/A | Not offered. |
| 10.4.8 | 2 | Refresh tokens expire absolutely | Met | 30 days after the extension's sign-in (ADR 0073; `SessionLifetimeTests`). |
| 10.4.9 | 2 | Tokens revocable | Met | **Sessions**, **Sign out** of an extension; the revocation endpoint. |
| 10.4.10 | 2 | Confidential clients authenticated | N/A | Public clients only: the extension and the desktop recorder. |
| 10.4.11 | 2 | Only needed scopes | Met | The client may ask for its registered scopes only. |
| 10.5.1 | 2 | ID token replay | Met | Nonce. |
| 10.5.2 | 2 | Users by `sub` | Met | As 6.8.1. |
| 10.5.3 | 2 | Issuer checked | Met | From the provider's metadata (Microsoft.Identity.Web for Entra ID). |
| 10.5.4 | 2 | ID token audience | Met | The client ID. |
| 10.5.5 | 2 | Back-channel logout | N/A | Not supported. |
| 10.6.1 | 2 | Approved response modes | Met | The code flow only; no implicit or hybrid flow. |
| 10.6.2 | 2 | Forced logout | N/A | No end-session endpoint. |
| 10.7.1 | 2 | Consent | N/A | The only clients are Nabu's own extension and desktop recorder, registered by the operator. |
| 10.7.2 | 2 | Consent screen | N/A | As 10.7.1. |
| 10.7.3 | 2 | Review and revoke consent | Met | **Sessions** lists and signs out the extensions and desktop recorders. |

## V11 Cryptography

| ID | L | Requirement | Status | How |
|---|---|---|---|---|
| 11.1.1 | 2 | Key management documented | Met | [Keys](#keys) below. |
| 11.1.2 | 2 | Cryptographic inventory | Met | [Keys](#keys) below. |
| 11.2.1 | 2 | Validated implementations | Met | .NET's `System.Security.Cryptography` (CNG on Windows, OpenSSL on Linux). |
| 11.2.2 | 2 | Crypto agility | Partly | Data Protection keys rotate every 90 days and its algorithms can change; password hashes upgrade at sign-in. The storage encryption key cannot be changed in place yet (only by exporting and importing). |
| 11.2.3 | 2 | At least 128-bit security | Partly | AES-256, SHA-256 and SHA-512, PBKDF2; new token-signing keys are RSA-3072. A key made before v1.0 is RSA-2048 (112 bits) and stays until it is replaced. |
| 11.3.1 | 1 | No ECB or weak padding | Met | AES-GCM for storage; Data Protection's AES-CBC is always followed by an HMAC (encrypt-then-MAC). |
| 11.3.2 | 1 | Approved ciphers | Met | As 11.3.1. |
| 11.3.3 | 2 | Authenticated encryption | Met | As 11.3.1. |
| 11.4.1 | 1 | Approved hashes | Met | SHA-256 and SHA-512; HMAC-SHA1 only inside authenticator codes, as RFC 6238 and every app require; no MD5. |
| 11.4.2 | 2 | Password hashing | Met | PBKDF2-HMAC-SHA512, 210,000 iterations (ADR 0073). |
| 11.4.3 | 2 | Collision-resistant hashes | Met | SHA-256 for content addresses and integrity. |
| 11.4.4 | 2 | Key derivation from passwords | Met | Share-link passwords as account passwords; keys derived from random keys use HKDF. |
| 11.5.1 | 2 | CSPRNG, 128 bits | Met | `RandomNumberGenerator`: 256-bit tokens, keys and secrets; 128-bit nonces. |
| 11.6.1 | 2 | Approved public-key algorithms | Met | RSA-3072 (RS256) for new keys, as 11.2.3. |

### Keys

| Key | Algorithm | Kept | Rotated |
|---|---|---|---|
| Data Protection key ring (cookies, sessions, two-factor secrets, share-link unlocks) | AES-256-CBC + HMAC-SHA256 | In the database; encrypted with a key derived from the storage key when storage encryption is on (ADR 0018) | Every 90 days, automatically |
| Storage encryption key (`Storage:Encryption:Key`) | AES-256-GCM per blob | Environment variable or secret, never in the database | By migrating storage (ADR 0050) |
| Token signing key (extension) | RSA-3072 (RS256); RSA-2048 if made before v1.0 | `AppSecrets` table | Not automatic |
| Token encryption key (extension) | AES-256 | `AppSecrets` table | As above |
| Media link key | HMAC-SHA256 | `AppSecrets` table | Not automatic |
| Webhook secrets | HMAC-SHA256, 256-bit | Per webhook; shown once | By the workspace admin |
| Personal access tokens and API keys | 256-bit random, stored as SHA-256 | Database (hash only) | Expire; revoked by their owner |
| Passwords | PBKDF2-HMAC-SHA512, 210,000 iterations | Database | Rehashed at sign-in when the setting grows |
| Recovery codes | PBKDF2-HMAC-SHA256, 10,000 iterations, 128-bit salt | Database, inside Data Protection | Replaced when used up or renewed |
| Authenticator secrets | 160-bit, HMAC-SHA1 (RFC 6238) | Database, inside Data Protection | When the person moves to another app |
| Analytics salt | 256-bit random | Database | Daily (ADR 0063) |

Every secret the operator gives (connection strings, client secrets, certificate passwords, storage key) comes only
from environment variables, Docker secrets or user secrets; CI rejects them in committed files
(`eng/check-config-secrets.py`).

## V12 Secure Communication

| ID | L | Requirement | Status | How |
|---|---|---|---|---|
| 12.1.1 | 1 | Current TLS versions only | Configure | TLS ends at the operator's proxy, IIS or Kestrel; allow TLS 1.2 and 1.3 only (the defaults of current nginx, Cloudflare and Windows Server 2022). |
| 12.1.2 | 2 | Recommended cipher suites | Configure | As 12.1.1. |
| 12.1.3 | 2 | Client certificates validated | N/A | Not used. |
| 12.2.1 | 1 | TLS to external services | Met | Microsoft Graph and Entra ID, providers' metadata (HTTPS required unless the operator allows otherwise for a test provider), webhooks `https` only by default, SMTP with STARTTLS by default. |
| 12.2.2 | 1 | Publicly trusted certificates | Met | Outbound TLS uses the operating system's trust store. |
| 12.3.1 | 2 | Encrypted internal connections | Configure | The Compose files encrypt the SQL Server connection (`Encrypt=True`). |
| 12.3.2 | 2 | Server certificates validated | Partly | Inside the Compose network the SQL Server certificate is not validated (`TrustServerCertificate=True`, SQL Server's own certificate); with SQL Server elsewhere, give it a trusted certificate and drop that setting ([install.md](../install.md)). |
| 12.3.3 | 2 | TLS for internal HTTP | Configure | Nabu makes no internal HTTP calls except to an OpenTelemetry collector the operator names (ADR 0053). |
| 12.3.4 | 2 | Trusted internal certificates | Configure | As 12.3.2 and 12.3.3. |

## V13 Configuration

| ID | L | Requirement | Status | How |
|---|---|---|---|---|
| 13.1.1 | 2 | Communication needs documented | Met | ADR 0054 lists every outbound connection and when it happens. |
| 13.2.1 | 2 | Backend authentication without shared static credentials | Met | Nabu's own SQL login (ADR 0023); Graph with a client secret or certificate (ADR 0039); Azure Storage with a managed identity or key (ADR 0050). |
| 13.2.2 | 2 | Least privilege | Met | `nabu_app` owns only Nabu's database and may only add and read audit entries (ADR 0023). |
| 13.2.3 | 2 | No default credentials | Met | Every password and secret must be set; the Compose files stop if one is missing. |
| 13.2.4 | 2 | Allow-list of external systems | Configure | Outbound connections are few and named (ADR 0054); webhooks refuse private addresses; enforce an egress allow-list at the firewall. |
| 13.2.5 | 2 | Server allow-list | Configure | As 13.2.4. |
| 13.3.1 | 2 | Secrets management | Met | Environment variables, Docker secrets or user secrets only; CI rejects committed secrets. |
| 13.3.2 | 2 | Least privilege for secrets | Configure | Keep `deploy/.env` and `web.env` readable by the administrator only ([install.md](../install.md)). |
| 13.4.1 | 1 | No source control metadata deployed | Met | The image holds only the published application. |
| 13.4.2 | 2 | Debug off in production | Met | The developer exception page only in Development. |
| 13.4.3 | 2 | No directory listings | Met | None. |
| 13.4.4 | 2 | No TRACE | Met | TRACE and TRACK answer 405 (ADR 0073; `PlatformTests`). |
| 13.4.5 | 2 | Documentation and monitoring endpoints | Met | The OpenAPI document and API reference are public on purpose; health endpoints say only "Healthy"; metrics are pushed, not served. |
| 13.4.6 | 3 | No version details | Met | Kestrel's and IIS's `Server` headers are removed. Level 3, not counted. |

## V14 Data Protection

| ID | L | Requirement | Status | How |
|---|---|---|---|---|
| 14.1.1 | 2 | Sensitive data classified | Met | [Data](#data) below. |
| 14.1.2 | 2 | Protection per level documented | Met | [Data](#data) below. |
| 14.2.1 | 1 | Sensitive data not in URLs | Partly | Tokens and keys go in headers. Share links, invitations and password-reset links carry a token in the address by design (they are links to send); `Referrer-Policy: same-origin` keeps them from other sites, and each can be revoked or expires. |
| 14.2.2 | 2 | Not cached by servers | Met | No server-side output cache; responses are `no-store` unless they say otherwise. |
| 14.2.3 | 2 | Not sent to untrusted parties | Met | No third-party scripts, fonts, trackers or CDNs; analytics are Nabu's own (ADR 0063). |
| 14.2.4 | 2 | Controls per level | Met | As [Data](#data). |
| 14.3.1 | 1 | Client data cleared at sign-out | Met | `Clear-Site-Data: "cache", "storage"` (ADR 0073). |
| 14.3.2 | 2 | Anti-caching headers | Met | `no-store` by default (`PlatformTests`). |
| 14.3.3 | 2 | No sensitive data in browser storage | Met | `sessionStorage` holds only one-off messages; the extension keeps only its tokens. |

### Data

| Class | Examples | Protection |
|---|---|---|
| Secret | Passwords, recovery codes, tokens, keys, client secrets | Hashed or encrypted at rest; shown once; never logged; only in request bodies and headers. |
| Confidential | Screenshots, guides, pages, comments, exports | Permission checks on every read; signed short-lived media links; sensitive text blurred before anyone else sees it (ADR 0042); optional encryption at rest (SEC-10); trash and retention (ADR 0031). |
| Personal | Names, email addresses, avatars, sessions' browsers and addresses, audit entries | Export and erasure (ADM-09); analytics without names in the private modes (ADR 0063); retention for sessions and webhook logs. |
| Public | Shared guides opened by anyone with the link | Revocable links, optional password and expiry (ADR 0060). |

## V15 Secure Coding and Architecture

| ID | L | Requirement | Status | How |
|---|---|---|---|---|
| 15.1.1 | 1 | Remediation time frames documented | Met | [SECURITY.md](../../SECURITY.md). |
| 15.1.2 | 2 | Inventory of components | Met | CycloneDX SBOMs with each release and image (ADR 0072). |
| 15.1.3 | 2 | Resource-heavy functions documented | Met | Exports, PDF rendering, OCR, bulk actions and imports run as jobs with limits (ADR 0017, 0032, 0042, 0061). |
| 15.2.1 | 1 | Components within their time frames | Met | The dependency gate on every push, weekly and before each release (ADR 0072). |
| 15.2.2 | 2 | Availability defences | Met | Queued jobs with worker limits, rate limits, timeouts (OCR, patterns, webhooks). |
| 15.2.3 | 2 | No test or sample code in production | Met | Test helpers live in test projects; unfinished features are off (ADR 0020). |
| 15.3.1 | 1 | Only the needed fields returned | Met | Responses are purpose-built records. |
| 15.3.2 | 2 | Redirects not followed by the backend | Met | Webhooks follow none (ADR 0065). |
| 15.3.3 | 2 | Mass assignment | Met | Input models per action. |
| 15.3.4 | 2 | Client address from trusted fields | Met | Forwarded headers only from trusted proxies (DEP-18). |
| 15.3.5 | 2 | Strict types | Met | C# types; `===` in scripts. |
| 15.3.6 | 2 | Prototype pollution | Met | Scripts never merge untrusted objects. |
| 15.3.7 | 2 | Parameter pollution | Met | One value per field in binding; lists only where expected. |

## V16 Security Logging and Error Handling

| ID | L | Requirement | Status | How |
|---|---|---|---|---|
| 16.1.1 | 2 | Logging inventory | Met | [observability.md](../observability.md) (logs, traces, metrics) and the audit log (ADR 0023, 0044). |
| 16.2.1 | 2 | Who, what, when, where | Met | Audit entries record time, actor, address, target and details; with OpenTelemetry on, logs are tied to the request's trace (ADR 0053), and error pages show the request ID. |
| 16.2.2 | 2 | UTC timestamps | Met | UTC everywhere. |
| 16.2.3 | 2 | Documented destinations only | Met | Standard output, OpenTelemetry when enabled, and the audit database. |
| 16.2.4 | 2 | Machine-readable logs | Met | Structured logging; OTLP. |
| 16.2.5 | 2 | Sensitive data kept out | Met | No passwords, tokens, keys or message contents; a failed sign-in for an unknown address is recorded without the address. |
| 16.3.1 | 2 | Every authentication logged | Met | Sign-ins, failures, lockouts and sign-outs, with the method (password, authenticator, recovery code, Microsoft, provider). |
| 16.3.2 | 2 | Failed authorization logged | Partly | ASP.NET Core logs refusals; they are not in the audit log. |
| 16.3.3 | 2 | Security events and bypass attempts | Partly | Lockouts, failed sign-ins, wrong share-link passwords and rate-limit refusals are logged; antiforgery failures only by ASP.NET Core. |
| 16.3.4 | 2 | Unexpected errors | Met | Unhandled exceptions, failed deliveries and failed jobs are logged. |
| 16.4.1 | 2 | Log injection | Met | Values are structured fields, never concatenated. |
| 16.4.2 | 2 | Logs protected | Met | The audit database accepts additions only from Nabu (ADR 0023). |
| 16.4.3 | 2 | Logs sent to a separate system | Configure | OpenTelemetry to the operator's collector (ADR 0053); Docker's log driver. |
| 16.5.1 | 2 | Generic error messages | Met | A friendly error page and Problem Details without internals in production. |
| 16.5.2 | 2 | Degrades gracefully | Met | Email and webhooks are retried by jobs; readiness reports the database and storage; OCR turns itself off when Tesseract is missing. |
| 16.5.3 | 2 | Fails closed | Met | Authorization denies by default; an exception never grants access. |

## V17 WebRTC

| ID | L | Requirement | Status | How |
|---|---|---|---|---|
| 17.1.1 | 2 | TURN relays | N/A | No WebRTC. |
| 17.2.1 | 2 | DTLS keys | N/A | No WebRTC. |
| 17.2.2 | 2 | DTLS ciphers | N/A | No WebRTC. |
| 17.2.3 | 2 | SRTP authentication | N/A | No WebRTC. |
| 17.2.4 | 2 | Malformed SRTP | N/A | No WebRTC. |
| 17.3.1 | 2 | Signalling floods | N/A | No WebRTC. |
| 17.3.2 | 2 | Malformed signalling | N/A | No WebRTC. |

## The desktop recorder

The Windows desktop recorder (DSK-01 to DSK-14, ADRs 0068, 0069 and 0082) is a native client of the server above. It
signs in with the server's OpenID Connect server as the public client `nabu-desktop`, in the person's browser, and
uploads recordings through the recording API, so the server's rows for sign-in, sessions, tokens, authorization and
uploads apply to it as they do to the extension; its client exists only while `Features:DesktopUpload` is on
(`OpenIdServer.IsClientEnabled`). The rows below are the requirements that apply on the computer, or apply to the
recorder differently. Paths are under `desktop/src/Nabu.Recorder.Core` or `desktop/src/Nabu.Recorder.Windows`; tests
under `desktop/tests`, or `tests` for the server's. Of the 51 rows counted, 44 are met, 4 partly met and 3 are N/A.

| ID | L | Requirement | Status | How |
|---|---|---|---|---|
| 1.2.5 | 1 | No OS command injection | Met | The only program the recorder starts is the default browser, with an `http` or `https` address (`Shell/SystemBrowser.cs`): the sign-in page, and a guide's editor only when it is on the server signed in to (`RecorderHost.SameOrigin`). No shell commands. |
| 1.4.1 | 2 | Memory-safe string operations | Met | Managed .NET. Windows is called through CsWin32's generated, typed signatures (`Nabu.Recorder.Windows/NativeMethods.txt`); the unsafe code only reads Windows' own structures (`Input/InputHooks.cs`, `Desktop/NativeWindows.cs`). |
| 2.2.1 | 1 | Positive validation | Met | Every policy and setting is checked before use: the server must be `https` (HTTP only on the computer itself, for testing) with no query, fragment or user name (`SettingsMerge.ServerUri`); hotkeys need a modifier (`Hotkey.TryParse`); excluded apps are program names, up to 200 (`Privacy/ExcludedApps.cs`); a registry value of the wrong type is ignored (`Policy/RegistryPolicy.cs`). |
| 2.2.2 | 1 | Validation on the server | Met | The recorder's checks are for the person. The server checks every upload again (recording API v1.1, ADR 0045; `DesktopRecordingTests`) and runs its own redaction (ADR 0042). |
| 5.3.2 | 1 | Paths from trusted data | Met | Queue files are named by IDs the recorder makes (`Queue/OfflineQueue.cs`), token files by a hash of the server's address (`SignIn/TokenStore.cs`); no window, control or server answer names a file. |
| 6.1.3 | 2 | Every authentication pathway documented | Met | The recorder signs in only through the server's own sign-in page in the default browser (RFC 8252), so every sign-in method, two-factor sign-in and lockout of the server applies, and it never sees a password (`SignIn/OidcSignIn.cs`, [desktop-recorder.md](../desktop-recorder.md)). |
| 6.3.4 | 2 | No undocumented pathways | Met | As 6.1.3. Each refresh checks the account, its lockout and its security stamp for the desktop client as for the extension (`ConnectEndpoints.ExchangeAsync`). |
| 7.1.1 | 2 | Documented timeouts | Met | As the extension's: access tokens 15 minutes, refresh tokens `Identity:Sessions:IdleTimeout` (14 days) unused and `AbsoluteLifetime` (30 days) in all, checked at every refresh (`ConnectEndpoints.ExchangeAsync`). |
| 7.1.2 | 2 | Documented concurrent sessions | Met | Each recorder sign-in is listed on **Sessions** as the desktop recorder, where it can be ended (`ExtensionSignIns`). |
| 7.2.1 | 1 | Tokens checked by the server | Met | The recorder treats tokens as opaque; the server validates each access token and refresh. |
| 7.3.1 | 2 | Inactivity timeout | Met | As 7.1.1. |
| 7.3.2 | 2 | Absolute lifetime | Met | As 7.1.1. |
| 7.4.1 | 1 | Terminated sessions unusable | Met | **Sign out** forgets both tokens and revokes the refresh token at the server's revocation endpoint (`OidcSignIn.SignOutAsync`; `SignOutTests`). The access token, held only in memory and dropped at sign-out, lasts 15 minutes at most; ending the sign-in on **Sessions** revokes its authorization, which stops the access token at once. Offline, the recorder says the session could not be ended. |
| 7.4.2 | 1 | Sessions end when an account is disabled | Met | As the server's 7.4.2: the next refresh fails, and the recorder asks the person to sign in again (`invalid_grant` deletes the token). |
| 7.4.3 | 2 | Other sessions end after a factor change | Met | As the server's 7.4.3: the security stamp changes and the next refresh fails. |
| 7.4.4 | 2 | Visible sign-out | Met | **Sign out** in the recorder's window. |
| 7.6.2 | 2 | Sessions start by explicit action | Met | Only **Sign in** starts a sign-in; the browser opens only then. |
| 8.3.1 | 1 | Enforced on the server | Met | What a person may record into is checked on the server (`DesktopRecordingTests`: a viewer cannot record). The recorder's own rules (excluded apps, strict mode, redaction) only ever take more out, and the server redacts again. |
| 10.1.1 | 2 | Tokens only where needed | Met | The refresh token is kept encrypted with DPAPI; access tokens only in memory; the ID token is neither used nor kept (`OidcSignIn`, `TokenStore`). |
| 10.1.2 | 2 | Values bound to the transaction | Met | A new state and PKCE verifier for each sign-in (Duende OidcClient): an answer with another state is refused, and the code is redeemed only with that sign-in's verifier. The loopback listener takes one answer, on a port the system picked for that sign-in (`Upload/LoopbackReceiver.cs`; `LoopbackReceiverTests`). |
| 10.2.1 | 2 | CSRF protection in the code flow | Met | PKCE (S256) and state, checked by OidcClient. |
| 10.2.2 | 2 | Mix-up defence | Met | One authorization server per sign-in, the server in the settings: its discovery document must name it as the issuer, and the code goes only to that document's token endpoint. |
| 10.4.1 | 1 | Exact redirect URIs | Met | `http://127.0.0.1/` is matched exactly but for the port, which a native app picks at each sign-in, as RFC 8252 section 7.3 and RFC 9700 allow for loopback addresses (`OpenIdServer.DesktopRedirectUri`; `DesktopRecordingTests`). |
| 10.4.5 | 1 | Refresh token replay | Met | Rolling refresh tokens, as the server's 10.4.5; the recorder refreshes one at a time and saves each new token before the next refresh, so it never uses one twice (`OidcSignIn.GetAccessTokenAsync`). |
| 10.4.6 | 2 | PKCE, no `plain` | Met | S256, required by the server. |
| 10.4.8 | 2 | Refresh tokens expire absolutely | Met | As 7.1.1. |
| 10.4.9 | 2 | Tokens revocable | Met | **Sign out** in the recorder (7.4.1), and **Sessions** on the server. |
| 10.4.11 | 2 | Only needed scopes | Met | The extension's scopes: `openid offline_access profile email nabu.api` (`SignInSettings.Scope`). |
| 10.5.1 | 2 | ID token replay | N/A | The recorder uses no ID token: it never reads the signed-in user from one (`LoginResult.User`), and the server identifies the person from each access token. OidcClient, as configured (no `IdentityTokenValidator`), checks nothing in the ID token, not its signature, nonce, audience or expiry; a change that reads its claims must add a validator first (comment in `OidcSignIn.Options`). |
| 10.5.3 | 2 | Issuer checked | Met | OidcClient refuses a discovery document whose `issuer` is not the server set in Settings or by policy. |
| 10.5.4 | 2 | ID token audience | N/A | As 10.5.1. |
| 10.6.1 | 2 | Approved response modes | Met | The code flow only. |
| 10.7.1 | 2 | Consent | N/A | A first-party client registered by the server itself, as the extension (consent is implicit). |
| 11.2.1 | 2 | Validated implementations | Met | DPAPI (Windows' CNG) for the refresh token, per Windows account, with the server's address as extra entropy so a token cannot be moved to another server's file (`TokenStore`). |
| 11.5.1 | 2 | CSPRNG, 128 bits | Met | State and PKCE verifier (256 bits) from OidcClient's cryptographic random generator; the loopback port from the operating system. |
| 12.2.1 | 1 | TLS to external services | Met | The server must be `https` (2.2.1), and discovery requires it (`OidcSignIn.Discovery`); HTTP only for a server on the same computer. |
| 12.2.2 | 1 | Publicly trusted certificates | Met | Windows' certificate store; the recorder never overrides certificate checks. |
| 13.1.1 | 2 | Communication needs documented | Met | The recorder talks only to the server set in Settings or by policy, and opens the sign-in page in the browser ([desktop-recorder.md](../desktop-recorder.md)). Installed from the `.appinstaller` file, Windows itself checks that file's address for updates (ADR 0082). |
| 13.2.3 | 2 | No default credentials | Met | A public client: the package holds no secret. |
| 13.3.1 | 2 | Secrets management | Met | The refresh token is the only secret on the computer, encrypted with DPAPI; the DevExpress licence key and the signing certificate are used only in CI, from secrets ([ci-secrets.md](../ci-secrets.md)). |
| 13.4.2 | 2 | Debug off in production | Met | Release builds only; no debug or test switch in the package (the test app and UI tests are separate projects, never packed). |
| 14.2.3 | 2 | Not sent to untrusted parties | Met | Steps and screenshots go only to the signed-in server. Excluded apps are never captured or read, and strict mode blurs on the computer before anything is saved (`RecorderSession`; `DSK_07_…` UI tests). |
| 14.2.4 | 2 | Controls per level | Partly | Screenshots are redacted before they are written, and passwords are never kept (`RecorderSession`, `StepBuilder`). The queue (`%LOCALAPPDATA%\Nabu\Recorder\recordings`, inside the package's private folder) is protected by the Windows account's profile, not encrypted by the recorder; it is deleted once the server has the guide. |
| 14.3.1 | 1 | Client data cleared at sign-out | Partly | Sign-out deletes the tokens. Recordings waiting to upload stay, by design: they are the person's own work and upload after the next sign-in (**Delete** removes a step; uninstalling removes everything). The last recording policy read for each server stays too, so offline recordings keep the workspace's redaction. |
| 15.1.2 | 2 | Inventory of components | Met | The packages are pinned in `desktop/Directory.Packages.props`, and the release carries the recorder's CycloneDX SBOM, `nabu-{version}-desktop-recorder.cdx.json`, beside its package (ADR 0072). |
| 15.2.1 | 1 | Components within their time frames | Met | NuGet's audit runs at every restore of `desktop/Nabu.Recorder.sln` and, with warnings as errors, fails the build on a known advisory. The dependency check (ADR 0072) covers `desktop/Nabu.Recorder.sln` as well as `Nabu.sln`: on every push, every Monday and before each release. |
| 16.1.1 | 2 | Logging inventory | Partly | The recorder writes no log on the computer (`App.xaml.cs` gives it no logger), so nothing sensitive can reach one; the server logs sign-ins, refreshes and uploads. A failure on the computer is shown to the person but not recorded. |
| 16.3.4 | 2 | Unexpected errors | Partly | As 16.1.1: a step that could not be made is skipped and a failed upload retried, without a log entry on the computer. |
| 16.5.1 | 2 | Generic error messages | Met | Plain sentences in the recorder's window; an upload the server refuses shows the server's reason (Problem Details without internals). |
| 16.5.2 | 2 | Degrades gracefully | Met | Offline, recordings wait on disk and upload later, with growing intervals (`Queue/OfflineQueue.cs`, `Upload/RetrySchedule.cs`); one step that fails does not end the recording (`RecorderSession.RunAsync`). |
| 16.5.3 | 2 | Fails closed | Met | A workspace whose policy was never read is recorded in strict mode (`Privacy/PolicyCache.cs`); region mode without a region does not start (ADR 0082). |
| Updates | – | Updates signed and checked | Met | Releases carry only signed packages; Windows checks the MSIX signature against the publisher before it installs or updates, and fetches the `.appinstaller` over HTTPS (DSK-10, ADR 0082). Guidance, not counted. |
| Policy | – | Organisation's settings protected | Met | The policy is read from `Software\Policies\Nabu\Recorder`, which standard users cannot write; what it sets is locked in Settings (`RegistryPolicy`, `SettingsMerge`; `SettingsTests`). Guidance, not counted. |

## What is not met

| ID | Status | What would close it |
|---|---|---|
| 5.4.3 | Open | An antivirus integration (for example ClamAV in its own container) for uploaded files. |
| 6.2.4 | Partly | A large common-password list shipped with Nabu, once its licence is decided. |
| 2.1.2 | Partly | One document of the cross-field rules (they are in the code and the ADRs). |
| 4.4.2 | Partly | An `Origin` check on SignalR's endpoints. |
| 11.2.2 | Partly | Changing the storage encryption key in place. |
| 11.2.3 | Partly | Replacing a pre-v1.0 RSA-2048 signing key automatically. |
| 12.3.2 | Partly | A certificate for the Compose network's SQL Server. |
| 14.2.1 | Partly | By design: links people send each other carry their token. |
| 16.3.2, 16.3.3 | Partly | Authorization refusals and antiforgery failures in the audit log. |
| Desktop 14.2.4 | Partly | Encrypting the recorder's queue on the computer (with DPAPI, as the refresh token is). |
| Desktop 14.3.1 | Partly | By design: recordings waiting to upload, and the last recording policy, stay after sign-out. |
| Desktop 16.1.1, 16.3.4 | Partly | A diagnostic log on the computer of the recorder's failures, without recorded content. |
| 6.3.3 | Configure | Require two-factor sign-in, or sign in through a provider that does. |
| 6.2.12 | Configure | Turn on `Identity:Password:BreachedPasswordCheck:Enabled` (it sends a hash prefix to Have I Been Pwned), or load a breached-password list with `Identity:Password:BlockListPath`. |
