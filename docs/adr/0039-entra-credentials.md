# 39. Entra ID credentials: certificates instead of secrets, and warnings before they expire

- Status: Accepted
- Date: 2026-12-07
- Requirement: SEC-19, ADM-11
- Amends: ADR 0010 (Microsoft sign-in and extension tokens)

## Context

One Entra ID app registration serves "Sign in with Microsoft" (SEC-16) and email through Microsoft Graph (ADM-10).
v0.1 authenticated it with a client secret only. Many organisations do not allow client secrets, or prefer
certificates, whose private key never leaves the server (SEC-19). Either kind of credential expires: when it does,
Microsoft sign-in and Graph email stop at once, and v0.1's only defence was a sentence in the setup guide telling
admins to put a reminder in their calendar (ADM-11).

## Decision

**Exactly one credential.** `Authentication:Microsoft` takes either `ClientSecret` or a `Certificate`: a PFX file
(`Certificate:Path`, with `Certificate:Password`) or, on Windows, a thumbprint in the "Personal" store
(`Certificate:Thumbprint`, `Certificate:StoreLocation` CurrentUser or LocalMachine). Both at once is refused at start,
so nobody wonders which one is used during a rotation. The password, like the secret, comes only from environment
variables, Docker secrets or user-secrets; the committed-secrets check already rejects any setting whose name contains
"password" or "secret". `*.pfx` and `*.p12` files are ignored by git.

**Loading.** `EntraCredentials` (a singleton) loads the certificate once, with `X509CertificateLoader` and ephemeral
keys (never written to disk; macOS falls back to the default key set), and requires an RSA private key, which Entra ID
needs. Start-up validation loads it too and reports a missing or unreadable file, a wrong password, a missing private
key or another kind of key, naming the setting and never the password. A replaced file is used after a restart.

**Sign-in.** ASP.NET Core's OpenID Connect handler redeems the sign-in code with a client secret only, and turning on
Microsoft.Identity.Web's token acquisition (which would use MSAL) would change how the code is redeemed for everyone,
including the redirect URI that Nabu builds from `PublicBaseUrl` (DEP-18). So, with a certificate, Nabu sends no
secret and adds a client assertion in `OnAuthorizationCodeReceived`: a JWT signed with the certificate's key (RS256),
issuer and subject the client ID, audience the token endpoint, valid for five minutes, with the certificate's
thumbprint (`x5t`) in the header, as Entra ID documents for certificate credentials (RFC 7523). It runs after any
handler registered before it and does nothing if the code was already redeemed. **Graph** uses Azure.Identity's
`ClientCertificateCredential` with the same certificate.

**When it expires.** A certificate's expiry is read from the certificate. A client secret's cannot be read without
an extra Graph permission (Application.Read.All) that the app does not otherwise need, so the admin enters the date
the Entra admin centre shows, `Authentication:Microsoft:ClientSecretExpiresOn` (`YYYY-MM-DD`), taken as the start of
that day in UTC so that warnings are early rather than late. Without it, no warning is possible, and workspace
settings say so.

**Warnings (ADM-11).** The credential only matters while it is used: for sign-in (enabled, with a client and tenant
ID) or for Graph email.

- From **30 days** before, owners and admins of the workspace they are in see a banner on every page (`role=status`;
  `role=alert` once it has expired). Editors and the rest do not: they can do nothing about it. Workspace settings
  show the credential's kind, a certificate's thumbprint and the expiry.
- From **7 days** before, and every day after it has expired until it is renewed, the hourly maintenance queues one
  notice job. Its ID is a hash of the day and the expiry, so several servers, or several runs in a day, queue it
  once, and a renewed credential starts its own count. The notice emails every owner and admin of every workspace on
  the server (the credential is the server's, and on a typical server they are the people who can reach whoever
  runs it), in each person's language and time zone, with the steps in `docs/microsoft-setup.md`.
- Days left are rounded up, so with half a day left the credential expires "tomorrow".

## Consequences

- Organisations that forbid client secrets can use Nabu with Microsoft sign-in and Graph email.
- A certificate needs a restart to be replaced; the guide's renewal steps say so, and the app registration can hold
  the old and the new certificate while switching.
- Admins who use a client secret must enter its expiry date to be warned; the settings page asks them to.
- The client assertion is Nabu's own code (about 30 lines, unit-tested against the certificate's public key); if
  Microsoft.Identity.Web's token acquisition is turned on later (for example to call Graph as the user), it can take
  over the redemption and this handler steps aside.
