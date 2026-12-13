# 73. Hardening to OWASP ASVS 5.0 level 2

- Status: Accepted
- Date: 2026-12-08
- Requirement: NFR-09
- Builds on: ADR 0009 (uploads and rate limits), ADR 0016 and 0060 (share links), ADR 0036 (two-factor sign-in and
  other providers), ADR 0037 (tokens and keys), ADR 0038 (server-side sessions)

## Context

NFR-09 makes OWASP's Application Security Verification Standard level 2 the target. ASVS 5.0.0 (May 2025) has 17
chapters and about 250 requirements at levels 1 and 2. The MVP was built with most of them in mind (ADRs 0009 to 0018)
but had never been checked against the list. Going through every level 1 and level 2 requirement (the record is
[`docs/security/asvs-l2.md`](../security/asvs-l2.md)) found these gaps:

| ASVS | Gap |
|---|---|
| 6.2.5 | Passwords had to contain upper case, lower case and a digit (composition rules, which ASVS and NIST now forbid). |
| 6.2.4, 6.2.11 | Nothing turned down common passwords, keyboard patterns or passwords made of the person's own name. |
| 11.4.2 | Passwords were hashed with ASP.NET Identity's PBKDF2 default of 100,000 iterations; OWASP asks for 210,000. |
| 6.5.2 | Recovery codes were encrypted, not hashed. |
| 7.2.4 | Signing in again in a browser that still had a session kept that session's key, so an earlier copy of the cookie stayed good. |
| 7.3.2, 10.4.8 | A sign-in used at least every 14 days never ended, in the browser or in the extension. |
| 7.5.1, 7.5.2 | Ending sessions, creating tokens and changing how someone signs in needed no recent sign-in. |
| 6.8.4 | A provider's own record of when the person last authenticated (`auth_time`) was ignored. |
| 7.4.5 | The server's operator could not sign people out. |
| 3.3.1 | The share-link, TempData and OpenID Connect correlation cookies had no `__Host-` or `__Secure-` prefix. |
| 3.4.1, 3.4.3 | HSTS lasted 30 days without subdomains; the CSP allowed `base-uri 'self'`. |
| 14.3.1, 14.3.2 | Signing out left cached pages and images in the browser; a response that said nothing about caching could be cached. |
| 13.4.4 | `TRACE /` rendered the home page. |

## Decision

### Passwords

- **Length, not composition.** The shipped settings ask for 12 characters, 4 of them different, and nothing else
  (`Identity:Password`). Operators who set composition rules themselves keep them.
- **Guessable passwords are turned down** wherever a password is set (setup, sign-up, invitations, resets, changes,
  adding a password): a password that, ignoring case, is on the block list or is a block-listed word with up to six
  digits, symbols or spaces around it ("Summer2024!", also read with look-alikes, "P@ssw0rd"); that is mostly a run
  along a keyboard row or column, the alphabet or the digits, or a short piece repeated ("qwertyuiop12", "abcabcabc");
  or that is made of context words with up to six other characters. **Context words** (ASVS 6.1.2, 6.2.11): "nabu";
  the email address, its domain, its local part and the domain's first label, also split at dots, dashes, plus signs
  and underscores and without digits; each word of the display name, and the name run together; all of at least three
  characters (`GuessablePasswords`).
- **The block list** is about 130 words Nabu carries itself (common passwords and their bases, written for Nabu) plus,
  optionally, the operator's own file (`Identity:Password:BlockListPath`, one entry per line), for example a public
  list of the most common passwords or the organisation's own names. Nabu does not ship one of the large public lists:
  those that could serve (the "ten million passwords" corpus and lists derived from it) come with a public-domain
  dedication or Creative Commons terms rather than an OSI-approved licence, which the maintainer decides on.
- **Hashing** stays PBKDF2-HMAC-SHA512 (ASP.NET Identity v3) with 210,000 iterations, as OWASP's Password Storage Cheat
  Sheet recommends. A hash made with fewer is replaced the next time its owner signs in (Identity's
  `SuccessRehashNeeded`); share-link passwords the next time the link is unlocked.
- **Recovery codes** are kept only as salted hashes (PBKDF2-HMAC-SHA256, 128-bit salt, 10,000 iterations: a code has
  about 50 bits of entropy, so this costs a guesser as much as 210,000 iterations of a typical password, and checking
  ten codes takes milliseconds), still inside the Data Protection envelope. Codes from before v1.0 keep working and are
  hashed the first time one is used.

### Sessions

`Identity:Sessions` sets three limits, for browsers and for the extension alike:

| Setting | Default | Meaning |
|---|---|---|
| `IdleTimeout` | 14 days | A sign-in not used for this long ends (the cookie's sliding expiry; the extension's refresh-token lifetime). |
| `AbsoluteLifetime` | 30 days | A sign-in ends this long after it began, however much it is used. |
| `ReauthenticationWindow` | 15 minutes | Sensitive account changes need a sign-in at most this old. |

The defaults are longer than NIST SP 800-63B's AAL2 (30 minutes idle, 12 hours in all) on purpose: Nabu holds how-to
guides, people record in short bursts days apart, and a forced sign-in every morning would push them to weaker
habits. The data that matters most (screenshots) is blurred before anyone sees it (ADR 0042), and the sensitive account
changes ask for a fresh sign-in whatever the session's age. An organisation that needs AAL2 sets `IdleTimeout` to
`00:30:00` and `AbsoluteLifetime` to `12:00:00`, and requires two-factor sign-in
(`Authentication:LocalAccounts:Require2fa`).

- **When a sign-in began** is kept in the ticket (`.nabu.signedin`): set by every new sign-in, kept by refreshes of
  the cookie (a profile change, the security-stamp check). Sessions from before v1.0 count from when they were stored.
  **When the person last authenticated** (`.nabu.authenticated`), which decides whether a sign-in is recent, is the
  same moment, except for a sign-in with Microsoft or another provider whose ID token has an `auth_time`: then it is
  that time (ASVS 6.8.4), so a provider that ignores `prompt=login` cannot make an old authentication look recent.
  Without `auth_time`, the moment Nabu signed the person in counts (the documented fallback). The provider's time
  never shortens Nabu's session: a provider session older than 30 days still starts a full Nabu sign-in.
- **Absolute lifetime.** The cookie's principal check ends a sign-in older than `AbsoluteLifetime` (the session is
  deleted). The extension's codes and refresh tokens carry the time too (`nabu_signed_in`, never in an access token);
  the token endpoint refuses a refresh after `AbsoluteLifetime` with `invalid_grant`. Tokens from before v1.0 start
  counting at their next refresh.
- **A new sign-in is a new session** (ASVS 7.2.4). The cookie handler of a request that already has a session can only
  renew it under the same key, so `NabuSignInManager` ends that session first and signs in through a fresh handler,
  which stores a new session under a new key. A copy of the old cookie then signs no one in.
- **Signing in again** (ASVS 7.5): ending sessions or extension sign-ins (not this browser's own), creating a personal
  access token or a workspace API key, adding a password, linking or unlinking a sign-in method, downloading one's data
  and deleting one's account need a sign-in from the last `ReauthenticationWindow`. Otherwise the page sends the person
  to the sign-in page, which says why, fills in their address and returns them to the page when they have signed in
  (with a password and second factor, or with their provider, which is asked to check again with `prompt=login`). They
  then repeat the change. Changing the password and two-factor settings already ask for the password.
- **The operator** can sign one account or everyone out of every browser and extension: `user sign-out <email>` and
  `user sign-out --all --yes` (ASVS 7.4.5). Workspace admins end a member's sign-ins by deactivating them (USR-08).

### Headers and cookies

- **Cookies.** Every cookie Nabu sets is a `__Host-` cookie (Secure, path `/`, no domain): the sign-in, two-factor,
  external sign-in, antiforgery, workspace, TempData (`__Host-nabu-td`) and share-link unlock cookies
  (`__Host-nabu-link-…`). The OpenID Connect handlers' correlation and nonce cookies live on the callback path and get
  `__Secure-` instead.
- **HSTS** for a year, with `includeSubDomains` (ASVS 3.4.1 asks for subdomains at level 2). The `Hsts` section changes
  it, for example `Hsts__IncludeSubDomains=false` when Nabu shares a domain with sites still served over HTTP.
  `preload` stays off: that is a commitment only the domain's owner can make.
- **CSP** `base-uri 'none'` (there is no `<base>` element); `object-src 'none'` was already there.
- **No caching by default.** A response that sets no `Cache-Control` gets `no-store`. Static files (fingerprinted,
  immutable or revalidated), brand sheets, client strings and signed media links keep their own caching.
- **Signing out** (and deleting one's account) answers with `Clear-Site-Data: "cache", "storage"`, so the browser
  drops cached images and pages and anything kept in browser storage for Nabu.
- **TRACE and TRACK** get 405 before anything else runs; Kestrel no longer sends `Server: Kestrel` (IIS's own header
  was already removed in `web.config`).

### What remains

These stay open, each recorded in `docs/security/asvs-l2.md`:

- **Breached passwords (6.2.12).** Checking new passwords against Have I Been Pwned (sending the first five characters
  of the password's SHA-1, k-anonymity) would send data outside the server, which needs the maintainer's approval.
  Until then the operator's block list can hold a breached-password list. *Amended (Q14, 2026-12-09):* the maintainer
  approved the check as an operator setting, off by default (`Identity:Password:BreachedPasswordCheck:Enabled`): only
  the five-character prefix is sent, over HTTPS with padding, through an `IHttpClientFactory` client with a short
  timeout and no request logging or tracing; a listed password is refused; when the service cannot be reached the
  check fails open and logs that, without the password or its hash (`docs/sign-in.md`).
- **The size of the built-in block list (6.2.4)** depends on the licence decision above.
- **Antivirus (5.4.3).** Images are decoded and re-encoded and videos must be MP4, but files are not scanned for
  malware; operators who need it scan the storage volume or container.
- **Multi-factor sign-in (6.3.3)** is there for everyone but required only when the operator
  (`Authentication:LocalAccounts:Require2fa`) or a workspace turns it on, or when people sign in through a provider
  that requires it.
- **WebSocket origins (4.4.2).** SignalR does not check the `Origin` header; a page on another site cannot use a
  visitor's sign-in for a WebSocket, because the sign-in cookie is `SameSite=Lax`.

## Consequences

- Existing passwords keep working whatever rules they were made under; new ones meet the new checks. Some passwords
  that used to be accepted ("Password1234") are turned down with a message saying why.
- Signing in takes about twice as much CPU (about 0.2 s on one core); recovery codes take milliseconds.
- After the upgrade, sessions older than 30 days end, and so does the extension's sign-in at its next refresh if it
  is older; people sign in again once. Visitors who unlocked a share link with its password give it again (the
  cookie's name changed).
- Some changes ask for a fresh sign-in. Integration tests cover each rule with a fake clock (`SessionLifetimeTests`,
  `PasswordPolicyTests`, `RecoveryCodeStorageTests`, `MicrosoftSignInTests`); `PlatformTests` checks the headers.
