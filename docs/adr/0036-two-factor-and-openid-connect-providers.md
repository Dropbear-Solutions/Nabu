# 36. Two-factor sign-in, other OpenID Connect providers and servers without passwords

- Status: Accepted
- Date: 2026-12-07
- Requirement: SEC-03, SEC-04, SEC-18 (with SEC-11 for lockout and rate limits)
- Amends: ADR 0008 (accounts, workspaces and invitations), ADR 0010 (Microsoft sign-in and extension tokens)

## Context

v0.1 signs people in with an email address and a password, or with Microsoft Entra ID (SEC-16). For v0.5:

- A password alone is one factor. Organisations that do not use Microsoft sign-in want a second one (SEC-03), and
  some want to require it, for one workspace or for the whole server (gap report, C13).
- Many organisations use another identity provider, such as Keycloak, Okta, Google Workspace or Authentik, all of
  which speak OpenID Connect (SEC-04). Some of them do not verify email addresses (C14).
- A server with local accounts turned off (Microsoft only) hid the password forms in v0.1, but the pages and handlers
  behind them still answered, and a server with every way of signing in turned off started and let nobody in
  (SEC-18).

## Decision

### Two-factor sign-in with an authenticator app (SEC-03)

**Codes.** Time-based one-time passwords (RFC 6238): HMAC-SHA1, 30-second steps, six digits and a 160-bit key, which
is what every authenticator app reads from an `otpauth://` QR code. A code is accepted one step either side of now
(for clock drift), and only once: Nabu's own token provider remembers the last step used, whereas Identity's accepts
the same code again within its window. Nabu checks codes; it never makes them.

**Setting it up** (Profile, Two-factor sign-in). A new key is shown as a QR code and as text. The QR code is an inline
SVG drawn on the server by Net.Codecrete.QrCodeGenerator (MIT, no dependencies). QRCoder was not used because it
brings System.Drawing.Common, and a browser-side library would mean another script. The key is kept aside, encrypted,
until the person enters a code from the app and their password. Only then does it replace an earlier key (so the app
in use keeps working until the new one is proven), two-factor sign-in turns on, and ten recovery codes are shown, once.

**Every change asks for the password**: turning it on, moving to another app, new recovery codes, turning it off.
Someone who has taken over a signed-in browser cannot add their own phone, remove the owner's or read new recovery
codes. Turning it on, moving it to another app and turning it off sign every other browser out at once (server-side
sessions, ADR 0038) and change the security stamp; this browser is signed in afresh.

**Storage.** Identity would keep the key and the recovery codes as plain text in `AspNetUserTokens`. Nabu's user store
encrypts both with Data Protection (purpose `Nabu.TwoFactor.v1`), so they do not appear in a query or an export of the
table. With encryption at rest on (SEC-10), whose key also protects the key ring (ADR 0018), a copy of the database
alone gives nobody a working second factor.

**Signing in.** After the right password, the person enters a code from the app or a recovery code (each recovery code
works once). "Remember this browser" skips the code on that browser for 14 days, until the password or the two-factor
settings change, or until the person chooses "Ask for a code again on this browser". The cookies that carry the
half-finished sign-in and the remembered browser are `__Host-` cookies, Secure and HttpOnly, like the sign-in cookie.
Wrong codes, recovery codes included, count towards the account lockout like wrong passwords (SEC-11; Identity alone
does not count wrong recovery codes), and the second step shares the sign-in rate limit per address. The audit log
records the method (`password+authenticator`, `password+recovery-code`), each use of a recovery code with the number
left, and every change.

**Who.** Only accounts with a password. Microsoft and other providers bring their own second factor and their own
policies (conditional access, for example), so a sign-in through them is not asked for a code, and an account without
a password has nothing to set up.

**Requiring it** (gap report, C13). The server's setting `Authentication:LocalAccounts:Require2fa` (off by default) is
the floor: everyone who signs in with a password must use two-factor sign-in. A workspace can require it on top
(Workspace settings, Two-factor sign-in); owners and admins change that setting, and the audit log records it. Someone
who would be shut out by it (they sign in with a password and have not set it up) cannot turn it on.

- A member who must set it up and has not cannot enter the workspace: its library, trash and admin pages, its guides
  and recordings (whichever workspace a request names), its workspace-only share links and its API. Pages send them
  to the set-up page and then back where they were going. The API answers 403 with Problem Details whose `code` is
  `two_factor_required`. Their other workspaces, their account pages and the workspace switch stay open.
- The check is in the authorisation handlers for workspace roles, guides and recordings, which every such page and
  endpoint already goes through, and in the library, trash and share-link pages, which have no workspace policy. It
  costs one database lookup by primary key, and only for people in a workspace that requires it (or on a server that
  does).
- While it is required, a person cannot turn it off, only move it to another app.
- API tokens (ADR 0037) act as their owner: a personal access token works in such a workspace only once its owner
  uses two-factor sign-in. A workspace API key acts as a service account without a password, so it is never asked.

**A lost phone and lost recovery codes.** Owners and admins cannot remove anyone's second factor from the web:
otherwise someone who had taken over an admin account could sign in as another person with a stolen password alone.
The server's operator can: `dotnet Nabu.Web.dll user reset-2fa <email>` turns it off, signs the person out everywhere
at once, and is recorded in the audit log. A workspace that requires it then asks them to set it up
again. Someone with a linked Microsoft or other provider account can instead sign in through it and move two-factor
sign-in to a new phone. There is deliberately no reset by email, which would reduce the second factor to the mailbox.

### Other OpenID Connect providers (SEC-04)

**Configuration.** Each provider is a section `Authentication:OpenIdConnect:Providers:{id}` with `DisplayName` (the
text of its button), `Authority` (the issuer URL), `ClientId`, `ClientSecret` (optional: a public client relies on
PKCE alone), `Scopes` (`openid profile email` by default), `RequireVerifiedEmail` (true), `RequireHttpsMetadata`
(true) and `Enabled`. The ID is 1 to 32 lower-case letters, digits and hyphens, starting with a letter. It names the
scheme (`oidc-{id}`) and the callback (`/signin-oidc-{id}`). Settings that would stop sign-in from working (no display
name, an Authority that is not https, no client ID, no `email` scope, a malformed ID) are reported at start, naming
the setting, and the server does not start. The client secret, like every secret, comes only from environment
variables, Docker secrets or user-secrets; the committed-secrets check rejects any setting named like a secret.

**The flow.** One ASP.NET Core OpenID Connect handler per provider (part of ASP.NET Core, so no new library), signing
into Identity's external cookie as Microsoft sign-in does:

- the authorization code flow with PKCE;
- claims under their own names (no mapping to the old WS-Federation claim types);
- the user info endpoint for the email address and `email_verified`;
- no tokens kept;
- the redirect URI built from `PublicBaseUrl` (DEP-18).

The provider's `sub` is the login key, never the email address. The sign-in button posts to Nabu, which redirects to
the provider, so the provider's origin is added to the Content Security Policy's `form-action`.

**Accounts.** The rules of Microsoft sign-in (ADR 0010), stricter about addresses (C14):

- A sign-in finds its account by its login (provider and subject) only.
- A new identity gets an account only through a pending invitation for its email address, and only if the provider
  says it has verified that address (`email_verified`). `RequireVerifiedEmail=false` is for a provider that verifies
  every address but does not say so.
- It is never linked to an existing account because the addresses match: that would let anyone who can register that
  address at the provider take the account over. People link a provider from their profile while signed in, and
  unlink it there unless it is their only way in.
- On a new server with no accounts, the first sign-in continues on the setup page with the setup code, like the first
  Microsoft sign-in.
- Sign-ins, refusals, links and unlinks are audited, with the provider's scheme as the method.

The tests run against a real Keycloak (Testcontainers.Keycloak, MIT; the Keycloak image, Apache-2.0, is used only in
tests).

### Servers without passwords (SEC-18)

With `Authentication:LocalAccounts:Enabled=false`, every page and handler that only makes sense with passwords answers
404: signing in with a password, registration, email confirmation and resending it, forgotten and reset passwords,
changing the password, two-factor set-up and its sign-in steps, and the invitation's "create account" handler. One
page filter (`[LocalAccountsOnly]`) does this, rather than hidden forms; the profile and the user menu leave the links
out. The server refuses to start when local accounts, Microsoft and every other provider are all off, naming the
settings, since nobody could sign in.

## Consequences

- People who sign in with a password can protect their account with any authenticator app. Workspaces and servers
  can require it without shutting anyone out of their other workspaces or their own account.
- Nabu has a little TOTP code of its own (one file, tested against the RFC's test vectors) instead of Identity's
  provider, for the one-use rule.
- Someone who loses their phone and their recovery codes needs the operator; the set-up page tells people to keep the
  codes safe.
- A provider is a few environment variables. A provider that does not report verified addresses needs
  `RequireVerifiedEmail=false`, and then the admins who invite are the only check on addresses.
- Microsoft and other providers keep deciding on their own second factor: a workspace that requires two-factor
  sign-in relies on their policies for people who sign in through them.

## Amendment (v1.0, 2026-12-09): issuer in the login key, email domains, joining automatically, the list form

SEC-04 asks for the brief's settings on top of those above:

- **The login key holds the issuer.** The key was the provider's `sub` alone, under the scheme `oidc-{id}`. If an
  operator pointed an ID at another issuer (a new realm, a new tenant), a person there with the same `sub` would have
  reached the old account. The key is now `{issuer tag}:{sub}`: the issuer tag is the first 16 hex characters of the
  SHA-256 of the ID token's `iss` (checked by the handler against the provider's metadata), which keeps the key within
  the 128 characters of `AspNetUserLogins.ProviderKey` without a schema change; a `sub` too long to fit is hashed.
- **Existing links move on their own.** A migration cannot know each link's issuer (it is in the configuration and
  the provider's metadata, not the database), so links are re-keyed when they are used: at a sign-in or a link, a
  login stored under the plain `sub` of the same scheme is given the new key in place, in one statement that never
  creates a second login. Nobody is locked out and nothing else changes (no new security stamp). A `sub` shaped like a
  new key is never treated as an old one. Until its owner signs in once, an old link keeps the old risk.
- **`AllowedEmailDomains`.** When set, a provider lets in only addresses it has verified (unless
  `RequireVerifiedEmail=false`) in those exact domains: for new and existing accounts alike, and for linking. A
  refusal is audited like other refused sign-ins.
- **`AutoProvisionUsers` (off) and `DefaultRole` (Viewer).** On, a verified address in an allowed domain with no
  account and no invitation gets an account and joins one workspace with the role (Viewer, Editor or Admin, never
  Owner), audited as `member.joined` with the provider's scheme. It needs `AllowedEmailDomains`: a public provider
  (Google, for one) would otherwise let anyone in. The workspace is the provider's `Workspace` (its address name,
  ADR 0034) or, when empty, the server's only one; with several and none named, nobody joins and the log says why.
  Microsoft binds a tenant to a workspace in the workspace's settings instead, because a tenant is an organisation;
  a generic provider has no such identity, so the operator names the workspace.
- **The list form.** `Authentication:OidcProviders`, an array of objects with a `Name` (the ID), is read as well as
  `Authentication:OpenIdConnect:Providers:{id}`, so the brief's configuration works as written. A name used twice, in
  either form, stops the server at start, as does any other setting problem, named by where it was written.
