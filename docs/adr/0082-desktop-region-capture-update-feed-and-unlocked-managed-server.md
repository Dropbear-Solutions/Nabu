# 82. Desktop region capture, the desktop update feed in releases, and a managed server people may change

- Status: Accepted
- Date: 2026-12-09
- Requirement: DSK-03, DSK-04, CAP-13, ADM-08
- Builds on: ADR 0068 (desktop recorder architecture), ADR 0069 (desktop installer and enterprise policy), ADR 0047
  (the extension's managed configuration)
- Amends: ADR 0047 (the managed server can be only suggested)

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
- The extension and the desktop recorder lock the organisation's server the same way, with the same default.

## Alternatives considered

- **A fixed region in Settings, typed as numbers.** Hard to get right, and wrong as soon as a window moves.
- **Skipping clicks outside the region.** The guide would miss steps the person took; a step without a screenshot
  keeps the order and the control's name.
- **Capturing the monitor for a click outside the region.** It shows what the person chose not to record.
- **A region across monitors.** Monitors can have different scales; one screenshot with one scale could not place
  highlights exactly on both.
- **`lockServerUrl` true by default only in new policies.** A missing value cannot tell an old policy from a new one;
  locked when not set keeps what administrators already deployed.
