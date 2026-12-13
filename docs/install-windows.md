# Installing Nabu on Windows Server (IIS)

This guide installs Nabu on Windows Server with IIS and SQL Server, with one script (DEP-02, ADR 0052). To install on
Linux with Docker instead, see [install.md](install.md). Allow about 30 minutes, most of it for SQL Server.

The script does everything that needs doing on the server, and runs again to upgrade:

1. it turns on the IIS features Nabu needs;
2. it checks the ASP.NET Core 10 Hosting Bundle, and installs it from a file you give it when it is missing;
3. it checks SQL Server, with Full-Text Search;
4. it copies the application into place;
5. it creates Nabu's database and its separate audit database, and gives the site its own database login, with no
   password anywhere: the site signs in to SQL Server as its own Windows identity, `IIS APPPOOL\Nabu`;
6. it creates the application pool (No Managed Code) and the IIS site with your HTTPS certificate. It writes Nabu's
   settings to `appsettings.Production.json` in the application folder, and keeps the secrets (the SMTP password, the
   encryption key) only as the application pool's environment variables ([section 4](#4-settings)). IIS answers
   Nabu's address only on this computer (`127.0.0.1`), or on an internal address you give;
7. when the server has no Microsoft Edge, it installs Playwright's Chromium, which prints PDFs;
8. it applies the database changes (`--migrate-only`), starts the site, and waits until Nabu answers.

People reach Nabu through Cloudflare Tunnel, with `cloudflared` running as a Windows service on the same computer, or
through your reverse proxy ([section 3](#3-how-people-reach-nabu)): the same rule as the Docker install, where Nabu is
never open to the network itself. The only download is Playwright's Chromium (step 7), and only when there is no Edge,
so the script works on a server without internet access: install Edge there, or go without PDF export.

## 1. What you need

| | |
|---|---|
| Server | Windows Server 2019, 2022 or 2025 (Desktop Experience or Server Core), 2 CPU cores, 4 GB RAM, 20 GB disk plus room for screenshots |
| SQL Server | SQL Server 2019 or later with **Full-Text Search**, on this server or another one, or Azure SQL Database ([below](#azure-sql-database)). The free Express edition is enough: SQL Server 2025 Express includes Full-Text Search; for 2022 or earlier download "Express with Advanced Services". Either way, choose the "Full-Text and Semantic Extractions for Search" feature. You need to be a SQL Server administrator (sysadmin) to install Nabu. |
| .NET | The ASP.NET Core 10 Hosting Bundle (`dotnet-hosting-10.x.x-win.exe`) from <https://dotnet.microsoft.com/download/dotnet/10.0>, installed or downloaded for the script to install |
| Address | A domain name for Nabu, for example `nabu.example.com`. People reach it through Cloudflare Tunnel or your reverse proxy ([section 3](#3-how-people-reach-nabu)). |
| Certificate | A TLS certificate for that name, with its private key, in the computer's Personal store (`Cert:\LocalMachine\My`). Note its thumbprint. Only Cloudflare or your proxy sees it, so a [Cloudflare origin certificate](https://developers.cloudflare.com/ssl/origin-configuration/origin-ca/) or one from your own certificate authority is enough. |
| Nabu | `nabu-<version>-win-x64.zip`, `Install-Nabu.ps1` and `Invoke-NabuCommand.ps1` from the [release](https://github.com/benringrose/Nabu/releases) |

Optional:

- **OCR.** To find sensitive text in screenshots (PRV-10), install Tesseract (for example the UB Mannheim build) in
  `C:\Program Files\Tesseract-OCR`, or give its path with `-TesseractPath`.
- **PDF export.** Nabu prints PDFs with a Chromium browser. The script uses Microsoft Edge when it is installed, or a
  browser you give with `-ChromiumPath`. When there is neither, or with `-InstallChromium`, it installs Playwright's
  Chromium (about 100 MB, downloaded from Playwright's servers) in `C:\Nabu\playwright`, which an upgrade keeps and
  brings up to date. If that download fails, as on a server without internet access, the script says so and carries
  on: PDF export then says it is not available, and Word, HTML, Markdown and the guide file still work. Install Edge
  and run the script again to add it.

## 2. Install

Copy the release files to the server, then open **Windows PowerShell as Administrator** (not PowerShell 7) in their
folder:

```powershell
Unblock-File .\Install-Nabu.ps1
```

For Cloudflare Tunnel, with `cloudflared` on this computer:

```powershell
.\Install-Nabu.ps1 -PackagePath .\nabu-1.0.0-win-x64.zip -HostName nabu.example.com -CertificateThumbprint 3F2A9C... -SqlServer 'localhost\SQLEXPRESS' -HostingBundlePath .\dotnet-hosting-10.0.0-win.exe -EncryptFiles -ProxyMode Cloudflare -SmtpHost smtp.example.com -EmailFrom nabu@example.com -SmtpUsername nabu -SmtpPassword (Read-Host -AsSecureString)
```

For a reverse proxy on another computer (here at `10.0.0.10`), with this server at `10.0.0.5`:

```powershell
.\Install-Nabu.ps1 -PackagePath .\nabu-1.0.0-win-x64.zip -HostName nabu.example.com -CertificateThumbprint 3F2A9C... -SqlServer 'localhost\SQLEXPRESS' -EncryptFiles -BindingAddress 10.0.0.5 -ProxyMode Nginx -ProxyNetworks 10.0.0.10/32 -SmtpHost smtp.example.com -EmailFrom nabu@example.com
```

Nabu sends email (invitations, password resets, notifications) and does not start without a way to, so a new install
needs one of two: your mail server (`-SmtpHost`, as above), or sign-in with Microsoft (`-EntraTenantId`,
`-EntraClientId`, `-EntraCertificateThumbprint`), which sends through Microsoft Graph from the mailbox `-EmailFrom`
names ([microsoft-setup.md](microsoft-setup.md)). Either way give `-EmailFrom`. The script stops before changing
anything if they are missing.

| Parameter | Default | |
|---|---|---|
| `-PackagePath` | (required) | The release zip. |
| `-HostName` | (required) | The name people type, without `https://`. |
| `-CertificateThumbprint` | (required) | The site's certificate in `Cert:\LocalMachine\My`. |
| `-Port` | `443` | The HTTPS port. |
| `-BindingAddress` | `127.0.0.1` | The IPv4 address IIS answers Nabu's name on: `127.0.0.1` (this computer only) for `cloudflared` here, an internal address of this computer for a reverse proxy elsewhere, or `*` for every address (not recommended). An upgrade keeps the site's address unless you give this. |
| `-ProxyMode` | (unchanged) | `Cloudflare` (`cloudflared`, which sends the visitor's address in `CF-Connecting-IP`), `Nginx` (any reverse proxy that sends `X-Forwarded-For`) or `None`. Nabu uses that address for rate limits, the audit log and sign-in records. An upgrade keeps the setting unless you give this. |
| `-ProxyNetworks` | `127.0.0.1/32`, `::1/128` | The addresses the proxy connects from, in CIDR notation. Nabu takes the visitor's address from the proxy's header only from these. The default, this computer, is right for `cloudflared` here. |
| `-SiteName` | `Nabu` | The IIS site and application pool. The site signs in to SQL Server as `IIS APPPOOL\<SiteName>`. |
| `-AppPath` | `C:\Nabu\app` | The application. Replaced on every upgrade: keep nothing of yours in it. |
| `-DataPath` | `C:\Nabu\data` | Screenshots (`blobs`) and backups. Never touched by an upgrade. |
| `-SqlServer` | `localhost` | The SQL Server instance, such as `localhost\SQLEXPRESS` or `sql01.example.com,1433`, or an Azure SQL server, such as `nabu-sql.database.windows.net`. |
| `-SqlAdminCredential` | you, with Windows authentication | A SQL login the script signs in as to check SQL Server and create Nabu's databases and login, such as Azure SQL's server admin: `-SqlAdminCredential (Get-Credential)`. Used only while the script runs, never stored. |
| `-SqlAuthentication` | `Windows` (`SqlPassword` on Azure SQL Database) | How the site signs in: `Windows`, as its own Windows identity with no password anywhere, or `SqlPassword`, with a SQL login of its own (SQL Server must allow SQL logins, "mixed mode"). An upgrade keeps how the site signs in unless you give this. |
| `-Database`, `-AuditDatabase` | `Nabu`, `NabuAudit` | The two databases. |
| `-SqlLogin` | `IIS APPPOOL\<SiteName>` (`nabu_app` with `SqlPassword`) | The Windows login the site uses. For SQL Server on another computer, use this computer's account (`DOMAIN\SERVER$`) or a group managed service account that runs the application pool. With `-SqlAuthentication SqlPassword`, the name of the site's SQL login. |
| `-SqlPassword` | made on the first install | With `-SqlAuthentication SqlPassword`, the SQL login's password, a `SecureString`. Without it a new install makes a long random one and an upgrade keeps the one the site has; giving one changes it. It is kept only in the application pool's environment variables, in the connection strings. |
| `-TrustServerCertificate` | `$true` (`$false` for Azure SQL) | Trust SQL Server's certificate without checking it, right for SQL Server on this computer. Pass `$false` when it has a certificate this server trusts. Azure SQL's (`*.database.windows.net`) are checked unless you pass `$true`. |
| `-HostingBundlePath` | | The Hosting Bundle installer, used only if it is not installed yet. |
| `-EncryptFiles` | off | Encrypt stored files at rest (SEC-10) with a key made on the first install. |
| `-EntraTenantId`, `-EntraClientId`, `-EntraCertificateThumbprint` | | "Sign in with Microsoft" with a certificate instead of a client secret (SEC-19); see [microsoft-setup.md](microsoft-setup.md). The certificate goes in `Cert:\LocalMachine\My`; the script gives the site read access to its private key. Without `-SmtpHost`, email goes through Microsoft Graph with the same app registration. |
| `-EmailFrom` | (required on a new install) | The address email comes from; with Microsoft Graph, also the mailbox that sends. |
| `-SmtpHost`, `-SmtpPort` | port `587` | Your mail server. Given, Nabu sends with SMTP rather than Microsoft Graph. |
| `-SmtpSecurity` | `StartTls` | `StartTls`, `SslOnConnect` (usually port 465), `Auto` or `None` (only for a relay on this computer or your network). |
| `-SmtpUsername`, `-SmtpPassword` | | The mail server's sign-in, if it needs one. `-SmtpPassword` is a `SecureString`: `-SmtpPassword (Read-Host -AsSecureString)` asks for it without showing it or keeping it in the command history. |
| `-TesseractPath`, `-ChromiumPath` | found when installed | OCR and PDF export, above. |
| `-InstallChromium` | off | Install Playwright's Chromium for PDF export even when Edge is installed. An install that has it keeps it. |
| `-BrowsersPath` | `C:\Nabu\playwright` | Where Playwright's Chromium goes: beside `-AppPath`, which an upgrade replaces. |
| `-ReadyTimeoutSeconds` | `300` | How long to wait for Nabu to answer after it starts. |

The script applies the database changes itself before it starts the site, so any problem with them shows in its
window. It then asks Nabu's `/health/ready` on the address IIS answers on, by its name, so this works before Cloudflare
or your proxy is set up.

At the end the script prints Nabu's address and, on a new install, the one-time setup code. Open
`https://nabu.example.com/Setup` and enter the code to create the first account, which owns the first workspace. The
code is also in the Application event log (Event Viewer), and a new one is made each time Nabu starts until the first
account exists.

### Azure SQL Database

Nabu's databases can be on Azure SQL Database (ADR 0086). Create the Azure SQL server and the two databases
`Nabu` and `NabuAudit` first, with the service tier you choose, and let this server through its firewall: see
[install.md, "Azure SQL Database"](install.md#azure-sql-database). Then give the server and its admin:

```powershell
.\Install-Nabu.ps1 -PackagePath .\nabu-1.0.0-win-x64.zip -HostName nabu.example.com -CertificateThumbprint 3F2A9C... -SqlServer nabu-sql.database.windows.net -SqlAdminCredential (Get-Credential -Message 'Azure SQL server admin') -EncryptFiles -ProxyMode Cloudflare -SmtpHost smtp.example.com -EmailFrom nabu@example.com
```

The script checks that both databases exist (it does not create them on Azure: their tier sets their price), creates
the SQL login `nabu_app` with a long random password and its users in both databases, and keeps the connection strings
with that password only in the application pool's environment variables. Give `-SqlAdminCredential` again on each
upgrade. Azure keeps the databases' backups: Nabu's backups hold the files and the time to restore the databases to
([backup.md](backup.md#azure-sql-database)).

Give the admin to `Invoke-NabuCommand.ps1` too, for the commands that need one:
`.\Invoke-NabuCommand.ps1 -SqlAdminCredential (Get-Credential) backup`.

**With the server's managed identity instead** (an Azure VM, no password anywhere): make an Entra user an
administrator of the Azure SQL server, then in the application pool's environment variables set
`ConnectionStrings__Default` and `ConnectionStrings__Audit` to
`Server=tcp:nabu-sql.database.windows.net,1433;Database=Nabu;Authentication=Active Directory Managed Identity;Encrypt=True`
(and `Database=NabuAudit`), and `Database__AppLogin` to the identity's name (for a VM's own identity, the VM's name).
Then, signed in as that Entra administrator:

```powershell
.\Invoke-NabuCommand.ps1 -SqlAdminAuthentication ActiveDirectoryInteractive db provision
```

creates the identity's users in both databases (only an Entra sign-in can add Entra users). `Install-Nabu.ps1` keeps
such connection strings on an upgrade and leaves the users alone.

## 3. How people reach Nabu

IIS answers Nabu's address only on `-BindingAddress`. A request for it on any other address of the server gets an
error page from IIS, never Nabu. Choose one of these two ways in.

### Option A: Cloudflare Tunnel, with `cloudflared` as a Windows service

`cloudflared` runs on this server as a Windows service. It connects out to Cloudflare, so no port has to be open to the
internet, and passes people's requests to IIS on `127.0.0.1`.

1. Install Nabu with the default `-BindingAddress` and `-ProxyMode Cloudflare`, as above.
2. In the [Cloudflare dashboard](https://one.dash.cloudflare.com/), open **Zero Trust > Networks > Tunnels** and choose
   **Create a tunnel**. Pick **Cloudflared**, give it a name such as `nabu`, and choose **Windows** as the environment.
3. Download and install `cloudflared` for Windows (the `cloudflared-windows-amd64.msi` from
   [its releases](https://github.com/cloudflare/cloudflared/releases)). Then, in a **command prompt as Administrator**,
   run the command Cloudflare shows, with your token:

   ```bat
   cloudflared.exe service install eyJh...
   ```

   This installs the **Cloudflared agent** service, which starts with Windows. `Get-Service cloudflared` shows it
   running, and the tunnel shows as healthy in the dashboard.
4. Add a **public hostname** to the tunnel: your subdomain and domain (for example `nabu` and `example.com`), service
   type **HTTPS**, URL **`127.0.0.1:443`** (or `127.0.0.1:<Port>`). Use the address, not `localhost`, which Windows
   may turn into the IPv6 address `::1`, where IIS does not answer Nabu.
5. Under **Additional application settings > TLS**, set **Origin Server Name** to Nabu's name (`nabu.example.com`).
   IIS has a certificate only for that name, so `cloudflared` must ask for it by name. If your certificate is
   self-signed, turn on **No TLS Verify** as well; the connection never leaves this computer. Save.

Cloudflare creates the DNS record and the certificate people see. WebSockets, which show export progress, are on by
default. A Cloudflare origin certificate is the simplest certificate for IIS here: create one under **SSL/TLS > Origin
Server** in the dashboard, import it into `Cert:\LocalMachine\My` with its key, and give its thumbprint to the script.

### Option B: your reverse proxy

The proxy (Nginx, Nginx Proxy Manager, HAProxy, a load balancer) holds the certificate people see and passes their
requests to IIS on this server's internal address.

1. Install Nabu with `-BindingAddress` set to this server's internal address, `-ProxyMode Nginx`, and
   `-ProxyNetworks` set to the proxy's address, as in the second example above. Nabu takes the visitor's address from
   `X-Forwarded-For` only when it comes from those addresses.
2. Point the proxy at `https://<the internal address>:443`. It must ask for Nabu's name in TLS (SNI) and keep the
   `Host` header, pass the visitor's address in `X-Forwarded-For`, allow WebSockets, and take uploads of up to 100 MB.
   For Nginx:

   ```nginx
   location / {
       proxy_pass https://10.0.0.5;
       proxy_ssl_server_name on;
       proxy_ssl_name nabu.example.com;
       proxy_http_version 1.1;
       proxy_set_header Host $host;
       proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
       proxy_set_header X-Forwarded-Proto $scheme;
       proxy_set_header Upgrade $http_upgrade;
       proxy_set_header Connection $connection_upgrade;
   }
   ```

   with `client_max_body_size 100m;` in the `server` block and the `map` from [install.md](install.md#option-b-your-nginx-proxy)
   in the `http` block.
3. In Windows Firewall, let only the proxy reach port 443 of this server. IIS turns on a rule for HTTPS from anywhere
   when it is installed; if no other site on this server needs it, turn it off:

   ```powershell
   New-NetFirewallRule -DisplayName 'Nabu from the reverse proxy' -Direction Inbound -Protocol TCP -LocalPort 443 -RemoteAddress 10.0.0.10 -Action Allow
   Disable-NetFirewallRule -DisplayName 'World Wide Web Services (HTTPS Traffic-In)'
   ```

### Upgrading from an earlier install

Installs made before this version answered on every address of the server (`*`). The script keeps that on an
upgrade, so nobody is cut off, and prints a warning. Once Cloudflare Tunnel or your proxy is set up, run the script
again with `-BindingAddress` and `-ProxyMode`.

## 4. Settings

Nabu's settings are in two places (ADR 0052):

- **`C:\Nabu\app\appsettings.Production.json`** holds the settings that are not secret. The script writes the
  connection strings (which have no password: the site signs in as its Windows identity), `PublicBaseUrl`, the storage
  and backup folders, the proxy settings (`Proxy:Mode`, `Proxy:KnownNetworks`), email (`Email:Provider`,
  `Email:FromAddress`, `Email:Smtp:Host`, ...), sign-in with Microsoft, and the OCR and PDF programs. Add others to it
  as JSON, with the names from [install.md](install.md#3-fill-in-env) (`AI__Enabled` there is `"AI": { "Enabled":
  true }` here), then recycle the application pool. Keep it plain JSON, without comments: the script reads it, and
  stops before changing anything if it cannot.
- **The application pool's environment variables** hold the secrets: the SMTP password (`Email__Smtp__Password`), the
  encryption key (`Storage__Encryption__Key`), and any other secret you add, such as `AI__Default__ApiKey` or
  `Authentication__OidcProviders__0__ClientSecret`. They are in IIS Manager, **Application Pools**, **Nabu**, **Advanced
  Settings**, **Environment Variables**, and stored in `C:\Windows\System32\inetsrv\config\applicationHost.config`,
  which only administrators can read. An environment variable wins over the same setting in the file.

Running the script again keeps what you added to either, and keeps the email settings unless you give the email
parameters again. The upgrade copies the new application around `appsettings.Production.json` and leaves it in place.
If the script finds a secret in the file (a setting whose name ends in `Password`, `Secret`, `ApiKey`, `Key` and the
like, or a connection string with a password), it moves it to the application pool and says so. Never put a secret in
`web.config` or `appsettings.json` in the application folder: an upgrade replaces them, and they are not where Nabu's
secrets belong (the CI check refuses committed ones).

If you turned on `-EncryptFiles`, **keep a copy of `Storage__Encryption__Key`** somewhere safe, apart from your
backups: nothing can open the files without it.

## 5. Upgrade

Download the new release and run the same command with the new zip. The script stops the site, replaces the
application, updates the databases' permissions, applies the database changes, starts the site again, and waits until
Nabu answers. Your data, the settings you added, the address IIS answers on and the proxy settings are kept. Read
[upgrading.md](upgrading.md) first, and back up.

Installs made with the script of v0.5 or earlier kept every setting as an application pool variable. The upgrade
moves the ones the script manages (the connection strings, `PublicBaseUrl`, email, proxy and the others above) to
`appsettings.Production.json`; the secrets, and the variables you added yourself, stay in the pool. It also installs
Playwright's Chromium if the server has no Edge (`-InstallChromium` to have it anyway).

## 6. Back up, and Nabu's other commands

`Invoke-NabuCommand.ps1`, next to the install script, runs Nabu's operator commands with the site's own settings. Run
it in Windows PowerShell as Administrator, as a SQL Server administrator:

```powershell
.\Invoke-NabuCommand.ps1 backup
```

The backup (both databases and every stored file, with a checksum of each, [backup.md](backup.md)) goes in
`C:\Nabu\data\backups`; the install script gave SQL Server's service account access to that folder, as SQL Server
writes its part itself. To back up every night with a scheduled task, and copy the backups off the server, follow
[backup.md](backup.md#windows-server-iis). To restore, which checks the backup first, then stops the site and starts it
again:

```powershell
.\Invoke-NabuCommand.ps1 restore nabu-20261207-120000 --yes
```

The other commands work the same way, for example `.\Invoke-NabuCommand.ps1 workspace export acme
C:\Nabu\data\backups\acme.nabu-workspace.zip` ([workspace-export.md](workspace-export.md)),
`.\Invoke-NabuCommand.ps1 storage migrate --from LocalDisk --to AzureBlob` ([storage.md](storage.md)),
`.\Invoke-NabuCommand.ps1 user reset-2fa someone@example.com` ([sign-in.md](sign-in.md)), or
`.\Invoke-NabuCommand.ps1 jobs list` and `.\Invoke-NabuCommand.ps1 jobs retry --failed --yes` for background work that
failed ([install.md](install.md#background-work-that-failed-nfr-08)).

## 7. When it does not start

- **"Applying the database changes failed"**: the messages above it say why. Nothing was started; fix the cause (often
  SQL Server's disk space, or a backup restored over the database meanwhile) and run the script again.
- **"HTTP Error 500.30" or "500.19"** in the browser: the Application event log (source "IIS AspNetCore Module V2" and
  ".NET Runtime") says why. To see Nabu's own output, set `stdoutLogEnabled="true"` in `C:\Nabu\app\web.config`,
  give `IIS APPPOOL\Nabu` write access to `C:\Nabu\app\logs`, recycle the pool, and read the newest file there.
  Turn it off again afterwards; an upgrade does so anyway.
- **Cloudflare shows error 502**: `cloudflared` cannot reach IIS. Check that the public hostname's URL is
  `127.0.0.1:443` with type HTTPS, and that **Origin Server Name** is Nabu's name.
- **"Bad Request - Invalid Hostname" or a 404 from IIS**: the request reached IIS on an address other than
  `-BindingAddress`, or with another name. Point the proxy at that address, and keep the `Host` header.
- **Everyone shares one rate limit, or the audit log shows `127.0.0.1` for everyone**: `-ProxyMode` is not set. Run
  the script again with it.
- **"Cannot open database" or "Login failed for user IIS APPPOOL\Nabu"**: run the script again; it gives the login its
  permissions every time.
- **The script cannot reach SQL Server**: run it as a Windows account that is a SQL Server administrator, and check
  the instance name (`localhost\SQLEXPRESS` for a default Express install).
- **A workspace called "bin"**: IIS refuses to serve any address with a `bin` segment, so Nabu never gives a
  workspace that address (it becomes `bin-2`).
