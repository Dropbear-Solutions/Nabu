# The Windows desktop recorder

The Nabu recorder for Windows records how you use a desktop app (clicks, the values you enter, shortcuts, switching
between windows) with a screenshot of each step, and sends it to your Nabu server, which turns it into a guide you
finish in the web editor. It works like the [browser extension](extension.md), for programs outside the browser.

- [For people who record](#for-people-who-record)
- [For administrators](#for-administrators)
- [For developers](#for-developers)

Design: [ADR 0068](adr/0068-desktop-recorder-architecture.md) (how it records) and
[ADR 0069](adr/0069-desktop-installer-msix-and-enterprise-policy.md) (installer and policy).

## For people who record

### Install and sign in

1. Install the recorder from the link or package your organisation gives you (`Nabu.Recorder.appinstaller` or
   `Nabu.Recorder_….msix`). It needs Windows 10 version 2004 or later, or Windows 11, and no administrator rights.
2. Start **Nabu recorder**. Its icon appears in the notification area, next to the clock.
3. If your organisation has not set the server, open **Settings** and enter your Nabu address, such as
   `https://nabu.example.com`.
4. Select **Sign in**. Your browser opens Nabu's sign-in page; sign in as usual (Microsoft sign-in and two-factor
   codes work). The browser then says you can close the tab.

The recorder stays signed in until you select **Sign out**, or you end its session on your Nabu account's
**Sessions** page.

### Record

| Action | Hotkey (default) | Or |
|---|---|---|
| Start or stop recording | Ctrl+Shift+F9 | The tray menu or the recorder window |
| Pause or resume | Ctrl+Shift+F10 | The tray menu |
| Add a screenshot step without clicking | Ctrl+Shift+F11 | The tray menu |

While a recording runs, a small "Nabu is recording" sign stays at the top of the screen. It, and every window of the
recorder, is never in a screenshot. Each step appears in the recorder window with its screenshot; **Delete** removes
a step before it is uploaded. When you stop, the recording is uploaded, and the guide opens in Nabu's editor when it is
ready (turn this off in Settings).

What a screenshot shows is set in Settings (**Capture**): the window you clicked in (the default), the whole monitor, or
a region.

### What is recorded, and what is not

- **Clicks** with the control you clicked: its name, its kind (button, text box, …) and where it is.
- **Values you enter** in a text box or choose in a list, read once when you leave the field. The recorder never
  records keys as you type them.
- **Passwords are never recorded.** A password box's step says only that you entered a value.
- **Shortcuts** with Ctrl, Alt or Windows (such as Ctrl+S), and Enter, Escape and Tab outside text fields. Ctrl+C,
  Ctrl+V and other editing keys in text fields are not steps.
- **Switching to another window.**
- **Apps never recorded.** Password managers (KeePass, KeePassXC, 1Password, Bitwarden, LastPass, Dashlane, Keeper,
  Enpass, RoboForm) and the Windows credential prompt are always excluded, as are apps your organisation adds; add
  your own in Settings. While one of them is in front, nothing is captured or read: the guide only says "Used
  *app*".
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

The server takes desktop recordings only while `Features:DesktopUpload` is `true` (environment variable
`Features__DesktopUpload=true`). While it is off, the recorder's sign-in client does not exist and the recorder says
the server does not take desktop recordings. Recordings land in the person's default workspace, with the workspace's
recording policy and redaction rules (control-name rules are made for the desktop recorder; see
[redaction.md](redaction.md)).

### Deploy

The release is an MSIX package (and an `.appinstaller` file when your build publishes one):

- **Intune**: Apps > Windows > Add > **Line-of-business app**, select the `.msix`. Assign it to users or devices.
- **Configuration Manager**: create an application of type **Windows app package (.msix)**.
- **By hand or script**: `Add-AppxPackage Nabu.Recorder_1.0.0.42_x64.msix`, or for every new user of a computer
  `Add-AppxProvisionedPackage -Online -PackagePath Nabu.Recorder_1.0.0.42_x64.msix -SkipLicense`.
- **App Installer**: people open `https://…/Nabu.Recorder.appinstaller`; Windows then checks it daily and updates the
  recorder in the background.

The package must be signed with a certificate the computers trust (docs/ci-secrets.md). The recorder talks only to
your Nabu server (and the sign-in page opens in the person's browser); no other host is contacted.

### Policy

Policies live under `Software\Policies\Nabu\Recorder`, in `HKEY_LOCAL_MACHINE` for the computer and
`HKEY_CURRENT_USER` for the person. The computer's policy wins. A value set by policy is locked in the recorder's
settings. Lists only add, and strict mode only turns on.

| Value | Type | Example | Effect |
|---|---|---|---|
| `ServerUrl` | REG_SZ | `https://nabu.example.com` | The server. Must be https. |
| `LockServerUrl` | REG_DWORD | `0` | 0 lets people change the server (the policy's is only the starting value). Not set or 1: locked. |
| `ExcludedApps` | subkey with one REG_SZ value per app (any value names), or REG_MULTI_SZ | `Payroll`, `Contoso*` | Process names never recorded, with or without `.exe`; `*` at the end matches the start of a name. Up to 200. |
| `StrictMode` | REG_DWORD | `1` | Every recording in strict mode. |
| `CaptureMode` | REG_SZ | `Window`, `Monitor` or `Region` | What each screenshot shows. |
| `StartStopHotkey`, `PauseHotkey`, `ScreenshotHotkey` | REG_SZ | `Ctrl+Alt+R` | Ctrl, Alt or Win with a letter, digit, F1–F24 or a named key. |

**Group Policy.** Copy `desktop/policy/Nabu.Recorder.admx` to `\\<domain>\SYSVOL\<domain>\Policies\PolicyDefinitions`
(or `C:\Windows\PolicyDefinitions`) and `en-US/Nabu.Recorder.adml` to the `en-US` folder beside it. The policies
appear under **Administrative Templates > Nabu > Desktop recorder**, in Computer and User Configuration.

**Intune.** Devices > Configuration > **Import ADMX**: upload `Nabu.Recorder.admx` and `Nabu.Recorder.adml`, then
create a profile from **Imported Administrative templates** and set the policies. Alternatively, a PowerShell script or
a Win32 app can write the registry values above.

A policy change applies the next time the recorder starts.

### What is kept on the computer

Under `%LOCALAPPDATA%\Nabu\Recorder` (inside the package's private folder when installed from MSIX): `recordings`
(the queue: step JSON and redacted PNG screenshots, removed once the guide is made), `policies` (the last recording
policy read per server), `tokens` (the refresh token, encrypted with DPAPI for the Windows account) and
`settings.json` (the person's own settings). Uninstalling the package removes them.

## For developers

The recorder is its own solution, `desktop/Nabu.Recorder.sln` (OSS-13), separate from `Nabu.sln`:

```bash
dotnet build desktop/Nabu.Recorder.Oss.slnf                  # everything but the DevExpress app; works on Linux too
dotnet test desktop/tests/Nabu.Recorder.Core.Tests           # the core, on any operating system
dotnet test desktop/tests/Nabu.Recorder.UiTests --filter Category=Desktop   # on a Windows desktop
```

The UI tests start the WPF test app, click and type in it with synthetic input and check the steps; they skip
anywhere but an interactive Windows session. Run them with the monitor at 100 %, 150 % and 200 % to cover each scale;
tests marked `Category=MultiMonitor` need a second monitor.

`Nabu.Recorder.App` uses DevExpress WPF v26.1 (commercial, DSK-14). Its packages are on nuget.org; building it needs
your DevExpress licence key in `DevExpress_License.txt` in `%AppData%\DevExpress` (DevExpress's installer puts it there).
Never commit a licence key or a private feed address. Package it with:

```powershell
dotnet publish desktop/src/Nabu.Recorder.App -c Release -o out/publish
./desktop/packaging/build-msix.ps1 -PublishDir out/publish -OutputDir out/msix -Version 1.0.0.1
```
