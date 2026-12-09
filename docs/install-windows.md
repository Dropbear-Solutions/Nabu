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
6. it creates the IIS site with your HTTPS certificate, with Nabu's settings as the application pool's environment
   variables;
7. it starts the site and waits until Nabu answers.

Nothing is downloaded while it runs, so it works on a server without internet access.

## 1. What you need

| | |
|---|---|
| Server | Windows Server 2019, 2022 or 2025 (Desktop Experience or Server Core), 2 CPU cores, 4 GB RAM, 20 GB disk plus room for screenshots |
| SQL Server | SQL Server 2019 or later with **Full-Text Search**, on this server or another one. The free Express edition is enough: SQL Server 2025 Express includes Full-Text Search; for 2022 or earlier download "Express with Advanced Services". Either way, choose the "Full-Text and Semantic Extractions for Search" feature. You need to be a SQL Server administrator (sysadmin) to install Nabu. |
| .NET | The ASP.NET Core 10 Hosting Bundle (`dotnet-hosting-10.x.x-win.exe`) from <https://dotnet.microsoft.com/download/dotnet/10.0>, installed or downloaded for the script to install |
| Address | A domain name for Nabu, for example `nabu.example.com`, that leads to this server |
| Certificate | A TLS certificate for that name, with its private key, in the computer's Personal store (`Cert:\LocalMachine\My`). Note its thumbprint. |
| Nabu | `nabu-<version>-win-x64.zip`, `Install-Nabu.ps1` and `Invoke-NabuCommand.ps1` from the [release](https://github.com/benringrose/Nabu/releases) |

Optional:

- **OCR.** To find sensitive text in screenshots (PRV-10), install Tesseract (for example the UB Mannheim build) in
  `C:\Program Files\Tesseract-OCR`, or give its path with `-TesseractPath`.
- **PDF export.** Nabu prints PDFs with a Chromium browser. The script uses Microsoft Edge when it is installed, or a
  browser you give with `-ChromiumPath`. Without one, PDF export says it is not available; Markdown and the guide file
  still work.

## 2. Install

Copy the release files to the server, then open **Windows PowerShell as Administrator** (not PowerShell 7) in their
folder:

```powershell
Unblock-File .\Install-Nabu.ps1
```

```powershell
.\Install-Nabu.ps1 -PackagePath .\nabu-0.5.0-win-x64.zip -HostName nabu.example.com -CertificateThumbprint 3F2A9C... -SqlServer 'localhost\SQLEXPRESS' -HostingBundlePath .\dotnet-hosting-10.0.0-win.exe -EncryptFiles
```

| Parameter | Default | |
|---|---|---|
| `-PackagePath` | (required) | The release zip. |
| `-HostName` | (required) | The name people type, without `https://`. |
| `-CertificateThumbprint` | (required) | The site's certificate in `Cert:\LocalMachine\My`. |
| `-Port` | `443` | The HTTPS port. |
| `-SiteName` | `Nabu` | The IIS site and application pool. The site signs in to SQL Server as `IIS APPPOOL\<SiteName>`. |
| `-AppPath` | `C:\Nabu\app` | The application. Replaced on every upgrade: keep nothing of yours in it. |
| `-DataPath` | `C:\Nabu\data` | Screenshots (`blobs`) and backups. Never touched by an upgrade. |
| `-SqlServer` | `localhost` | The SQL Server instance, such as `localhost\SQLEXPRESS` or `sql01.example.com,1433`. |
| `-Database`, `-AuditDatabase` | `Nabu`, `NabuAudit` | The two databases. |
| `-SqlLogin` | `IIS APPPOOL\<SiteName>` | The Windows login the site uses. For SQL Server on another computer, use this computer's account (`DOMAIN\SERVER$`) or a group managed service account that runs the application pool. |
| `-TrustServerCertificate` | `$true` | Trust SQL Server's certificate without checking it, right for SQL Server on this computer. Pass `$false` when it has a certificate this server trusts. |
| `-HostingBundlePath` | | The Hosting Bundle installer, used only if it is not installed yet. |
| `-EncryptFiles` | off | Encrypt stored files at rest (SEC-10) with a key made on the first install. |
| `-EntraTenantId`, `-EntraClientId`, `-EntraCertificateThumbprint` | | "Sign in with Microsoft" with a certificate instead of a client secret (SEC-19); see [microsoft-setup.md](microsoft-setup.md). The certificate goes in `Cert:\LocalMachine\My`; the script gives the site read access to its private key. |
| `-TesseractPath`, `-ChromiumPath` | found when installed | OCR and PDF export, above. |
| `-ReadyTimeoutSeconds` | `300` | How long to wait for Nabu to answer after it starts. |

At the end the script prints Nabu's address and, on a new install, the one-time setup code. Open
`https://nabu.example.com/Setup` and enter the code to create the first account, which owns the first workspace. The
code is also in the Application event log (Event Viewer), and a new one is made each time Nabu starts until the first
account exists.

## 3. Settings

Nabu's settings are environment variables of its application pool, as in the Docker install's `.env` file: IIS
Manager, **Application Pools**, **Nabu**, **Advanced Settings**, **Environment Variables**. The script sets the
connection strings, `PublicBaseUrl`, the storage folder and the encryption key; add the others there (email, for
example `Email__Provider` and `Email__Smtp__Host`, see [install.md](install.md#3-fill-in-env)), then recycle the
application pool. Running the script again keeps what you added.

The application pool's settings are stored in `C:\Windows\System32\inetsrv\config\applicationHost.config`, which only
administrators can read. Never put a secret in `web.config` or `appsettings.json` in the application folder: an
upgrade replaces them, and they are not where Nabu's secrets belong (the CI check refuses committed ones).

If you turned on `-EncryptFiles`, **keep a copy of `Storage__Encryption__Key`** somewhere safe, apart from your
backups: nothing can open the files without it.

## 4. Upgrade

Download the new release and run the same command with the new zip. The script stops the site, replaces the
application, updates the databases' permissions, starts the site again (which applies the database changes), and
waits until Nabu answers. Your data and the settings you added are kept. Read [upgrading.md](upgrading.md) first, and
back up.

## 5. Back up, and Nabu's other commands

`Invoke-NabuCommand.ps1`, next to the install script, runs Nabu's operator commands with the site's own settings. Run
it in Windows PowerShell as Administrator, as a SQL Server administrator:

```powershell
.\Invoke-NabuCommand.ps1 backup
```

The backup (both databases and every stored file, [backup.md](backup.md)) goes in `C:\Nabu\data\backups`; the install
script gave SQL Server's service account access to that folder, as SQL Server writes its part itself. Schedule the
command with Task Scheduler, and copy the folder off the server. To restore, which stops the site and starts it again:

```powershell
.\Invoke-NabuCommand.ps1 restore nabu-20261207-120000 --yes
```

The other commands work the same way, for example `.\Invoke-NabuCommand.ps1 workspace export acme
C:\Nabu\data\backups\acme.nabu-workspace.zip` ([workspace-export.md](workspace-export.md)) or
`.\Invoke-NabuCommand.ps1 user reset-2fa someone@example.com` ([sign-in.md](sign-in.md)).

## 6. When it does not start

- **"HTTP Error 500.30" or "500.19"** in the browser: the Application event log (source "IIS AspNetCore Module V2" and
  ".NET Runtime") says why. To see Nabu's own output, set `stdoutLogEnabled="true"` in `C:\Nabu\app\web.config`,
  give `IIS APPPOOL\Nabu` write access to `C:\Nabu\app\logs`, recycle the pool, and read the newest file there.
  Turn it off again afterwards; an upgrade does so anyway.
- **"Cannot open database" or "Login failed for user IIS APPPOOL\Nabu"**: run the script again; it gives the login its
  permissions every time.
- **The script cannot reach SQL Server**: run it as a Windows account that is a SQL Server administrator, and check
  the instance name (`localhost\SQLEXPRESS` for a default Express install).
- **A workspace called "bin"**: IIS refuses to serve any address with a `bin` segment, so Nabu never gives a
  workspace that address (it becomes `bin-2`).
