# 52. Windows Server and IIS

- Status: Superseded by ADR 0088 (the Windows Server scripts were removed). Previously: Accepted; amended 2026-12-09 (IIS answers only on 127.0.0.1 or an internal address; `--migrate-only`; CI
  installs SQL Server 2025 Express, which includes Full-Text Search, as Microsoft's Express download now gives 2025),
  and again the same day (settings in `appsettings.Production.json`, secrets only in the pool; Playwright's Chromium)
- Date: 2026-12-07
- Requirement: DEP-02
- Builds on: ADR 0023 (the app's own login and the audit database), ADR 0039 (Entra certificates), ADR 0050 (stores),
  ADR 0051 (backups); maintainer decision Q8 (no WiX: no MSI installer)

## Context

DEP-02 asks for a single-command install on Windows Server with IIS, for organisations that run Windows and SQL
Server but not Docker. The constraints:

- Q8 rules out an MSI built with WiX (a fee applies in some cases); MSIX suits the desktop recorder, not a server.
- Secrets come only from environment variables, Docker secrets or user-secrets, never from committed files.
- The app must never hold a connection that could change the audit log (ADR 0023).
- Every install must upgrade without data loss, and an air-gapped server must be able to install (DEP-12).

## Decision

- **One PowerShell script, `deploy/windows/Install-Nabu.ps1`, for install and upgrade.** It needs Windows PowerShell
  5.1 (on every Windows Server) and nothing else. Run again with a newer package it is the upgrade: it stops the
  application pool, replaces the application folder, provisions again and starts the site. Data lives in a separate
  folder that it never replaces.
- **No downloads.** The release gives a framework-dependent `win-x64` package (`nabu-<version>-win-x64.zip`); the
  ASP.NET Core Hosting Bundle is a file the operator gives (`-HostingBundlePath`) or has installed. The script checks
  SQL Server 2019+ with Full-Text Search and IIS features, and installs only Windows features.
- **No database password at all.** The site's application pool runs as its own virtual account,
  `IIS APPPOOL\<site>`. `db provision` (the same code as Docker's `provision` service) runs as the operator with
  Windows authentication, creates both databases, and gives that Windows login the same rights the Docker install gives
  `nabu_app`: owner of Nabu's database, only INSERT and SELECT on the audit database. For SQL Server on another
  computer, `-SqlLogin` names the computer account or a gMSA.
- **Settings are the application pool's environment variables**, set through `Microsoft.Web.Administration`, stored in
  `applicationHost.config` (administrators only). An upgrade replaces `web.config` and keeps them; the variables the
  operator adds survive. The storage encryption key is made once and kept there. Microsoft sign-in uses a certificate
  in the machine store (ADR 0039), whose private key the script lets the pool read: no client secret.
- **IIS settings in the project's `web.config`**: in-process hosting, WebDAV removed (it would take the API's PUT,
  PATCH and DELETE), request filtering wide enough for Nabu's own upload limits, no `Server` or `X-Powered-By`
  headers. The pool is AlwaysRunning with no idle timeout, as background jobs run in the site, and created stopped
  until its databases exist.
- **The one-time setup code** (ADR 0003) is logged as a warning, which IIS sends to the Application event log; the
  script reads it back and prints it on a new install.
- **`Invoke-NabuCommand.ps1`** runs the operator commands (backup, restore, workspace export and import, user erase,
  storage migrate) with the pool's settings, as the operator for SQL Server; a restore stops and starts the site.
- **IIS never serves a path with a `bin` segment** (request filtering's hidden segments), so `bin` joins the words a
  workspace address never uses.
- **Tested for real in CI**: a Windows Server 2022 runner installs SQL Server 2022 Express with Full-Text Search and
  the Hosting Bundle, runs the script in Windows PowerShell, creates the first account through `/Setup` with the code
  from the event log, backs up and exports a workspace, and runs the script again as an upgrade. The script also
  passes PSScriptAnalyzer. The workflow runs when the script, `web.config`, the provisioner or the packages change,
  and for every release tag.

## Consequences

- A Windows install has the same security properties as the Docker one, with fewer secrets: none at all with
  Windows authentication and a certificate for Entra ID.
- The Windows package carries only the Windows Playwright driver; PDF export uses Microsoft Edge (or another Chromium)
  installed on the server, as nothing is downloaded.
- Logs go to the Windows event log (warnings and errors) rather than a console; ANCM's stdout log can be turned on for
  diagnosis, and OpenTelemetry (ADR 0053) works the same as in Docker.

## Alternatives considered

- **An MSI or a WiX bundle.** Ruled out by Q8, and an MSI is poor at the parts that matter here (SQL Server logins,
  IIS bindings with SNI certificates, upgrades that keep settings).
- **Kestrel as a Windows service behind IIS (out-of-process or ARR).** Two moving parts instead of one, and IIS
  already gives TLS, the certificate store, recycling and the event log.
- **Settings in `appsettings.Production.json`.** A file in the application folder that an upgrade would have to merge,
  and a place where secrets would sit next to the code.
- **SQL Server authentication with a generated password**, as in Docker. Works, but a Windows install can have no
  password at all, which is strictly better.

## Amendment (2026-12-09): how people reach Nabu, `--migrate-only`, and what stays as decided

The brief's DEP-02 asks for a script that "writes `appsettings.Production.json`, runs `--migrate-only` and installs
Playwright's Chromium", and for IIS to bind "only to localhost or an internal address", with people coming in through
`cloudflared` as a Windows service or a reverse proxy, the same rule as Docker.

- **IIS answers Nabu only on `-BindingAddress`**, `127.0.0.1` by default (an IPv4 address, or `*`). The HTTPS binding
  is `<address>:<port>:<name>`, with SNI as before. An upgrade keeps the address the site has unless the parameter is
  given, so installs made before this answered on `*` keep working and get a warning; nobody is cut off by an upgrade.
- **`-ProxyMode Cloudflare|Nginx|None` and `-ProxyNetworks`** write `Proxy__Mode`, `Proxy__AutoDetectNetworks=false`
  and `Proxy__KnownNetworks__<n>` (this computer, `127.0.0.1/32` and `::1/128`, by default). Without them every visitor
  would have the proxy's address, and share its rate limits. `AutoDetectNetworks` is turned off because on a Windows
  server it would trust every network the server is on, where in Docker it is only the container's networks. The
  settings are written only when `-ProxyMode` is given, so an upgrade keeps them.
- **`--migrate-only` runs after `db provision`**, as the operator, with the pool's own environment variables, before
  the site starts. A long upgrade shows its progress and any error in the script's window, and the site's first start
  is not held up (or timed out by the ASP.NET Core Module) by it. The site still applies anything left at start
  (`Database:AutoMigrate`), so nothing changes for installs that skip the script.
- **The readiness check asks Nabu by its name on the binding's address** (`curl.exe --resolve`, Windows Server 2019 and
  later), so it works before Cloudflare or the proxy is set up, and with a certificate only they trust, such as a
  Cloudflare origin certificate. It checks that Nabu answers, not who signed its certificate. Without `curl.exe` it
  falls back to the name, as before.
- **Settings stay in the application pool's environment variables**, as decided above: the script does not write
  `appsettings.Production.json`, which an upgrade would have to merge and which would put secrets next to the code.
- **The script does not install Playwright's Chromium.** It would be a download at install time, which this ADR and
  DEP-12 rule out; Microsoft Edge (or `-ChromiumPath`) prints PDFs, as before.
- `docs/install-windows.md` describes both ways in: `cloudflared` as a Windows service (`cloudflared.exe service
  install <token>`, the public hostname at `https://127.0.0.1:443` with the Origin Server Name set to Nabu's name),
  and a reverse proxy on another computer, with Windows Firewall letting only the proxy in.
- The Windows workflow installs with `-ProxyMode Cloudflare`, and after the upgrade checks that the binding is still
  `127.0.0.1:443:nabu.test`, that the proxy settings were kept, and that Nabu does not answer on the runner's other
  address.

## Amendment (2026-12-09, later): settings in `appsettings.Production.json`, and Playwright's Chromium

The v1.0 gap review asked again for what DEP-02 says: the script writes `appsettings.Production.json` and installs
Playwright's Chromium. This replaces the last two points of the amendment above and the "Settings are the application
pool's environment variables" point of the decision.

- **Settings that are not secret go to `appsettings.Production.json`** in the application folder: the connection
  strings (which have no password, as the site signs in with its Windows identity), `PublicBaseUrl`, the folders, the
  proxy, email and Microsoft sign-in settings, the OCR program and the PDF browser. The file is not in the package: the
  copy leaves it alone (`robocopy /MIR /XF`), and the script reads it before the copy and writes it again with what it
  held and what the parameters change, so there is nothing to merge with the package's files, and settings the
  operator adds to it are kept. It is plain JSON: the script stops, before changing anything, if it cannot read it.
- **Secrets stay the application pool's environment variables only**, in `applicationHost.config`, which only
  administrators can read: the SMTP password, the storage encryption key, a connection string with a password, and any
  setting named like a secret (the rule `eng/check-config-secrets.py` applies to committed files). So no secret sits
  next to the code. A secret found in the file is moved to the pool, with a warning. What .NET and Playwright read from
  the environment themselves (`ASPNETCORE_*`, `DOTNET_*`, `PLAYWRIGHT_*`, `OTEL_*`) stays there too. Environment
  variables override the file, so a variable the operator adds to the pool still wins.
- **An upgrade from an earlier install** moves the settings this script manages from the pool to the file, and leaves
  the variables the operator added to the pool where they are. `Invoke-NabuCommand.ps1` reads the connection string
  from either.
- **Playwright's Chromium is installed for PDF export when the server has no Microsoft Edge and no `-ChromiumPath` is
  given**, or with `-InstallChromium`: the headless shell (`install --only-shell chromium`), by the Playwright driver in
  the package, into `-BrowsersPath` (`C:\Nabu\playwright`, beside the application folder, so an upgrade keeps it), with
  `PLAYWRIGHT_BROWSERS_PATH` set for the pool and read access for its identity. An install that has it keeps it, and an
  upgrade brings it to the build the new driver needs.
- **This is the script's one download**, from Playwright's servers. When it fails, as on a server without internet
  access (DEP-12), the script warns and carries on: PDFs are printed by Edge or `-ChromiumPath` when there is one, and
  otherwise PDF export says it is not available while every other export works. So an air-gapped server still installs
  with the files the operator gives, as before.
- The Windows workflow checks, after the upgrade, that the settings are in the file and not the pool, that the
  encryption key is in the pool and not the file, and that the upgrade, run with `-InstallChromium`, installed
  Playwright's Chromium and set `PLAYWRIGHT_BROWSERS_PATH`.
