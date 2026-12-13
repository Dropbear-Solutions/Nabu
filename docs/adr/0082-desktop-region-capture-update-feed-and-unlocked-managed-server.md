# 82. Desktop region capture, the desktop update feed in releases, and a managed server people may change

- Status: Accepted
- Date: 2026-12-09
- Requirement: DSK-03, DSK-04, CAP-13, DSK-10, ADM-08
- Builds on: ADR 0068 (desktop recorder architecture), ADR 0069 (desktop installer and enterprise policy), ADR 0047
  (the extension's managed configuration)
- Amends: ADR 0069 (where the update feed is), ADR 0047 (the managed server can be only suggested)

## Region capture (DSK-03)

### Context

DSK-03 asks for three capture modes: the window, the monitor, or a region. ADR 0068 built the first two and named the
third, but nothing chose a region: the setting `CaptureRegion` was never set, so region mode fell back to the monitor.
A region has to be chosen by the person, on the screen, at a moment when they know what they are about to record. It
must be exact at every display scale (DSK-04), and the window used to choose it must never be in a screenshot (CAP-13).

### Decision

**The region is drawn when a recording starts.** In region mode, Start (the button, the tray menu or the hotkey) shows
the region picker: a dimmed window over each monitor. The person drags a rectangle; releasing the mouse takes it.
Enter takes the region shown, which is the one drawn last time while a monitor still holds all of it. Esc cancels,
and the recording does not start (`StartOutcome.NoRegion`). The picker's windows are excluded from capture
(`WDA_EXCLUDEFROMCAPTURE`), are closed with the front given back to the window that had it, and the recorder waits
150 ms for the screen to be drawn without them, all before the recording's first capture.

**Physical pixels, one monitor.** The recorder is Per-Monitor V2 aware. Each picker window covers exactly its monitor
(placed with `SetWindowPos`, in physical pixels) and has that monitor's DPI; the mouse's position in WPF's logical units
is turned back into physical pixels with that window's scale. The region is kept as a `CaptureArea` (mode `Region`,
physical bounds, the monitor's scale) for the whole recording. A drag stays on the monitor it started on, and covers
both corner pixels. A rectangle under 32 logical pixels a side is a click, not a region, and is ignored.

**Steps in region mode.** Each screenshot is the region, and points and boxes are relative to it, as for the other
modes. A click outside the region is still a step, with its control's name, but with no screenshot, no point and no
box: the person chose what may be captured, and a click outside it is not shown. The screenshot hotkey always takes the
region. A shortcut or a switch of window takes the region when the focused control or window overlaps it.

**Where the region is kept.** The last region is written to `last-region.txt` beside the person's settings and offered
again next time. It is not a setting or a policy: organisations can set region mode (`CaptureMode`), not a region,
because the right region depends on each person's screens.

## The update feed in each release (DSK-10)

### Context

ADR 0069 writes `Nabu.Recorder.appinstaller` when `DESKTOP_UPDATE_BASE_URL` is set, but only the "Desktop recorder"
workflow built the package, as a CI artifact; no release carried it, so nothing was ever at the address Windows checks.
An `.appinstaller` file names its own address (where Windows looks for a newer one) and the package's address, and both
must stay valid for as long as installed copies check them.

### Decision

**The Release workflow attaches the recorder.** A second job, after the GitHub release is made, publishes the app
with the tag's version, packs it as version `MAJOR.MINOR.PATCH.0`, signs it and attaches the `.msix` and the
`.appinstaller` to the release. It runs only when the DevExpress licence, the signing certificate, its password and
its subject (`WINDOWS_SIGNING_PUBLISHER`) are all set; otherwise it says so in the run's summary and succeeds, so a fork
or a release without them is not blocked. An unsigned package is never attached to a release.

**The addresses.** By default, the `.appinstaller` says it lives at the repository's
`releases/latest/download/Nabu.Recorder.appinstaller`, which GitHub redirects to the latest release, and that the
package is at `releases/download/<tag>/`, which never changes. With `DESKTOP_UPDATE_BASE_URL` set, both addresses are
in that folder, as before, and the maintainer copies the files there. `build-msix.ps1` has a `-PackageBaseUrl` for the
package's address; it defaults to `-UpdateBaseUrl`.

## A managed server people may change (ADM-08)

### Context

ADR 0047 made the extension's managed `serverUrl` the only server: none can be added or chosen. ADM-08 asks for an
organisation to be able to lock the server, which implies it can also leave it unlocked, for example to set the
company's server for everyone while a team also uses a test server. The desktop recorder already has this: its
`LockServerUrl` policy, when 0, makes `ServerUrl` only the starting value (ADR 0069).

### Decision

A boolean managed setting, `lockServerUrl`, next to `serverUrl` in the Chrome and Edge schema and in Firefox's
`3rdparty` policy. Only `false` unlocks: `true`, not set, or a value of another type keeps today's behaviour, so every
existing policy stays locked. Unlocked, the organisation's server is suggested: Settings marks it **Suggested by your
organisation** and offers **Connect to …**; the person can add, choose and remove servers as without a policy; when
the policy is read the server is put in use only if no other is. The other managed settings are unchanged and still
only add strictness.

## Consequences

- Region mode records only what the person drew. A recording with many clicks outside the region has steps that a
  writer must illustrate by hand (or record again).
- The recorder window is not hidden while the picker shows; it is excluded from capture like the picker.
- The UI tests drive the picker with synthetic input (a drag, Enter, Esc) and check that it is not in a screenshot;
  the coordinate maths is unit-tested at 100 %, 125 %, 150 %, 175 % and 200 %.
- Installed copies update from GitHub without a server of the maintainer's. A release without a desktop package makes
  `latest/download` answer "not found", and copies wait for the next release that has one. GitHub serves the files as
  downloads, so people open the downloaded `.appinstaller`; a link that installs from the browser
  (`ms-appinstaller:`) needs a web server that serves it as `application/appinstaller`, with
  `DESKTOP_UPDATE_BASE_URL`.
- The extension and the desktop recorder lock the organisation's server the same way, with the same default.

## Alternatives considered

- **A fixed region in Settings, typed as numbers.** Hard to get right, and wrong as soon as a window moves.
- **Skipping clicks outside the region.** The guide would miss steps the person took; a step without a screenshot
  keeps the order and the control's name.
- **Capturing the monitor for a click outside the region.** It shows what the person chose not to record.
- **A region across monitors.** Monitors can have different scales; one screenshot with one scale could not place
  highlights exactly on both.
- **Uploading the CI artifact from the "Desktop recorder" workflow to the release.** That workflow runs for every
  push, with a run-numbered version; the release would depend on a run of another workflow finishing first.
- **The `.appinstaller` pointing at the release's own tag.** Windows would keep checking an address that never changes,
  and never find a newer version.
- **`lockServerUrl` true by default only in new policies.** A missing value cannot tell an old policy from a new one;
  locked when not set keeps what administrators already deployed.
