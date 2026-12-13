# Sign-in options: passwords, sessions, two-factor sign-in, other identity providers and servers without passwords

People can sign in to Nabu in three ways, which can be combined:

| Way | Turned on by | Guide |
|---|---|---|
| Email address and password, with optional two-factor sign-in | On by default (`Authentication__LocalAccounts__Enabled`) | [Two-factor sign-in](#two-factor-sign-in) below |
| "Sign in with Microsoft" (Microsoft Entra ID) | `Authentication__Microsoft__*` | [microsoft-setup.md](microsoft-setup.md) |
| Any other OpenID Connect provider: Keycloak, Okta, Google, Authentik, ... | `Authentication__OpenIdConnect__Providers__*` or `Authentication__OidcProviders__*` | [Other identity providers](#other-identity-providers-openid-connect) below |

Throughout this page, `https://nabu.example.com` stands for your `PublicBaseUrl`. Settings that are lists or less
common go in `deploy/web.env` (next to `.env`; create it if it does not exist). Both files stay on your server: git
ignores them, and CI fails if a secret value is ever committed in a configuration file. After changing either, run
`docker compose up -d`. If a setting is wrong, Nabu refuses to start and `docker compose logs web` names it.

## Passwords

Passwords need 12 characters, 4 of them different, and nothing else: no upper case, digits or symbols are required,
so that people can use long passphrases (NFR-09, ADR 0073). Instead, Nabu turns down passwords that are easy to guess:

- common passwords, alone or with a few digits or symbols around them ("Summer2024!", "P@ssw0rd123");
- runs along the keyboard or the alphabet, and short pieces repeated ("qwertyuiop12", "abcabcabc");
- passwords made mostly of the person's own name, their email address or "nabu" ("AdaLovelace1815").

To turn down more, such as a list of the most common passwords or your organisation's own names and products, put
them in a text file, one on each line, where the server can read it (with Docker, mount it into the `web` container,
for example with a `volumes:` entry in a `docker-compose.override.yml`), and name it in `deploy/web.env`:

```bash
Identity__Password__BlockListPath=/blocklist/blocked-passwords.txt
```

Nabu refuses to start if the file is missing. Nabu does not ship a large list of common passwords itself (see
[ADR 0073](adr/0073-asvs-level-2-hardening.md)).

Blank lines and lines starting with `#` are skipped; each word also turns down itself with a few digits or symbols
around it.

### Breached passwords

Nabu can also turn down passwords that have appeared in a data breach, using the list of more than 900 million
breached passwords at [Have I Been Pwned](https://haveibeenpwned.com/Passwords). This is **off by default**, because
it sends data to an outside service. To turn it on, in `deploy/web.env`:

```bash
Identity__Password__BreachedPasswordCheck__Enabled=true
```

What leaves the server, each time someone chooses a new password: the first 5 of the 40 characters of the password's
SHA-1 hash, over HTTPS, to `https://api.pwnedpasswords.com/range/`. Never the password and never the whole hash. The
service answers with every hash in its list that starts with those 5 characters (several hundred, padded with dummy
entries so that the size of the answer says nothing), and Nabu looks for the rest of the hash itself. This is
Have I Been Pwned's "k-anonymity" model: the service cannot tell which password, or whether any of them, was being
checked. The server must be able to reach `api.pwnedpasswords.com` on port 443 (through the proxy, if there is one).

A password in the list is turned down with "This password has appeared in a data breach". If the service does not
answer within 3 seconds (`Identity__Password__BreachedPasswordCheck__TimeoutSeconds`, 1 to 30) or answers with an
error, the password is accepted and the web log says the check could not be made; the log never holds the password,
its hash or the part of it that was sent. To keep the check on your own network, run your own copy of the range API (for example
from Have I Been Pwned's downloadable list) and name it with
`Identity__Password__BreachedPasswordCheck__RangeApiUrl=https://pwned.example.com/range/` (https only). The length rules are `Identity__Password__RequiredLength` (at least 8) and
`Identity__Password__RequiredUniqueChars`. Passwords are stored as PBKDF2-HMAC-SHA512 hashes with 210,000 iterations;
older hashes are upgraded when their owners next sign in.

## Sessions and signing in again

A sign-in, in a browser or in the browser extension, ends when it has not been used for 14 days, and in any case 30
days after it began. Everyone can see their browsers and extensions on **Sessions** and sign any of them out.

Some changes need a sign-in from the last 15 minutes: signing other browsers or extensions out, creating a personal
access token or a workspace API key, adding a password, linking or unlinking Microsoft or another provider,
downloading one's data and deleting one's account. Otherwise Nabu shows the sign-in page, which says why and has the
address filled in; after signing in again (with the second step if it is on, or with the provider, which is asked to
check again), the person is back on the page and makes the change. Changing the password and two-factor settings ask
for the password itself.

The limits are settings (`deploy/web.env`):

```bash
Identity__Sessions__IdleTimeout=14.00:00:00
Identity__Sessions__AbsoluteLifetime=30.00:00:00
Identity__Sessions__ReauthenticationWindow=00:15:00
```

For NIST SP 800-63B's AAL2 limits, set `IdleTimeout` to `00:30:00` and `AbsoluteLifetime` to `12:00:00`, and require
two-factor sign-in (below).

### Signing people out

Whoever runs the server can sign one person, or everyone, out of every browser and extension at once, for example
after a laptop is lost or a suspected breach:

```bash
docker compose exec web dotnet Nabu.Web.dll user sign-out someone@example.com
docker compose exec web dotnet Nabu.Web.dll user sign-out --all --yes
```

Their personal access tokens and API keys keep working; revoke those on their pages. The audit log records each
person signed out.

Workspace owners and admins can do the same for a member, without deactivating them: **Workspace**, **Members**,
**Sign out everywhere** next to the person (or `POST /api/v1/workspace/members/{userId}/sign-out`, see
[the API](api.md)). Every browser they are signed in to is signed out at its next request, and their browser
extensions are signed out with their refresh tokens. They stay a member, with their role, and can sign in again at
once, so after a stolen laptop also have them change their password. A sign-in is to the server, not to one
workspace, so this signs them out of every workspace they belong to. Their personal access tokens are not sign-ins
and keep working. An admin cannot sign out an owner, and nobody signs themselves out this way (their own
**Sessions** page does that). The workspace's audit log records it as "Member signed out everywhere", with who did
it and how many browser sessions ended.

## Two-factor sign-in

People who sign in with a password can add a second step: a 6-digit code from an authenticator app on their phone,
such as Microsoft Authenticator, Google Authenticator or a password manager.

**Setting it up.** In the menu under their name, **Profile**, then **Two-factor sign-in**, **Set up an authenticator
app**. They scan the QR code (or type the key), then enter a code from the app and their password. Nabu then shows ten
recovery codes, once: each one signs in once instead of a code, for when the phone is lost. They should save them in a
password manager or print them.

**Signing in** then needs the password and a code. Ticking **Remember this browser** skips the code on that browser
for 14 days, until the password changes. Wrong codes count towards the account lockout, like wrong passwords.

**Who is asked.** Only people who sign in with a password. People who sign in with Microsoft or another identity
provider are never asked for a code: their provider's own sign-in (and its own two-factor rules) protects them.

### Requiring two-factor sign-in

- **For one workspace:** an owner or admin opens **Workspace settings**, **Two-factor sign-in**, and turns on **Require
  two-factor sign-in**. They need to use it themselves first. The panel shows how many members have not set it up yet.
- **For the whole server:** in `deploy/web.env`:

  ```bash
  Authentication__LocalAccounts__Require2fa=true
  ```

A member who must set it up and has not is sent to the set-up page when they open the workspace (its library, a
guide, a workspace link), and back to where they were going afterwards. API calls for that workspace answer `403`
with Problem Details whose `code` is `two_factor_required`, so the browser extension cannot record into it either.
Their other workspaces stay open. While it is required, nobody can turn their own two-factor sign-in off, only move it
to another phone.

### Someone lost their phone and their recovery codes

Owners and admins cannot remove anyone's two-factor sign-in from Nabu's pages, so that a stolen admin account cannot be
used to sign in as someone else. Whoever runs the server can, after checking who is asking:

```bash
docker compose exec web dotnet Nabu.Web.dll user reset-2fa someone@example.com
```

Without Docker, run `dotnet Nabu.Web.dll user reset-2fa someone@example.com` with the same settings as the server.
Two-factor sign-in is then off for that person, they are signed out everywhere at once, and the audit log records
it. They sign in with their password and, if a workspace requires it, set it up again.

If they have also linked Microsoft or another provider to their account, they can sign in that way instead and move
two-factor sign-in to their new phone themselves (**Profile**, **Two-factor sign-in**, **Move to another app or
phone**).

## Other identity providers (OpenID Connect)

Nabu can offer "Sign in with ..." buttons for any provider that speaks OpenID Connect. Each provider gets a short
name of your choosing, its **ID**: 1 to 32 lower-case letters, digits and hyphens, starting with a letter, such as
`keycloak`, `okta` or `google`. The ID appears in the provider's redirect URI and in the setting names. Changing it
later breaks the links people have made to their accounts, so choose it once.

### 1. Register Nabu at the provider

Create an OpenID Connect client (often called an application or app integration) for a web application, with:

| What | Value |
|---|---|
| Redirect URI (sign-in redirect, callback URL) | `https://nabu.example.com/signin-oidc-<ID>`, for example `https://nabu.example.com/signin-oidc-keycloak` |
| Grant type | Authorization code. Nabu always uses PKCE. |
| Client authentication | A client secret ("confidential" client) is recommended. A public client without a secret also works, with PKCE alone. |
| Scopes | `openid`, `profile` and `email` |

Copy the **client ID**, the **client secret** if there is one, and the **issuer URL** (the "Authority"). The issuer URL
is the address that `/.well-known/openid-configuration` is added to. Some common shapes:

| Provider | Issuer URL (Authority) |
|---|---|
| Keycloak | `https://sso.example.com/realms/<realm>` |
| Okta | `https://<your-org>.okta.com`, or `https://<your-org>.okta.com/oauth2/default` for its default authorization server |
| Google | `https://accounts.google.com` (create an "OAuth client ID" for a web application in the Google Cloud console) |
| Authentik | `https://authentik.example.com/application/o/<application slug>/` |

For Microsoft Entra ID, use the Microsoft settings instead ([microsoft-setup.md](microsoft-setup.md)): they also give
Graph email, automatic joining for your organisation and certificate credentials.

### 2. Configure Nabu

In `deploy/web.env`, replacing `keycloak` with your ID:

```bash
Authentication__OpenIdConnect__Providers__keycloak__DisplayName=Acme SSO
Authentication__OpenIdConnect__Providers__keycloak__Authority=https://sso.example.com/realms/acme
Authentication__OpenIdConnect__Providers__keycloak__ClientId=nabu
Authentication__OpenIdConnect__Providers__keycloak__ClientSecret=<the client secret>
```

| Setting (under `Authentication__OpenIdConnect__Providers__<ID>__`) | Default | Meaning |
|---|---|---|
| `DisplayName` | (required) | The text on the button: "Sign in with Acme SSO". |
| `Authority` | (required) | The issuer URL from step 1. Must be https. |
| `ClientId` | (required) | The client ID from step 1. |
| `ClientSecret` | empty | The client secret, if the client has one. Like every secret, it belongs only in `web.env`, `.env`, another environment variable or a Docker secret, never in a committed file. |
| `Scopes__0`, `Scopes__1`, ... | | Extra scopes, if your provider needs them to share the email address. Nabu always asks for `openid`, `profile` and `email`. |
| `RequireVerifiedEmail` | `true` | Accept a new person only if the provider says it has verified their email address (`email_verified`). Set `false` only for a provider that verifies every address but does not say so. |
| `Enabled` | `true` | `false` hides the button and stops sign-ins with the provider, without deleting the settings. People keep their links. |
| `RequireHttpsMetadata` | `true` | Only for testing against a provider on plain http. |
| `AllowedEmailDomains__0`, `AllowedEmailDomains__1`, ... | none | When set, only people whose email address at the provider is in one of these domains can sign in or link the provider, whether or not they already have an account. Exact domains (`example.com` does not include `sales.example.com`; list it too). The address must be verified, unless `RequireVerifiedEmail` is `false`. |
| `AutoProvisionUsers` | `false` | `true` lets someone from an allowed domain with no account and no invitation in: their account is made at their first sign-in and they join the workspace below with `DefaultRole`. Needs `AllowedEmailDomains`, so that not everyone with an account at the provider can join. `false`: only people with an account or a pending invitation can sign in. |
| `DefaultRole` | `Viewer` | The role of people who join automatically: `Viewer`, `Editor` or `Admin` (never `Owner`). |
| `Workspace` | empty | The workspace people join automatically, by the name in its address (`/w/<name>/...`). Empty: the server's only workspace. A server with several workspaces must name one, or nobody joins (the log says so). |

Add as many providers as you like, each with its own ID. Restart with `docker compose up -d`. If a required setting is
missing, the Authority is not https, the ID is not valid, a domain or the role is not valid, or `AutoProvisionUsers` is
on without `AllowedEmailDomains`, Nabu refuses to start and the log names the setting.

#### The same settings as a list

The providers can also be written as a list under `Authentication:OidcProviders`, one entry per provider, with the
ID as `Name` (`DisplayName` is the `Name` when left out). In JSON settings (`appsettings.json`), for example:

```json
{
  "Authentication": {
    "OidcProviders": [
      {
        "Name": "keycloak",
        "DisplayName": "Company login",
        "Authority": "https://sso.example.com/realms/main",
        "ClientId": "nabu",
        "ClientSecret": "",
        "Scopes": [ "openid", "profile", "email" ],
        "AllowedEmailDomains": [ "example.com" ],
        "AutoProvisionUsers": false,
        "DefaultRole": "Viewer"
      }
    ]
  }
}
```

Leave `ClientSecret` empty there and set it as an environment variable, by the entry's position in the list:
`Authentication__OidcProviders__0__ClientSecret=<the client secret>` (in `deploy/web.env`). The whole list can be
given that way too (`Authentication__OidcProviders__0__Name=keycloak`, and so on). Both forms can be used at once, as
long as no ID is used twice.

### 3. How accounts are matched

A provider identifies each person by a permanent ID (its `sub` claim), unique at that provider (its issuer). Nabu
links the issuer and that ID together to a Nabu account and finds the account by them afterwards, never by email
address, so that two providers (or one provider moved to another realm) that happen to give the same ID can never
reach the same account. When someone signs in with an ID that is not linked yet:

1. **An invitation**: if there is a pending invitation for the email address the provider gives, and the provider says
   it has verified that address, the invitation is accepted and a new account is created.
2. **Joining automatically**, only with `AutoProvisionUsers=true`: a verified address in one of the
   `AllowedEmailDomains` gets an account and joins the provider's workspace with `DefaultRole`.
3. **A new server**: if Nabu has no accounts at all, the person continues on the setup page and needs the one-time
   setup code from the server log, like any first account.
4. Otherwise they see "Your ... account isn't linked to a Nabu account", and are told to ask for an invitation.

With `AllowedEmailDomains`, an address outside those domains is turned away before any of this, even for someone who
already has an account and a linked provider ("Your ... account's email address isn't in a domain this server
accepts").

Each refusal is in the audit log as "Sign-in failed", with the address the provider gave. When it matches no account,
the Owners of the server's workspace read it (`Audit__ServerWorkspace`, or the only workspace; see
[install.md](install.md#settings-you-may-want-to-change), ADR 0084), so they can see whom to invite.

**Upgrading from v0.5.** Links made before v1.0 hold the provider's ID without the issuer. Nothing needs doing: the
first time each person signs in with the provider (or links it again), Nabu finds the old link, gives it the new key
in place and signs them in. Nobody is signed out or locked out.

A sign-in is **never** linked to an existing account just because the email addresses match: anyone who could create
an account with that address at the provider could otherwise take the Nabu account over. People who already have a
Nabu account sign in the way they always have, open **Profile**, and choose **Link** next to the provider. They can
unlink it there too, unless it is their only way to sign in.

### 4. Check that it works

1. Open `https://nabu.example.com/Account/Login`. A **Sign in with Acme SSO** button appears.
2. Invite a test address from **Members**, then accept the invitation with the provider's button. You land in the
   workspace.
3. Sign out and sign in again with the button.

### Troubleshooting

| Symptom | Likely cause |
|---|---|
| The provider shows an error about the redirect URI | The redirect URI registered at the provider is not exactly `PublicBaseUrl` + `/signin-oidc-<ID>`. Check the scheme, host, port, ID and that there is no trailing slash. |
| "Sign-in with Acme SSO didn't complete" on the sign-in page | The provider refused the request or Nabu could not redeem the code: often a wrong client secret, or a client that is not allowed the authorization code flow. The web log (`docker compose logs web`) has the provider's reason. |
| "Your Acme SSO account isn't linked to a Nabu account" | There is no pending invitation for the address the provider reported, the provider sent no address (check that the client may use the `email` scope) or did not say it is verified, or the address belongs to an existing account (which must link the provider from its profile). With `AutoProvisionUsers`, also check `Workspace` (the log says when it names no workspace). |
| "Your Acme SSO account's email address isn't in a domain this server accepts" | The provider is limited by `AllowedEmailDomains`, and the address it gave is in another domain, or is not verified. |
| "Acme SSO didn't return the details Nabu needs" | The sign-in came back without the provider's ID for the person, or took too long. Try again; if it keeps happening, check the client's settings at the provider. |
| Startup error naming `Authentication:OpenIdConnect:Providers:<ID>` or `Authentication:OidcProviders:<n>` | A required setting is missing or malformed; the message says which. |

## Servers without passwords

To let people sign in only with Microsoft or other providers, in `deploy/.env` or `deploy/web.env`:

```bash
Authentication__LocalAccounts__Enabled=false
```

Then every password page and endpoint is gone (they answer 404): signing in with a password, registering, resetting
and changing passwords, email confirmation, two-factor sign-in, and creating an account from an invitation with a
password. Invitations are accepted with a provider's button. Nabu refuses to start if no other way to sign in is set
up, since nobody could sign in. On a new server, the first account is created by signing in with a provider and then
entering the setup code from the server log.
