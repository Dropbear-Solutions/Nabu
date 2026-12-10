# 85. Desktop recorder: the keyboard focus, password steps, and what screenshots show

- Status: Accepted
- Date: 2026-12-10
- Requirement: DSK-01, DSK-02, DSK-07, DSK-11, PRV-01, CAP-13, L10N-01
- Builds on: ADR 0068 (desktop recorder architecture), ADR 0029 (localisation)
- Amends: ADR 0068 (when a typed value is read; what a password control's step is; which program a window
  belongs to; excluded apps in screenshots of the screen), ADR 0029 (the desktop recorder's texts), ADR 0069 (a silent
  install script)

## The keyboard focus and Tab, Shift+Tab and Enter (DSK-02)

### Context

ADR 0068 reads a text control's value once, when focus leaves it, and never records keys. But the session followed a
text control only from a click into it, and only a click or a switch of window ended it. A person who moved through a
form with Tab, or pressed Enter to submit, got no value steps, or got them late, attached to the wrong moment. The
browser extension records a field when it changes, whatever moved the focus.

### Decision

**The focus is watched, not the keys.** The Windows layer adds a `SetWinEventHook` for `EVENT_OBJECT_FOCUS`, out of
context and skipping the recorder's own process, as for `EVENT_SYSTEM_FOREGROUND`. Its callback queues a
`FocusSignal` carrying only the time and returns; the worker asks UI Automation where the focus is when it gets to
it. Focus moves often (each item the arrow keys pass in a list), so only one focus signal waits in the queue at a
time: a second adds nothing the worker would not see. When focus leaves the text control being followed, its value is
read and becomes a step, as for a click elsewhere; when it reaches a text control, that control is followed, as if
clicked. Nothing is looked at in an excluded app or in the recorder's own windows.

**Tab, Shift+Tab and Enter end editing.** The keyboard hook already reports these keys, never a character. In a text
control they are part of filling it in, not steps (as before, and as for the extension), but they now read the value
at once. The program may not have moved the focus yet when the worker handles the key, so the text control that has
the focus then is followed again from its current value, and the focus signal that follows settles where the focus
went.

**Starting and resuming** look at the focus once, so a field that already has the keyboard is followed.

## Password steps (PRV-01)

### Context

ADR 0068 said a password control's step says only that a value was entered, but the session made no step for it at
all: its value cannot be compared, so the code dropped it. The UI tests expected the masked step, and the server and
the extension already have one: a masked `input` event with no value, which the server writes as "Enter your password
in *field*".

### Decision

Leaving a password control (by a click, Tab, Shift+Tab, Enter, the focus moving or a switch of window) is an `input`
step with `masked: true`, no value and the control's name; its summary in the recorder says "Enter password in
*field*", as the extension's popup does. The control's value is never asked for: no code path calls `ValuePattern`
on a control that says it is a password, and the step is made from the snapshot taken when it was clicked or
focused. Whether anything was typed cannot be known without reading keys, so a password field only passed through also
gives the step; the person deletes it in the recorder window. A password control just left with Tab or Enter is not
followed again, so it does not give a second step when the focus signal arrives. The server merges consecutive input
steps on the same control.

## Packaged apps (DSK-01, DSK-07)

### Context

A packaged app (Windows' Settings, apps from the Store) draws its window inside a frame that belongs to
`ApplicationFrameHost`. The recorder took a window's program from the top-level window, so every step in Settings
said "ApplicationFrameHost", and an excluded packaged app was never matched by its own name.

### Decision

When a top-level window's class is `ApplicationFrameWindow`, its program is that of the `Windows.UI.Core.CoreWindow`
window inside it (`FindWindowEx`), which is the app's own process. A suspended app's frame may hold no such window;
then the frame's program is kept. This one function names the program for steps, for the window under a click and
for matching excluded apps. The UI acceptance test switches to Settings where Windows has it and checks its step
names `SystemSettings`.

## Excluded apps in screenshots of the screen (DSK-07)

### Context

ADR 0068 keeps an excluded app out of the recording while it is in front. But a screenshot of the monitor or a region,
or a window copied from the screen when Windows.Graphics.Capture is unavailable, shows whatever else is on the screen:
a password manager open beside the app being recorded was in the guide.

### Decision

**Black, before the image leaves memory.** Before a step's image is encoded, the Windows layer lists the visible top
level windows over the captured area, front to back (`EnumWindows`, skipping minimised and cloaked ones), with their
programs: no more than the recorder reads for any step, and nothing inside them. The core works out where each window
of an excluded app shows: its frame within the area, less the parts that opaque windows in front of it cover. A
window that may let what is behind it show through (layered, click-through, or left out of captures, as the
recorder's own) covers nothing. Those parts are filled with black before any blur and before the PNG is made; only
the result is written to disk. Black, not a blur: a blurred password manager still shows its layout and how long
each entry is. Past 256 pieces, a window is blacked out whole. A screenshot of one window alone, from
Windows.Graphics.Capture, has nothing of other windows in it and is left as it is.

**Not looked into.** The windows of excluded apps are left out of the UI Automation search that redaction makes of
the screen, so their controls and values are never read.

## The tray menu and the tray icon (CAP-13)

### Context

ADR 0068 keeps the recorder's windows out of every capture with `SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)`,
called by each window when it is made. The tray icon's menu is a DevExpress popup: a window of its own that WPF makes
each time it opens, which no code of the recorder saw, so a screenshot taken from the menu ("Take a screenshot")
could show it. And the tray icon is drawn by Explorer: a right-click on it, to stop or pause, was recorded as a click
in Explorer.

### Decision

**Every window of the process.** When the app starts, the Windows layer hooks `EVENT_OBJECT_CREATE` and
`EVENT_OBJECT_SHOW` for the recorder's own process, out of context on the interface thread, and excludes each
top-level window from capture as it is made or shown: the tray menu, drop-down lists, tooltips and any window added
later. The main window also excludes the tray menu's window in the menu's `Opened` event, which comes at once.

**The tray icon is not a step.** The session is given the icon's name (its tooltip, the app's name, which UI
Automation reports as the button's name). A click on an element of that name in Explorer is dropped, as a click in
the recorder's own windows is.

## Translatable texts (L10N-01)

### Context

Every text of the recorder (its windows, tray menu, messages, the region picker, the page the browser shows after
signing in and the line for each recorded step) was written in English in XAML and code. The server's and the
extension's texts are in resource files that Crowdin and Weblate read; the recorder's were not.

### Decision

The texts are in `desktop/src/Nabu.Recorder.Core/Properties/Strings.resx`, in the core so the Windows layer and the
app share them and the tests read them on any system. MSBuild generates the public `Strings` class from it at build
time (`StronglyTyped*` metadata; nothing generated is committed). XAML refers to a text with `{x:Static
p:Strings.Name}`, which needs a name, so unlike the server's files the keys are names, each with a comment for
translators. Texts with placeholders are filled in with `Texts.Format`, in the current culture; capture modes are
shown by name (`CaptureModeNames`), not as the enum's values. Translations are satellite assemblies beside it, picked
by Windows' display language, and are listed in `crowdin.yml`. The sign-in page the browser shows carries the
language in `lang` and encodes every text. `StringsTests` fails on text written in a window's XAML or the app's code,
on a text nothing uses, and on a translation that loses a placeholder.

## A silent install script (DSK-11)

### Context

ADR 0069 ships an MSIX, not an MSI, and takes the server from policy. Deploying it with the server set took two steps
an administrator had to put together: install or provision the package, and write the policy values. The v1.0
acceptance criterion was written for an MSI with `SERVERURL`.

### Decision

`desktop/packaging/Install-NabuRecorder.ps1` does both, silently: it checks every value first (an https address; 0 or
1), writes the values given under `HKEY_LOCAL_MACHINE\Software\Policies\Nabu\Recorder` before installing, so the
first start reads them, then provisions the package for every person (`Add-AppxProvisionedPackage -Online
-SkipLicense`) or installs it for the current one (`Add-AppxPackage`). Values come as parameters or as MSI-style
properties (`SERVERURL=… LOCKSERVERURL=1 STRICTMODE=1`). It supports `-WhatIf`, stops with a message and exit code 1
on any problem (not elevated, 32-bit PowerShell, an untrusted certificate), contacts nothing, and has no dynamic code,
so it can be signed. It works in Windows PowerShell 5.1, which Intune and Configuration Manager run. The release
attaches it beside the package; CI parses it and runs PSScriptAnalyzer on it.

## Consequences

- A form filled in with the keyboard gives the same steps as one filled in with the mouse.
- The recorder still never sees a typed character: Tab, Shift+Tab and Enter are the only keys it acts on, and they
  type nothing a step keeps.
- A password field tabbed through without typing gives a step that says a password was entered.
- Steps in Settings and other packaged apps name the app, and excluding a packaged app works by its own name.
- A monitor or region screenshot never shows an excluded app's window; where one covers part of the step, that part
  is black.
- No screenshot shows the recorder's menus, and opening its menu from the tray adds no step.
- One command installs the recorder for a whole computer with its server set; it is not an MSI, so tools that only
  deploy MSIs need the script wrapped (Intune's Win32 app does this).
- The recorder can be translated like the server, with Crowdin, Weblate or by hand. Its name and description in
  Windows' list of apps come from the MSIX manifest and stay English.

## Alternatives considered

- **Reading typed keys to know whether a password field changed.** Rejected: it is keystroke logging (ADR 0068).
- **Watching focus inside the hook callback.** Rejected: asking UI Automation there would hold up every program's
  input; the callback only queues.
- **A focus signal per event.** A long list scrolled with the arrow keys would fill the queue and push out clicks.
- **The UI Automation process id of the window for packaged apps.** It works too, but costs a call to another
  process for every step; the frame's child window is found with one `FindWindowEx`.
- **Blurring excluded windows.** Rejected: a blur keeps the layout and the length of each entry; black keeps nothing.
- **Leaving excluded windows out with Windows.Graphics.Capture.** It captures either one window or a whole monitor;
  it cannot capture a monitor without some windows.
