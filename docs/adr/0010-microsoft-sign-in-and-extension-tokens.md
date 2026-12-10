# 10. Microsoft sign-in and tokens for the browser extension

- Status: Accepted
- Date: 2026-12-06

## Context

SEC-16 adds "Sign in with Microsoft" (Microsoft Entra ID) with a tenant allow-list, automatic joining and account
linking that never trusts a matching email address. SEC-09 requires the browser extension to sign in without ever
holding a password. The required stack (section 29) names Microsoft.Identity.Web for Entra ID and OpenIddict for
Nabu's own OpenID Connect server. The brief asks that the extension need no Microsoft-specific code.

## Decision

### Microsoft sign-in

**An external login of ASP.NET Core Identity.** Microsoft.Identity.Web registers the OpenID Connect handler as the
scheme `Microsoft` with no cookie of its own; it signs in to Identity's external cookie and
`MicrosoftAccountService` decides which Nabu account, if any, that identity may use. The handler uses the
authorization code flow with PKCE, does not save Microsoft's tokens, and builds its redirect URI from `PublicBaseUrl`
rather than the request's Host header. When the token is validated, the `NameIdentifier` claim (Identity's login key)
is replaced with `{tid}:{oid}`; a token without both is rejected. The key is stored in `AspNetUserLogins` with
provider `Microsoft`.

**Shown only when configured.** `Authentication:Microsoft:Enabled` defaults to `true` but the shipped IDs are empty,
so a fresh install starts cleanly, logs a warning and hides the button. Once a client ID and tenant are set, missing or
malformed values (client ID, secret, tenant, instance, callback path, allow-list entries, default role) stop the
server at start-up with a message naming the setting.

**Provisioning order.** A Microsoft identity with no linked account gets one only through, in order: pending
invitations for its email address (all of them are accepted), automatic joining of the workspace linked to its
tenant (`AutoProvisionUsers`, role `DefaultRole`, never Owner), or, on a server with no accounts, the setup page,
which still needs the one-time setup code (ADR 0003). The first workspace created that way is linked to the founder's
tenant. Otherwise the person is told to ask for an invitation.

**Never by email.** If a Nabu account already uses the email address, the Microsoft identity is refused with the same
generic message, and the event is logged without the address. Linking happens only from the profile page while
signed in to the local account; the external cookie carries the signed-in user's ID as its XSRF value, so a Microsoft
sign-in started by someone else cannot be attached. A Microsoft account links to one Nabu account, and a Nabu account
to one Microsoft account. Unlinking is refused if no password (with local accounts enabled) or other login would
remain; the page offers "Set a password" for that case.

**Organisations, not personal accounts.** `Workspaces.EntraTenantId` has a filtered unique index, so an organisation
joins at most one workspace. Only an owner can link a workspace, and only to the tenant of their own linked Microsoft
account; nothing can be typed in. The personal-accounts tenant (`9188040d-...`) is never linked, because everyone with
an outlook.com address shares it.

### Tokens for the extension and the API

**OpenIddict server.** Endpoints `/connect/authorize`, `/connect/token` and `/connect/revoke`, with discovery at
`/.well-known/openid-configuration`. Only the authorization code flow with PKCE (S256 only; `plain` is removed) and
refresh tokens are enabled. The issuer is `PublicBaseUrl`.

**The extension is a public client with fixed redirect URIs.** The client `nabu-extension` is created or updated at
start-up from `Authentication:Extension:RedirectUris`, which must be absolute https URLs (or loopback http for
development). Codes are only ever sent to those exact URIs, so consent is implicit: there is no consent screen.
Scopes are `openid`, `profile`, `email`, `offline_access` and `nabu.api`; only tokens with `nabu.api` get the
audience `nabu-api` that the API accepts.

**Sign-in is the normal web page.** The authorize endpoint uses the Identity cookie; without one it redirects to
`/Account/Login` with a local return URL, where the person signs in with a password or with Microsoft. So the
extension needs no Microsoft-specific code, and Microsoft-only users can use it.

**Lifetimes and revocation.** Access tokens live 15 minutes and are encrypted (JWE), so the extension cannot read or
alter them. Refresh tokens live 14 days and roll on use. Each sign-in is tied to an authorization (one permanent authorization
per person until v1.0; one per sign-in from v1.0, ADR 0038), and the API checks that the authorization is still valid on every request, so revoking it takes effect at
once. Codes and refresh tokens carry the account's security stamp (never placed in an
access or identity token): a password change, an unlinked login, lockout or an account that can no longer sign in
makes the next refresh fail. An access token already issued stays usable for at most 15 minutes after such a change.
Tokens and authorizations that expired or were revoked more than 14 days earlier are pruned hourly by the job
worker.

**Keys.** A 2048-bit RSA signing key and a 256-bit encryption key are generated on first start and stored in
`AppSecrets`, protected with Data Protection like the media signing key (ADR 0009). They are loaded before the first
request, so tokens survive restarts and are shared by every replica. Key rotation is not automated in v0.1.

**One default scheme.** A policy scheme forwards requests under `/api` that carry `Authorization: Bearer` to
OpenIddict validation and everything else to the Identity cookie. Pages never accept bearer tokens. Bearer principals
carry the user ID in `sub`, which `FindUserId` reads when the cookie's name identifier is absent.

## Consequences

- An administrator must add the extension's redirect URI before it can sign in; until then the server logs a warning.
  The extension's options page will show the value to add (M7).
- Browsers check CSP `form-action` on every redirect after a form post, and signing in on the login page redirects
  through `/connect/authorize` to the extension, so the origins of the configured redirect URIs are added to
  `form-action` (as the Microsoft sign-in origin is).
- OpenIddict refuses plain-http requests, so a reverse proxy must forward the original scheme (the Cloudflare and
  Nginx profiles do, ADR 0005).
- Changing `PublicBaseUrl` changes the issuer and invalidates every issued token; people sign in to the extension
  again.
- The OpenIddict tables (`OpenIddictApplications`, `Authorizations`, `Scopes`, `Tokens`) are part of the EF Core
  model and migrations.
- A future "Signed-in devices" list on the profile page can list and revoke authorizations without further schema
  changes.
