# Setting up Microsoft sign-in and email

Nabu uses **one** Microsoft Entra ID app registration for two things:

| Feature | How it signs in | Permissions |
|---|---|---|
| "Sign in with Microsoft" (SEC-16) | As the person, in their browser | Delegated: `openid`, `profile`, `email`, `User.Read` |
| Sending email through Microsoft Graph (`Email:Provider=Graph`) | As the app (client credentials), from the background worker | Application: `Mail.Send`, **limited to one mailbox** (step 6) |

You need someone who can create app registrations in your tenant (Application Developer or higher) and, for email,
an Exchange administrator.

Both features are optional. To use only email and password accounts, set `Authentication__Microsoft__Enabled=false`.
To send email through your own SMTP server instead of Graph, set `Email__Provider=Smtp`. Other identity providers,
two-factor sign-in for password accounts, and turning passwords off altogether are in [sign-in.md](sign-in.md).

Throughout this guide, `https://nabu.example.com` stands for your `PublicBaseUrl`: the address people type to reach
Nabu. Every URL Nabu gives to Microsoft is built from `PublicBaseUrl`, so set it before you start and use exactly the
same value (scheme, host and port) in the app registration.

## 1. Register the app

1. Sign in to the [Microsoft Entra admin center](https://entra.microsoft.com) and go to
   **Entra ID** > **App registrations** > **New registration**.
2. **Name**: `Nabu` (people see this name on the Microsoft sign-in page).
3. **Supported account types**:
   - **Accounts in this organizational directory only** if only your organisation will use this Nabu server
     (the usual choice).
   - **Accounts in any organizational directory** if people from several organisations will sign in. Then use
     `AllowedTenantIds` (step 5) to list the organisations you accept.
   - Personal Microsoft accounts (outlook.com, live.com) work too, but they can never join a workspace
     automatically; they need an invitation.
4. **Redirect URI**: platform **Web**, value `https://nabu.example.com/signin-oidc`.
5. Select **Register**.
6. On the **Overview** page, copy the **Application (client) ID** and the **Directory (tenant) ID**.

Do not tick the **Access tokens** or **ID tokens** boxes under *Implicit grant and hybrid flows*: Nabu uses the
authorization code flow with PKCE and never needs them.

## 2. Give Nabu a credential: a client secret or a certificate

The app proves who it is to Microsoft with **either** a client secret **or** a certificate (SEC-19), never both: if
both are set, Nabu refuses to start. A certificate is the better choice where your security policy prefers it: its
private key never leaves the server, and Microsoft allows certificates to be valid for longer than secrets.

### Option A: a client secret

1. In the app registration, open **Certificates & secrets** > **Client secrets** > **New client secret**.
2. Choose an expiry that matches your rotation policy (Microsoft allows at most 24 months) and select **Add**.
3. Copy the secret **Value** straight away. It is shown only once. Note the **Expires** date too.

The secret is a password for the app: never put it in `appsettings.json` or commit it. Supply it only as the
environment variable `Authentication__Microsoft__ClientSecret` (in `deploy/.env`), as a Docker secret, or with
`dotnet user-secrets` in development. CI fails the build if a secret value appears in any `appsettings*.json` file.

Tell Nabu when the secret expires, so that owners and admins are warned in time (ADM-11): set
`Authentication__Microsoft__ClientSecretExpiresOn` to the **Expires** date, written as `YYYY-MM-DD` (for example
`2027-06-30`). From 30 days before, owners and admins see a banner in Nabu; from 7 days before, they are also emailed
every day until the secret is renewed. Nabu counts the secret as expiring at the start of that day (UTC). Workspace
settings show which credential is in use and when it expires. To give the exact time instead, set
`Authentication__Microsoft__ClientSecretExpiresUtc` (for example `2027-06-30T09:15:00Z`); set one of the two, not
both.

### Option B: a certificate

1. Make an RSA certificate with its private key, for example with OpenSSL (valid for two years here):

   ```bash
   openssl req -x509 -newkey rsa:3072 -sha256 -days 730 -nodes -subj "/CN=Nabu" \
     -keyout nabu-entra.key -out nabu-entra.crt
   openssl pkcs12 -export -inkey nabu-entra.key -in nabu-entra.crt -out entra-certificate.pfx
   ```

   The second command asks for a password that protects the PFX file. Delete `nabu-entra.key` once the PFX exists.
   On Windows, a certificate made with `New-SelfSignedCertificate` or issued by your own certificate authority works
   just as well.
2. In the app registration, open **Certificates & secrets** > **Certificates** > **Upload certificate** and upload
   the public part only (`nabu-entra.crt`, or a `.cer` file exported from Windows). Never upload the PFX file.
3. Give Nabu the PFX file and its password:
   - **Docker Compose:** copy `entra-certificate.pfx` into the `deploy` folder, make it readable by the container's
     user and nobody else (`sudo chown 1654 entra-certificate.pfx && sudo chmod 400 entra-certificate.pfx`), add
     `docker-compose.entra-certificate.yml` to `COMPOSE_FILE` in `.env`, and set
     `Authentication__Microsoft__Certificate__Password` in `.env`. Leave `Authentication__Microsoft__ClientSecret`
     empty. The overlay mounts the file as a Docker secret at `/run/secrets/entra_certificate.pfx` and points
     `Authentication__Microsoft__Certificate__Path` at it.
   - **Without Docker:** set `Authentication__Microsoft__Certificate__Path` to the PFX file's full path and
     `Authentication__Microsoft__Certificate__Password` to its password (as environment variables, or with
     `dotnet user-secrets` in development).
   - **Windows certificate store:** import the PFX into the **Personal** store of the account Nabu runs as (or of the
     computer), give that account access to the private key, and set `Authentication__Microsoft__Certificate__Thumbprint`
     to the certificate's thumbprint, with `Authentication__Microsoft__Certificate__StoreLocation` set to
     `CurrentUser` (the default) or `LocalMachine`. No path or password is needed. The store is for Windows: on Linux
     there is no `LocalMachine` Personal store, so use the PFX file there.

**Other names for the same settings.** The certificate settings can also be written as
`Authentication:Microsoft:ClientCertificate`, with `Source` saying where the certificate is:

| `ClientCertificate` setting | Same as | Meaning |
|---|---|---|
| `Source` | | `None` (the default: use the client secret), `File` or `Store` |
| `Path` | `Certificate:Path` | With `File`: the PFX file |
| `Password` | `Certificate:Password` | With `File`: the PFX file's password (a secret: environment variable `Authentication__Microsoft__ClientCertificate__Password` only) |
| `Thumbprint` | `Certificate:Thumbprint` | With `Store`: the certificate's thumbprint |
| `StoreLocation` | `Certificate:StoreLocation` | With `Store`: `CurrentUser` (the default) or `LocalMachine` |

For example `Authentication__Microsoft__ClientCertificate__Source=File` with
`Authentication__Microsoft__ClientCertificate__Path=/run/secrets/entra_certificate.pfx`. Use one form or the other:
if both name a certificate, Nabu refuses to start and says so. `appsettings.json` lists the `ClientCertificate`
settings, empty.

The certificate's password is a secret like the client secret: only in `.env`, a Docker secret or user-secrets, never
in `appsettings.json`. Nabu reads the certificate's expiry from the certificate itself, so the banner and the daily
emails need no extra setting. If the file is missing, the password is wrong, the thumbprint is in no store Nabu can
open, or the certificate has no private key, Nabu refuses to start and its log names the setting to fix (never the password).

For sign-in, Nabu redeems the sign-in code with a short-lived client assertion signed by the certificate (as
Microsoft documents for certificate credentials); for email, the Graph client authenticates with the certificate.

### Renewing the credential

Do this before the old one expires; the banner and emails tell you when.

- **Client secret:** create a new secret (step A), put its value in `Authentication__Microsoft__ClientSecret` and its
  expiry in `Authentication__Microsoft__ClientSecretExpiresOn`, restart Nabu (`docker compose up -d`), check that
  "Sign in with Microsoft" works, then delete the old secret in the Entra admin centre.
- **Certificate:** make and upload a new certificate (step B; the app registration can hold both while you switch),
  replace the PFX file and its password, restart Nabu, check sign-in, then delete the old certificate in the Entra
  admin centre. Nabu loads the certificate once at start, so a replaced file is used only after a restart.

## 3. Add the sign-in permissions

1. Open **API permissions**. `Microsoft Graph` > `User.Read` (delegated) is usually there already.
2. Select **Add a permission** > **Microsoft Graph** > **Delegated permissions** and add `openid`, `profile` and
   `email`.
3. Optional: select **Grant admin consent for <your organisation>** so that people aren't asked to consent the first
   time they sign in.

Nabu asks for the `email` scope so that Microsoft includes the person's email address, which is matched against
pending invitations. It never uses the email address to find an existing account (see "How accounts are matched").

## 4. Configure Nabu

In `deploy/.env`:

```bash
Authentication__Microsoft__Enabled=true
Authentication__Microsoft__TenantId=<Directory (tenant) ID>
Authentication__Microsoft__ClientId=<Application (client) ID>
# Option A, a client secret (step 2):
Authentication__Microsoft__ClientSecret=<secret value from step 2>
Authentication__Microsoft__ClientSecretExpiresOn=<its expiry date, YYYY-MM-DD>
# Option B, a certificate (step 2): leave ClientSecret empty and set
#Authentication__Microsoft__Certificate__Password=<the PFX file's password>
```

For a registration that accepts several organisations, set `Authentication__Microsoft__TenantId=organizations`
(work and school accounts) or `common` (also personal accounts).

Restart the web container (`docker compose up -d`). If a value is missing or malformed, Nabu refuses to start and the
log (`docker compose logs web`) says which setting to fix. If `Enabled` is `true` but the IDs are empty, Nabu starts
and simply hides the "Sign in with Microsoft" button.

## 5. Decide who may sign in and who joins automatically

These settings are lists or less common, so put them in `deploy/web.env` or `deploy/appsettings.Production.json`:

| Setting | Default | Meaning |
|---|---|---|
| `Authentication__Microsoft__AllowedTenantIds__0`, `__1`, ... | empty | If any are set, only people from these directory (tenant) IDs may sign in or link a Microsoft account. Everyone else sees "Your Microsoft organisation isn't allowed to sign in". |
| `Authentication__Microsoft__AutoProvisionUsers` | `true` | People from a workspace's linked organisation join it the first time they sign in, without an invitation. |
| `Authentication__Microsoft__DefaultRole` | `Viewer` | The role they get: `Viewer`, `Editor` or `Admin`. Nobody ever becomes an Owner automatically. |

A workspace is linked to an organisation in one of two ways:

- The very first account on the server is created with "Sign in with Microsoft": the new workspace is linked to that
  person's organisation.
- An owner opens **Workspace settings** > **Microsoft sign-in** and selects **Let people from my organisation join**.
  This uses the organisation of the owner's own linked Microsoft account; nobody can type in another organisation.
  **Stop automatic joining** removes the link; people who already joined keep their access.

Each organisation can be linked to only one workspace on a server, and personal Microsoft accounts are never linked
(otherwise anyone with an outlook.com address could join).

### How accounts are matched

When someone signs in with Microsoft, Nabu identifies them by their **tenant ID and object ID**, never by email
address. If no Nabu account is linked to that Microsoft account yet, Nabu tries, in this order:

1. **A pending invitation** for the email address Microsoft reports: the invitation is accepted and a new account is
   created.
2. **Automatic joining**: if the person's organisation is linked to a workspace and `AutoProvisionUsers` is `true`,
   they join it with `DefaultRole`.
3. **Setup**: on a brand-new server with no accounts, the person continues on the setup page and needs the one-time
   setup code from the server log, like any first account.
4. Otherwise they see "Ask your administrator for an invitation."

A Microsoft sign-in is **never** linked to an existing Nabu account just because the email addresses match: that
would let anyone who controls a Microsoft account with your address take over your Nabu account. To use Microsoft
with an existing email and password account, sign in with the password first, open **Profile** and select **Link
Microsoft account**. You can unlink it there too, unless it is your only way to sign in (set a password first).

## 6. Email through Microsoft Graph, limited to one mailbox

Skip this step if you use SMTP (`Email__Provider=Smtp`).

Nabu sends invitations and password resets from one mailbox, for example `nabu@contoso.com` (a shared mailbox works
and needs no licence). The Graph permission `Mail.Send` granted in Entra ID would let the app send as **any**
mailbox in your organisation. Use Exchange Online's **RBAC for Applications** instead, so that the app can send only
as Nabu's mailbox.

> **Important:** do not also grant `Mail.Send` under **API permissions** in Entra ID. Permissions granted there and in
> Exchange add up, so an Entra ID grant would undo the limit. If you added it earlier, remove it and revoke its admin
> consent.

1. Create the mailbox Nabu sends from, for example the shared mailbox `nabu@contoso.com`.
2. In the Entra admin center, open **Entra ID** > **Enterprise applications**, find **Nabu**, and copy its
   **Application ID** and **Object ID**. (The Object ID shown under *App registrations* is a different value and
   won't work here.)
3. Connect to Exchange Online PowerShell as a member of the **Organization Management** role group:

   ```powershell
   Connect-ExchangeOnline
   ```

4. Tell Exchange about the app's service principal:

   ```powershell
   New-ServicePrincipal -AppId <Application ID> -ObjectId <Object ID> -DisplayName "Nabu"
   ```

5. Create a scope that contains only Nabu's mailbox:

   ```powershell
   New-ManagementScope -Name "Nabu sender" -RecipientRestrictionFilter "EmailAddresses -eq 'nabu@contoso.com'"
   ```

6. Let the app send mail, but only within that scope:

   ```powershell
   New-ManagementRoleAssignment -App <Object ID> -Role "Application Mail.Send" -CustomResourceScope "Nabu sender"
   ```

7. Check the result. The first command should show `InScope` as `True`, the second as `False`:

   ```powershell
   Test-ServicePrincipalAuthorization -Identity <Object ID> -Resource nabu@contoso.com
   Test-ServicePrincipalAuthorization -Identity <Object ID> -Resource someone.else@contoso.com
   ```

Exchange caches app permissions for between 30 minutes and 2 hours, so a test email may fail with an access error
for a while after you make these changes.

Then configure Nabu in `deploy/.env`:

```bash
Email__Provider=Graph
Email__FromAddress=nabu@contoso.com
Email__Graph__SenderUserIdOrUpn=nabu@contoso.com
# Only if Authentication__Microsoft__TenantId is "organizations" or "common":
Email__Graph__TenantId=<Directory (tenant) ID>
```

Sending uses the same client ID and secret as sign-in. Email is always sent by the background worker, never during a
web request. Open **Workspace settings** > **Email** > **Send test email** to check the configuration; failures are
shown there and in the log, without the message body or any secret.

## 7. Check that it works

1. Open `https://nabu.example.com/Account/Login`. The **Sign in with Microsoft** button appears.
2. Sign in with an account that has a pending invitation (or from the linked organisation). You land in the
   workspace.
3. Sign in with an account from an organisation that isn't in `AllowedTenantIds` (if you set it). You are refused.
4. Send a test email from **Workspace settings**.

## Troubleshooting

| Symptom | Likely cause |
|---|---|
| Microsoft shows `AADSTS50011: The redirect URI ... does not match` | The redirect URI in the app registration isn't exactly `PublicBaseUrl` + `/signin-oidc`. Check the scheme, host, port and trailing slash. |
| Microsoft shows `AADSTS7000215: Invalid client secret` | The secret is wrong or expired: create a new one (step 2, "Renewing the credential"). |
| Microsoft shows `AADSTS700027` (client assertion) or `AADSTS700024` | The certificate in the PFX file is not the one uploaded to the app registration, or it has expired. Upload its public part again, or make a new one (step 2, option B). |
| Startup error naming `Authentication:Microsoft:Certificate` | The PFX file is missing, unreadable by the container's user, has a different password, or has no private key. The message says which. |
| Startup error "set either the client secret ... or a certificate, not both" | Clear `Authentication__Microsoft__ClientSecret` when you switch to a certificate (or the certificate settings when you switch back). |
| "Sign in with Microsoft" button is missing | `Authentication__Microsoft__TenantId` or `ClientId` is empty. The log says so at startup. |
| "Your Microsoft account isn't linked to a Nabu account" | No invitation for the email address Microsoft reported, and the organisation isn't linked to a workspace (or `AutoProvisionUsers` is `false`). Invite the person with the address shown in their Microsoft profile. |
| Test email fails with `ErrorAccessDenied` | The RBAC assignment (step 6) is missing, still being cached, or scoped to a different mailbox than `Email__Graph__SenderUserIdOrUpn`. |
| Startup error mentioning `organizations` and email | Graph email needs a real tenant ID: set `Email__Graph__TenantId`. |

## The browser extension

The extension needs no Microsoft-specific setup: it opens Nabu's own sign-in page, which offers the Microsoft button.
Its redirect URI is configured separately with `Authentication__Extension__RedirectUris__0` (see the extension's
options page for the value to use, and [the extension guide](extension.md)).
