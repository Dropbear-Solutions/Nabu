# 68. Desktop recorder architecture: hooks to a queue, UI Automation on its own thread, physical pixels, on-device redaction

- Status: Accepted
- Date: 2026-12-09
- Requirement: DSK-01, DSK-02, DSK-03, DSK-04, DSK-05, DSK-06, DSK-07, DSK-14, CAP-13, OSS-13, PRV-04, PRV-05
- Builds on: ADR 0012 (recording upload and generation), ADR 0013 (the browser extension), ADR 0042 (detectors),
  ADR 0045 (recording API v1.1), ADR 0047 (strict mode and the recording policy)
- Followed by: ADR 0069 (installer and enterprise policy)

## Context

Nabu v1.0 records Windows desktop apps as well as web pages (WP-18). The recorder must see clicks, shortcuts and the
controls they land on, take a screenshot of each step at the right place on monitors with different scales, and send
it to the same server the browser extension uses. It runs on people's own computers next to their password managers,
so what it must never do matters as much as what it does: it must not log keystrokes, keep a password, slow the
computer's input down, or show its own windows in a guide.

Nabu is AGPL-3.0; the maintainer licenses DevExpress WPF for the desktop interface (DSK-14), which is commercial and may
not enter the server or any part a contributor needs to build without a licence.

## Decision

**A separate solution (OSS-13).** `desktop/Nabu.Recorder.sln` has its own `Directory.Build.props`,
`Directory.Packages.props` and `nuget.config`, and imports nothing of the server's build. `Nabu.sln` does not reference
it. Three layers:

| Project | Target | Holds |
|---|---|---|
| `Nabu.Recorder.Core` | `net10.0` | The event model, DPI and capture maths, excluded apps, redaction, the policy cache, the offline queue, the uploader, the session that turns input into steps. Tested on Linux and Windows. |
| `Nabu.Recorder.Windows` | `net10.0-windows10.0.19041.0` | Hooks and hotkeys, UI Automation, Windows.Graphics.Capture, DPI, display affinity, the registry policy, DPAPI, sign-in; `RecorderHost` ties them together. Win32 declarations come from CsWin32 (MIT). Builds on Linux with `EnableWindowsTargeting`. |
| `Nabu.Recorder.App` | same | The DevExpress WPF windows: tray icon, step preview, settings, recording indicator. Builds only with a DevExpress licence key. |

`Nabu.Recorder.Oss.slnf` builds everything but the app, so a contributor without DevExpress can build, test and run
the UI tests. The server's detectors (`SensitiveText.cs`, `Checksums.cs`) are compiled into the core unchanged, so
strict mode finds on the computer what the server finds; a test checks the one constant they share with the server.

**Input (DSK-01, DSK-05).** A thread of its own installs `WH_MOUSE_LL`, `WH_KEYBOARD_LL` and an
`EVENT_SYSTEM_FOREGROUND` hook while a recording runs, and registers the global hotkeys all the time. Windows waits for
a low-level hook before input reaches any program, so a callback only builds a small record and posts it to the
session's bounded channel (256 entries; when full, the newest is dropped and counted), then returns. A worker takes
them off the channel. The keyboard hook tracks Ctrl, Alt, Shift and Windows and reports a key only with Ctrl, Alt or
Windows held, or Enter, Escape or Tab; no character is ever translated or stored, so typed text never passes through
the recorder. The session drops AltGr (Ctrl+Alt), its own hotkeys and editing shortcuts in text fields.

**Controls (DSK-02).** UI Automation runs on a multithreaded-apartment thread with a queue, as Microsoft advises for
clients, with `ConnectionTimeout` and `TransactionTimeout` of two seconds and a two-second limit per request: a program
that hangs delays one step's description, never the hooks. Each click asks for the element at the point with a cache
request (Name, ControlType, AutomationId, ClassName, IsPassword, BoundingRectangle, ProcessId). Typed values are not
recorded as they are typed: when focus leaves a text control, the session reads its value once with `ValuePattern`,
unless it is a password control (checked again just before reading) or in an excluded app. A password control's step
says only that a value was entered (`masked`). Check boxes are read with `TogglePattern` or `SelectionItemPattern`
after 150 ms. *Amended 2026-12-10 (ADR 0085): a text control is also followed when the keyboard focus reaches it
(`EVENT_OBJECT_FOCUS`), and Tab, Shift+Tab, Enter or the focus moving end it, as a click does. Leaving a password
control is a masked `input` step with no value; the session had made none.*

**Elevated windows.** Windows' User Interface Privilege Isolation stops a program running without administrator rights
from hooking or automating one that runs with them. A window of an elevated program is reported with `isElevated`;
its steps name the app and window but no control, its controls are not read, and in strict mode its screenshots are
blurred whole. Running the recorder elevated is not supported. docs/desktop-recorder.md says so to users.

**Screenshots (DSK-03, DSK-04, CAP-13).** The recorder is Per-Monitor V2 DPI aware, so Windows reports physical pixels
everywhere. Each step is captured with Windows.Graphics.Capture: in window mode the window alone (from
`DWMWA_EXTENDED_FRAME_BOUNDS`, without the invisible borders), so what covers it is not in the guide; in monitor and
region mode the monitor, cropped. A frame is copied from the GPU into a staging texture and read once. Where
Windows.Graphics.Capture is unavailable, GDI copies the screen instead. The yellow capture border is turned off where
Windows allows it. Points and boxes are physical pixels relative to the image, with the image's `scale` (DPI / 96), so
the server places highlights within a pixel at 100 %, 150 % and 200 % (tested to ±4 px). The recorder's own windows
(indicator, preview, settings) call `SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)`: no capture, Nabu's or
another program's, shows them. *Amended 2026-12-10 (ADR 0085): so does every other top-level window of the process
(the tray menu, drop-down lists), from a WinEvent hook on the process's own windows, and a click on the recorder's
tray icon in Explorer is not a step.*

**Excluded apps (DSK-07).** Password managers (KeePass, KeePassXC, 1Password, Bitwarden, LastPass, Dashlane, Keeper,
Enpass, RoboForm) and the Windows credential prompt are always excluded; the organisation (ADR 0069) and the person
add to the list, by process name, with a trailing `*` for a prefix. While an excluded app is in front nothing is
captured or read: one `excludedApp` step says "Used *app*", with no screenshot and no control. *Amended 2026-12-10
(ADR 0085): a monitor or region screenshot of another app blacks out every window of an excluded app that shows in
it, before the image is kept, and a packaged app is matched by its own program rather than ApplicationFrameHost.*

**Redaction on the computer (PRV-04, PRV-05).** When a recording starts the recorder reads the workspace's recording
policy (`GET /recordings/policy`) and keeps it on disk for offline recordings; a workspace never seen means strict mode
with the default detectors. Before a step is saved, window-name rules blur matching windows, control-name rules
(`controlNames`, the new `ControlName` rule kind) blur and leave out matching controls, and in strict mode every
control whose name or value the detectors flag, and every password box, is blurred with the server's blur algorithm
(SkiaSharp). If UI Automation cannot read the whole screen in time, a strict-mode screenshot is blurred whole. Only the
redacted image is written to disk.

**Sign-in (DSK-06).** OpenID Connect authorization code with PKCE in the person's default browser, as RFC 8252 asks of
native apps, with `Duende.IdentityModel.OidcClient` (Apache-2.0). The answer comes back to `http://127.0.0.1:{port}/`,
a port the system picks; the server's public client `nabu-desktop` is registered as a native application so OpenIddict
accepts any loopback port (until v1.0 only while `Features:DesktopUpload` was on; the flag is gone, ADR 0020). The refresh token is encrypted with DPAPI for
the Windows account; access tokens stay in memory. Refreshes run one at a time because the server rotates refresh
tokens. A refused refresh (`invalid_grant`) means signing in again; a network failure does not.

**Upload (DSK-06, ADR 0045).** The desktop recorder uses the browser extension's recording API with `source: desktop`.
Every step is written to the offline queue (`%LOCALAPPDATA%\Nabu\Recorder\recordings`, atomic writes) before anything
is sent. Step ids are version 7 GUIDs made when the step is recorded, so every request can be repeated. Screenshots
over 4 MiB go up in chunks that resume from the server's `receivedBytes`. Failures retry after 30 seconds, doubling to
an hour, ±20 %, or after the server's `Retry-After`; the upload also runs when the network comes back. When the guide
is ready, the recorder opens it in the web editor, only if its address is on the recorder's server.

**The desktop event (event format 2).** Besides the common fields (`type`, `timestamp`, `value`, `masked`,
`checked`, `option`, `keys`), a desktop event has: `app` (`processName`, `name` from the file description,
`windowTitle`), `control` (`name`, `controlType`, `automationId`, `className`, `isPassword`, `boundingBox` relative to
the image), `capture` (`mode` monitor, window or region; `scale`), `point` relative to the image, and `viewport` (the
image's size). Types are `click`, `doubleClick`, `input`, `select`, `check`, `keyPress`, `switchWindow`, `screenshot`
and `excludedApp`. The server refuses desktop fields in a browser recording and browser fields in a desktop one; it
turns `excludedApp` into the step action `usedApp` ("Used KeePassXC").

**DevExpress (DSK-14).** Only `Nabu.Recorder.App` references DevExpress WPF (v26.1, from nuget.org). The licence key
comes from a repository secret in CI and is never committed; a private DevExpress feed can be added from a secret.
Nothing DevExpress reaches the server, the core or the Windows layer.

## Consequences

- The core logic, including the session that turns signals into steps, is tested on Linux with a fake desktop; the
  Windows layer is compiled on Linux and exercised only by the UI tests on a Windows desktop.
- Nothing typed is recorded except a text control's final value when focus leaves it, and never a password's.
- A recording works offline, and survives a restart or a crash between steps.
- The recorder cannot describe controls of elevated programs; guides of administrator tools say less.
- Contributors without a DevExpress licence build and test everything except the windows people see.

## Alternatives considered

- **Recording keystrokes and rebuilding typed text.** Rejected: it is keystroke logging, and would capture passwords
  typed into controls that do not report themselves as password controls.
- **GDI screen copies only.** Simpler, but slower on large monitors and unable to capture a covered window by itself.
- **UI Automation on the interface thread or the hook thread.** A hung program would freeze the recorder or every
  program's input.
- **An embedded web view for sign-in.** RFC 8252 advises against it: the person cannot see the address, and single
  sign-on and password managers do not work in it.
- **One solution with the server.** It would put a commercial package into the server's restore and builds.
