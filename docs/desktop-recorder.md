# The Windows desktop recorder

The Nabu recorder for Windows records how you use a desktop app (clicks, the values you enter, shortcuts, switching
between windows) with a screenshot of each step, and sends it to your Nabu server, which turns it into a guide you
finish in the web editor. It works like the [browser extension](extension.md), for programs outside the browser.

- [For people who record](#for-people-who-record)
- [For administrators](#for-administrators)
- [For developers](#for-developers)

Design: [ADR 0068](adr/0068-desktop-recorder-architecture.md) (how it records),
[ADR 0069](adr/0069-desktop-installer-msix-and-enterprise-policy.md) (installer and policy) and
[ADR 0082](adr/0082-desktop-region-capture-update-feed-and-unlocked-managed-server.md) (region capture and the update
feed).

## For people who record

### Install and sign in

1. Install the recorder from the link or package your organisation gives you (`Nabu.Recorder.appinstaller` or
   `Nabu.Recorder_….msix`). It needs Windows 10 version 2004 or later, or Windows 11, and no administrator rights.
2. Start **Nabu recorder**. Its icon appears in the notification area, next to the clock.
3. The recorder starts with the server `https://nabu.here`. If yours is another and your organisation has not set it,
   open **Settings** and enter your Nabu address, such as `https://nabu.example.com`.
4. Select **Sign in**. Your browser opens Nabu's sign-in page; sign in as usual (Microsoft sign-in and two-factor
   codes work). The browser then says you can close the tab.

The recorder speaks the language Windows is set to, where it has a translation, and English otherwise.

The recorder stays signed in until you select **Sign out**, or you end its session on your Nabu account's
**Sessions** page. **Sign out** ends the session on the server too; if Nabu cannot be reached then, the recorder says
so, and the session ends on its own (by default after 14 days unused) or on the **Sessions** page.

### Record

| Action | Hotkey (default) | Or |
|---|---|---|
| Start or stop recording | Ctrl+Shift+F9 | The tray menu or the recorder window |
| Pause or resume | Ctrl+Shift+F10 | The tray menu |
| Add a screenshot step without clicking | Ctrl+Shift+F11 | The tray menu |

While a recording runs, a small "Nabu is recording" sign stays at the top of the screen. It, and every window of the
recorder (its tray menu and lists too), is never in a screenshot, and a click on the recorder's tray icon is not a
step. Each step appears in the recorder window with its screenshot; **Delete** removes
a step before it is uploaded. When you stop, the recording is uploaded, and the guide opens in Nabu's editor when it is
ready (turn this off in Settings). The guide remembers the app it was recorded in: the library's **Desktop app**
filter (`app=` in its address and in `GET /api/v1/guides`) finds the guides recorded in one app.

What a screenshot shows is set in Settings (**Capture**): the window you clicked in (the default), the whole monitor, or
a region.

**Region.** When you start a recording in region mode, the screen dims and you drag a rectangle over the part you want
to record. Release the mouse to take it. **Enter** keeps the region shown (the one you chose last time, while it still
fits on one monitor). **Esc** cancels, and the recording does not start. The region stays the same for the whole
recording, on the monitor you drew it on. Each screenshot shows only the region, and the screenshot hotkey always takes
it. A click outside the region is still a step, named for the control you clicked, but it has no screenshot. The dimmed
screen is never in a screenshot.

### What is recorded, and what is not

- **Clicks** with the control you clicked: its name, its kind (button, text box, …) and where it is.
- **Values you enter** in a text box or choose in a list, read once when you leave the field: with a click, Tab,
  Shift+Tab or Enter, or when the focus moves on by itself. A field you reach with the keyboard counts as one you
  clicked. The recorder never records keys as you type them.
- **Passwords are never recorded.** A password box is never read: when you leave one, the step says only "Enter
  password in *field*", as the browser extension's does. If you only passed through it, delete that step in the
  recorder window.
- **Shortcuts** with Ctrl, Alt or Windows (such as Ctrl+S), and Enter, Escape and Tab outside text fields. Ctrl+C,
  Ctrl+V and other editing keys in text fields are not steps.
- **Switching to another window.**
- **Apps never recorded.** Password managers (KeePass, KeePassXC, 1Password, Bitwarden, LastPass, Dashlane, Keeper,
  Enpass, RoboForm) and the Windows credential prompt are always excluded, as are apps your organisation adds; add
  your own in Settings. While one of them is in front, nothing is captured or read: the guide only says "Used
  *app*". When a screenshot shows the whole monitor or a region, any window of these apps in it is blacked out, and
  its text is not read.
- **Redaction.** Your workspace's rules apply on your computer before anything is saved: windows and controls they name
  are blurred. In **strict mode** (set by you, your workspace or your organisation) everything that looks like an
  email address, phone number, card number, IBAN or key is blurred too, and a screenshot whose contents the recorder
  could not read completely is blurred whole.

### Without a network

You can record offline. Recordings wait on your computer in `%LOCALAPPDATA%\Nabu\Recorder` and are uploaded when Nabu
can be reached: the recorder tries again after 30 seconds, then less and less often, up to once an hour, and at once
when the network comes back. Nothing is lost if you close the recorder or restart Windows; exiting the recorder while
recording stops the recording and keeps it.

### Programs running as administrator

Windows does not let a program without administrator rights watch one that has them. In a program you started with
**Run as administrator**, the recorder sees your clicks only partly, cannot name the controls, and in strict mode blurs
its screenshots whole. Record such programs without administrator rights where you can. Running the recorder itself as
administrator is not supported.

## For administrators

### Turn it on in Nabu

Nothing to turn on: from v1.0 every Nabu server takes desktop recordings (the `Features:DesktopUpload` setting of the
pre-releases is gone). A server older than v1.0 answers that it does not, and the recorder says so. Recordings land in the person's default workspace, with the workspace's
recording policy and redaction rules (control-name rules are made for the desktop recorder; see
[redaction.md](redaction.md)).

### Deploy

Each GitHub release of Nabu has the recorder as a signed MSIX package, `Nabu.Recorder_1.0.0.0_x64.msix`, an App
Installer file, `Nabu.Recorder.appinstaller`, and the install script `Install-NabuRecorder.ps1` (when the release was
built with a signing certificate; see [ci-secrets.md](ci-secrets.md)):

- **Silent install with the server set** (DSK-11): `Install-NabuRecorder.ps1`, run as an administrator, writes the
  policy values you give and installs the package for every person who signs in to the computer:

  ```powershell
  .\Install-NabuRecorder.ps1 -ServerUrl https://nabu.example.com -LockServerUrl 1 -StrictMode 1
  ```

  It takes the `.msix` beside it (or `-PackagePath`). `-Scope CurrentUser` installs for the person running it only
  (no administrator rights needed when no policy value is given). `-WhatIf` shows what it would do. Tools set up for an
  MSI can pass the values as properties instead: `SERVERURL=https://nabu.example.com LOCKSERVERURL=1 STRICTMODE=1`.
  A value you leave out is not changed. It stops with a clear message, and exit code 1, when a value is wrong, it is
  not run as an administrator, or Windows does not trust the package's certificate. The script has no dynamic code, so
  you can sign it (`Set-AuthenticodeSignature`) where the execution policy is `AllSigned`.
- **Intune**: as a **Windows app (Win32)**: put the script and the `.msix` in a folder, wrap it with the Microsoft
  Win32 Content Prep Tool, and use this install command (64-bit PowerShell, which installing for every person needs):

  ```
  %windir%\sysnative\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File Install-NabuRecorder.ps1 SERVERURL=https://nabu.example.com LOCKSERVERURL=1
  ```

  Install it for the system, and detect it with the MSIX's package family name. Or, without the script, add the
  `.msix` under Apps > Windows > Add > **Line-of-business app**, assign it to users or devices, and set the policy as
  below.
- **Configuration Manager**: a script deployment of `Install-NabuRecorder.ps1` with the `.msix` as content, or an
  application of type **Windows app package (.msix)** with the policy set by Group Policy.
- **Group Policy**: the script as a computer start-up script (it does nothing new when run again with the same
  package and values), or the ADMX template for the policy (below) with the package deployed another way.
- **By hand**: `Add-AppxPackage Nabu.Recorder_1.0.0.0_x64.msix`, or for every new user of a computer
  `Add-AppxProvisionedPackage -Online -PackagePath Nabu.Recorder_1.0.0.0_x64.msix -SkipLicense`.
- **App Installer, with automatic updates**: people download `Nabu.Recorder.appinstaller` and open it. Windows
  installs the recorder, then checks for a newer version once a day and when the recorder starts, and updates it in the
  background without asking.

The `.appinstaller` file points Windows at a fixed address. By default it is the latest GitHub release
(`https://github.com/<owner>/<repo>/releases/latest/download/Nabu.Recorder.appinstaller`), and each version's package
stays at its own release. Builds made with `DESKTOP_UPDATE_BASE_URL` point at that HTTPS folder instead: copy the two
files from each release there. A release without a desktop package (built without the signing certificate) stops
updates until the next release that has one. Organisations that deploy with Intune can ignore the file and push each
new package themselves.

The package must be signed with a certificate the computers trust (docs/ci-secrets.md). The recorder talks only to
your Nabu server (and the sign-in page opens in the person's browser); no other host is contacted. Only a recorder
installed from the `.appinstaller` file is checked for updates, by Windows itself, at the address in that file.

### Policy

Policies live under `Software\Policies\Nabu\Recorder`, in `HKEY_LOCAL_MACHINE` for the computer and
`HKEY_CURRENT_USER` for the person. The computer's policy wins. A value set by policy is locked in the recorder's
settings. Lists only add, and strict mode only turns on.

| Value | Type | Example | Effect |
|---|---|---|---|
| `ServerUrl` | REG_SZ | `https://nabu.example.com` | The server. Must be https. Without it (and without a choice of the person's), `https://nabu.here`. |
| `LockServerUrl` | REG_DWORD | `0` | 0 lets people change the server (the policy's is only the starting value). Not set or 1: locked. |
| `ExcludedApps` | subkey with one REG_SZ value per app (any value names), or REG_MULTI_SZ | `Payroll`, `Contoso*` | Process names never recorded, with or without `.exe`; `*` at the end matches the start of a name. Up to 200. |
| `StrictMode` | REG_DWORD | `1` | Every recording in strict mode. |
| `CaptureMode` | REG_SZ | `Window`, `Monitor` or `Region` | What each screenshot shows. With `Region`, people draw the region each time they start; the region itself is not a policy. |
| `StartStopHotkey`, `PauseHotkey`, `ScreenshotHotkey` | REG_SZ | `Ctrl+Alt+R` | Ctrl, Alt or Win with a letter, digit, F1–F24 or a named key. |

**Group Policy.** Copy `desktop/policy/Nabu.Recorder.admx` to `\\<domain>\SYSVOL\<domain>\Policies\PolicyDefinitions`
(or `C:\Windows\PolicyDefinitions`) and `en-US/Nabu.Recorder.adml` to the `en-US` folder beside it. The policies
appear under **Administrative Templates > Nabu > Desktop recorder**, in Computer and User Configuration.

**Intune.** Devices > Configuration > **Import ADMX**: upload `Nabu.Recorder.admx` and `Nabu.Recorder.adml`, then
create a profile from **Imported Administrative templates** and set the policies. Alternatively, the install script
(above) writes `ServerUrl`, `LockServerUrl` and `StrictMode` as it installs; a PowerShell script of your own can write
the other values.

A policy change applies the next time the recorder starts.

### What is kept on the computer

Under `%LOCALAPPDATA%\Nabu\Recorder` (inside the package's private folder when installed from MSIX): `recordings`
(the queue: step JSON and redacted PNG screenshots, removed once the guide is made), `policies` (the last recording
policy read per server), `tokens` (the refresh token, encrypted with DPAPI for the Windows account),
`settings.json` (the person's own settings) and `last-region.txt` (the last region drawn, in screen pixels, offered
again next time). Uninstalling the package removes them. Signing out deletes the token; the queue and the policies
stay, so recordings made offline still upload after the next sign-in. How the recorder meets OWASP ASVS level 2 is in
[the security record](security/asvs-l2.md#the-desktop-recorder).

## For developers

The recorder is its own solution, `desktop/Nabu.Recorder.sln` (OSS-13), separate from `Nabu.sln`:

```bash
dotnet build desktop/Nabu.Recorder.Oss.slnf -c Release        # everything but the DevExpress app; works on Linux too
dotnet test --project desktop/tests/Nabu.Recorder.Core.Tests -c Release            # the core, on any operating system
dotnet test --project desktop/tests/Nabu.Recorder.UiTests -c Release --filter Category=Desktop   # on a Windows desktop
```

It needs a released .NET 10 SDK, 10.0.100 or later and x64 on Windows: the repository's `global.json` refuses
previews. "The SDK 'Microsoft.NET.Sdk' specified could not be found" for every project means none was found: compare
`dotnet --list-sdks` with `global.json`, and check that `C:\Program Files\dotnet` comes before the 32-bit one in `PATH`.
In Visual Studio, use a version that supports .NET 10. The recorder's texts are the `Strings` class, generated from
`Nabu.Recorder.Core/Properties/Strings.resx` when the project builds (nothing generated is committed); the project
generates it for Visual Studio's design-time builds too, so IntelliSense and the XAML designer know it.

### Tests

The core tests cover the recorder's logic with a fake desktop, including the coordinate maths at every scale. The UI
tests (WP-18) use the real hooks, UI Automation and capture. They start the WPF test app (and Notepad), click and type
with synthetic input, and check:

- the steps of a recording of more than ten steps across the test app, Notepad and Windows' Settings app: their kind,
  their program and the name of each control, and that the password is never written. Settings is a packaged app,
  shown in a frame that belongs to `ApplicationFrameHost`; its step must name `SystemSettings`. Where Windows has no
  Settings app, the test leaves it out and says so in a warning;
- that an app excluded in settings, or by policy, is one "Used *app*" step, and that nothing in it is captured or read
  (the policy test writes a temporary key under `HKEY_CURRENT_USER\Software\NabuUiTests-…` and deletes it);
- that each click lands within 4 pixels of its control in the screenshot, in window, monitor and region mode;
- the region picker: dragging, Enter, Esc, and that it is never in a screenshot;
- that the recorder's own windows are never in a screenshot.

They skip anywhere but an interactive Windows session. Do not use the mouse or keyboard while they run. The test only
switches to Settings, since its pages change between Windows builds: record a few steps in it by hand before a release
([release checklist](release-checklist.md)).

In CI, a failing UI test fails the Windows job. The run's summary lists the tests the runner skipped, and why.

### Every scale

Each click must land within 4 pixels of its control at 100 %, 150 % and 200 %, on one monitor or two. A hosted runner
has one monitor at 100 %, so CI tests that scale only, and skips the others with a note. Before a release, test the
others at a Windows computer (not over Remote Desktop, which sets its own scale):

1. Build with `dotnet build desktop/Nabu.Recorder.Oss.slnf -c Release`.
2. In Windows Settings, open **System > Display** and set **Scale** to 100 %. Then run:

   ```powershell
   $env:NABU_UI_SCALE = '100'
   dotnet test --project desktop/tests/Nabu.Recorder.UiTests --no-build -c Release --filter Category=Desktop
   ```

3. Do the same at 150 % (`NABU_UI_SCALE` `150`) and 200 % (`200`). With `NABU_UI_SCALE` set, the scale's test fails,
   rather than skips, if the monitor is at another scale.
4. With a second monitor at another scale (such as a laptop at 150 % and a monitor at 100 %), the tests marked
   `Category=MultiMonitor` run too; without one they skip.

Every text the recorder shows is in `src/Nabu.Recorder.Core/Properties/Strings.resx` (L10N-01, ADR 0085): use
`Strings.Name` in code and `{x:Static p:Strings.Name}` in XAML, never a text of your own; `StringsTests` checks it.
Translators start at [translating.md](translating.md).

`Nabu.Recorder.App` uses DevExpress WPF v26.1 (commercial, DSK-14). Its packages are on nuget.org; building it needs
your DevExpress licence key in `DevExpress_License.txt` in `%AppData%\DevExpress` (DevExpress's installer puts it there).
Never commit a licence key or a private feed address. Package it with:

```powershell
dotnet publish desktop/src/Nabu.Recorder.App -c Release -o out/publish
./desktop/packaging/build-msix.ps1 -PublishDir out/publish -OutputDir out/msix -Version 1.0.0.1
```

`-UpdateBaseUrl` (where the `.appinstaller` file is published) also writes the `.appinstaller`; `-PackageBaseUrl` is
where the `.msix` is published, when not in the same folder. The "Desktop recorder" workflow packs an MSIX on every
build, as an artifact. The Release workflow packs the release's: version `1.2.3.0` for tag `v1.2.3`, signed, with the
`.appinstaller` pointing at the latest release, and attaches both to the GitHub release (DSK-10, ADR 0082), with
the install script and a CycloneDX SBOM of the recorder's packages, `nabu-{version}-desktop-recorder.cdx.json`
(NFR-12, ADR 0072). The dependency check, on every push and every Monday, covers the recorder's solution too.
