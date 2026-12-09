# 52. Windows Server and IIS

- Status: Accepted; amended 2026-12-09: CI installs SQL Server 2025 Express (which includes Full-Text Search), as
  Microsoft's Express download now gives 2025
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
