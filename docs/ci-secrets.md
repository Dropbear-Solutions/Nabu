# Repository secrets for CI

Most of Nabu builds and tests with nothing but the repository: the server, the browser extension, the Docker image and
every test run on GitHub's own runners with no secrets. A few later jobs need accounts or certificates that only the
maintainer has. This page lists them, says where to get each value, and what happens while it is missing.

Every job that needs a secret checks for it first and **skips itself** (with a notice in the job summary) when it is
not set. Forks never receive the repository's secrets, so pull requests from forks build and test everything else.

## How to add a secret

1. On GitHub, open the repository, then **Settings** > **Secrets and variables** > **Actions**.
2. **Secrets** tab > **New repository secret** for anything confidential. **Variables** tab > **New repository
   variable** for values that are not secret (marked "variable" below).
3. Paste the value exactly, with no quotes or trailing newline.

Never put these values in a file in the repository: `eng/check-config-secrets.py` fails the build if a secret value
appears in a configuration file (`appsettings*.json`, `.env` files, Docker Compose files and PowerShell scripts), and a
value committed once stays in the history.

## Windows desktop recorder (DSK-14, milestone M22)

The recorder (`desktop/Nabu.Recorder.sln`) uses DevExpress v26.1 WPF, a commercial product. Building it needs the
maintainer's DevExpress licence; running the finished app does not (end users need nothing).

| Name | Kind | Where to get it |
|---|---|---|
| `DEVEXPRESS_NUGET_FEED` | Secret, optional | Your personal DevExpress NuGet feed URL, only if you want the packages from it: DevExpress v26.1 is also on nuget.org, which the build uses otherwise. Sign in at [nuget.devexpress.com](https://nuget.devexpress.com) and copy the feed URL it shows for your account. The URL contains your feed key: treat it like a password. |
| `DEVEXPRESS_LICENSE` | Secret | Your DevExpress licence key. Recent DevExpress versions need a licence key at build time; it is in your DevExpress account (the Download Manager or "Licence keys" page). Check DevExpress's current documentation for the exact steps for v26.1. |

The workflow (`.github/workflows/desktop.yml`) runs on `windows-latest`, adds the feed (when set) to the runner's copy
of `desktop/nuget.config` for that run only, and writes the licence key where DevExpress's build looks for it, in the
runner's `%AppData%\DevExpress\DevExpress_License.txt`. Neither is written to the repository or to the build output.
Without `DEVEXPRESS_LICENSE`, the desktop workflow builds and tests only the parts of the recorder that do not use
DevExpress, and says so in the log.

## Signing the desktop recorder (DSK-10, milestone M22)

Windows only installs an MSIX package whose signature it trusts, and the certificate's subject must match the
package's `Publisher`. There are two ways to sign. **Choose one and tell the developer which.**

### Option A: a certificate file (PFX)

Suits an organisation that deploys the recorder only to its own computers, with a code-signing certificate from its
own certificate authority (which those computers already trust, for example through Group Policy or Intune).

| Name | Kind | Value |
|---|---|---|
| `WINDOWS_SIGNING_PFX_BASE64` | Secret | The PFX file, base64-encoded. PowerShell: `[Convert]::ToBase64String([IO.File]::ReadAllBytes("nabu-signing.pfx"))`. Linux or macOS: `base64 -w0 nabu-signing.pfx` (macOS: `base64 -i nabu-signing.pfx`). |
| `WINDOWS_SIGNING_PFX_PASSWORD` | Secret | The PFX password. |
| `WINDOWS_SIGNING_PUBLISHER` | Variable | The certificate's subject exactly as Windows shows it, for example `CN=Contoso Ltd, O=Contoso Ltd, L=Sydney, S=NSW, C=AU`. It becomes the MSIX `Publisher`. |

Certificates from public certificate authorities cannot be used this way any more: since June 2023 their private
keys must stay in hardware and cannot be exported to a PFX file. For public distribution, use option B.

### Option B: a cloud signing service

Suits public distribution. Microsoft's Azure signing service (sold as Trusted Signing, or Artifact Signing in newer
material) and the cloud key services of public certificate authorities let a CI job sign without the key ever leaving
the provider. Each has its own sign-up, identity checks and monthly fee. This sends the package's hash to the
provider, so it is only added once you choose a provider; the developer then lists the exact secrets it needs here.

### Automatic updates

The MSIX updates itself from an `.appinstaller` file at a fixed HTTPS address. When the DevExpress licence and the
signing secrets above are set, the release workflow attaches the signed `.msix` and `Nabu.Recorder.appinstaller` to
each GitHub release (DSK-10, ADR 0082). Without them the release has no desktop package, and the workflow says so.

| Name | Kind | Value |
|---|---|---|
| `DESKTOP_UPDATE_BASE_URL` | Variable, optional | Leave it empty to use the GitHub release: Windows then checks `https://github.com/<owner>/<repo>/releases/latest/download/Nabu.Recorder.appinstaller`, and each version's package stays at its own release. Set it to an HTTPS folder (your own web server, or a file share served over HTTPS) to check there instead; after each release, copy the two files from the release into that folder. Organisations that deploy with Intune can ignore the `.appinstaller` and let Intune handle updates. |

## Browser extension stores (OSS-08, milestone M23)

CI builds a store-ready package for each store in every release. Submitting them is a manual step for now (see the
release checklist); each store needs a developer account in the maintainer's name:

| Store | Account | Cost |
|---|---|---|
| Chrome Web Store | [Chrome Web Store developer dashboard](https://chrome.google.com/webstore/devconsole) | A one-time registration fee |
| Microsoft Edge Add-ons | [Microsoft Partner Center](https://partner.microsoft.com/dashboard/microsoftedge) | Free |
| Firefox Add-ons | [addons.mozilla.org Developer Hub](https://addons.mozilla.org/developers/) | Free |

Firefox only runs extensions that Mozilla has signed, even when an organisation installs its own copy. To let CI sign
a copy for self-distribution (not listed in the store):

| Name | Kind | Where to get it |
|---|---|---|
| `AMO_JWT_ISSUER` | Secret | addons.mozilla.org > Developer Hub > **Manage API Keys**: the "JWT issuer". |
| `AMO_JWT_SECRET` | Secret | The same page: the "JWT secret". |

Uploading to the Chrome and Edge stores from CI is possible with each store's publishing API. It is not set up; if you
want it, ask, and the extra secrets will be listed here.

## What each secret unlocks

| Secret or variable | Job | Without it |
|---|---|---|
| `DEVEXPRESS_NUGET_FEED`, `DEVEXPRESS_LICENSE` | Desktop recorder build and UI Automation tests | Only the recorder's core library (no DevExpress) is built and tested |
| `WINDOWS_SIGNING_*` (or the option B secrets), with `DEVEXPRESS_LICENSE` | Signed MSIX and `.appinstaller` in the GitHub release | No desktop package in the release; the "Desktop recorder" workflow still builds an unsigned MSIX as an artifact, which Windows installs only in developer mode |
| `DESKTOP_UPDATE_BASE_URL` | Where the release's `.appinstaller` tells Windows to look for updates | The latest GitHub release |
| `AMO_JWT_ISSUER`, `AMO_JWT_SECRET` | Signed Firefox package for self-distribution | An unsigned Firefox package, which only Firefox Developer Edition and Nightly install |
