# 69. Desktop installer (MSIX) and enterprise policy

- Status: Accepted
- Date: 2026-12-09
- Requirement: DSK-10, DSK-11, DSK-07, DSK-14
- Builds on: ADR 0047 (strict mode, the recording policy and the extension's managed configuration), ADR 0068 (desktop
  recorder architecture)

## Context

Organisations deploy Windows software with Intune, Configuration Manager or Group Policy, and configure it with Group
Policy's ADMX templates or Intune's equivalents. The recorder must install without administrator rights for a person
trying it, install silently for an organisation, update itself, and take its server, excluded apps and strict mode from
the organisation in a way people cannot undo.

## Decision

**MSIX, no MSI (DSK-10).** The app is published self-contained (`win-x64`, so no .NET install is needed) and packed as
an MSIX by `desktop/packaging/build-msix.ps1` with MakeAppx from the Windows SDK; no WiX. The package is a full-trust
desktop app (`runFullTrust`) for Windows 10 2004 (19041) and later, with a startup task that is off until the person
or an administrator turns it on. MSIX installs per user without administrator rights, can be provisioned for every user
by Intune or `Add-AppxProvisionedPackage`, uninstalls cleanly, and keeps the app's files read-only.

**Signing.** SignTool signs the package only when CI has a certificate (`WINDOWS_SIGNING_PFX_BASE64`,
`WINDOWS_SIGNING_PFX_PASSWORD`); the MSIX `Publisher` is the certificate's subject (`WINDOWS_SIGNING_PUBLISHER`). The
password reaches SignTool from an environment variable, and the certificate file is deleted at the end of the job.
Without the secrets the package is built unsigned, for testing with developer mode on. docs/ci-secrets.md describes a
cloud signing service as the alternative for public distribution.

**Updates.** When `DESKTOP_UPDATE_BASE_URL` (https) is set, the build also writes `Nabu.Recorder.appinstaller`.
Windows checks it at launch once a day and in the background, and installs a newer package without prompting.
Organisations that deploy with Intune can ignore it and push new packages themselves. *Amended by ADR 0082 (DSK-10):
the Release workflow attaches the signed package and the `.appinstaller` to each GitHub release; without
`DESKTOP_UPDATE_BASE_URL`, the file points at the latest release.*

**Policy (DSK-11).** The recorder reads `Software\Policies\Nabu\Recorder` under `HKEY_LOCAL_MACHINE` (the computer) and
`HKEY_CURRENT_USER` (the person). Standard users cannot write to either. The values:

| Value | Type | Meaning |
|---|---|---|
| `ServerUrl` | REG_SZ | The Nabu server (https). Locked unless `LockServerUrl` is 0. |
| `LockServerUrl` | REG_DWORD | 0: `ServerUrl` is only the starting value; the person may choose another. |
| `ExcludedApps` | key of REG_SZ values, or REG_MULTI_SZ | Process names never recorded; `*` at the end for a prefix. |
| `StrictMode` | REG_DWORD | 1: every recording in strict mode, and the person cannot turn it off. |
| `CaptureMode` | REG_SZ | `Window`, `Monitor` or `Region`. |
| `StartStopHotkey`, `PauseHotkey`, `ScreenshotHotkey` | REG_SZ | Such as `Ctrl+Shift+F9`; Ctrl, Alt or Win required. |

The computer's policy wins over the person's policy, which wins over the person's own settings
(`%LOCALAPPDATA%\Nabu\Recorder\settings.json`), which win over the defaults. A value a policy sets is locked in the
settings window. As for the extension's managed configuration (ADR 0047), lists only add (nobody removes a default
excluded app or the organisation's) and strict mode only turns on. A value that is not valid (a server address that is
not https, a hotkey without a modifier) is ignored, so the next place decides.

**Templates.** `desktop/policy/Nabu.Recorder.admx` with `en-US/Nabu.Recorder.adml` puts these under
Nabu > Desktop recorder in both Computer and User Configuration. The same template is imported into Intune
(Devices > Configuration > Imported Administrative templates); a test checks that the template writes exactly the
values the recorder reads. docs/desktop-recorder.md has the steps for Group Policy and Intune. *Amended 2026-12-10
(ADR 0085): `desktop/packaging/Install-NabuRecorder.ps1`, attached to each release, installs the package silently
(provisioned for every person, or for the current one) and writes `ServerUrl`, `LockServerUrl` and `StrictMode` under
`HKEY_LOCAL_MACHINE`, from parameters or MSI-style properties (`SERVERURL=`), so a deployment tool set up for an MSI
gets the same switches. It supports `-WhatIf` and can be signed.*

**The workspace's policy still applies.** What the organisation sets on the computer adds to, and never relaxes, the
recording policy of the workspace on the server (ADR 0047): strict mode from either applies.

## Consequences

- People can install and try the recorder without an administrator; organisations deploy and lock it with the tools
  they already use.
- An unsigned build cannot be installed normally; releasing needs a certificate or a signing service.
- The registry key is the contract for administrators: renaming a value is a breaking change.

## Alternatives considered

- **MSI with WiX.** Familiar to administrators, but needs elevation, has no built-in updates, and adds a toolchain;
  Intune and Configuration Manager deploy MSIX as easily.
- **ClickOnce.** No per-machine provisioning, and its updates need its own server layout.
- **A configuration file next to the app.** MSIX files are read-only and per-user, and a file is easy for the person to
  change; the policy key is the place Windows administrators expect.
