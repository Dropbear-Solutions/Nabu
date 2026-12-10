# 85. Desktop recorder: the keyboard focus, password steps, and what screenshots show

- Status: Accepted
- Date: 2026-12-10
- Requirement: DSK-01, DSK-02, DSK-07, PRV-01
- Builds on: ADR 0068 (desktop recorder architecture)
- Amends: ADR 0068 (when a typed value is read; what a password control's step is)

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

## Consequences

- A form filled in with the keyboard gives the same steps as one filled in with the mouse.
- The recorder still never sees a typed character: Tab, Shift+Tab and Enter are the only keys it acts on, and they
  type nothing a step keeps.
- A password field tabbed through without typing gives a step that says a password was entered.

## Alternatives considered

- **Reading typed keys to know whether a password field changed.** Rejected: it is keystroke logging (ADR 0068).
- **Watching focus inside the hook callback.** Rejected: asking UI Automation there would hold up every program's
  input; the callback only queues.
- **A focus signal per event.** A long list scrolled with the arrow keys would fill the queue and push out clicks.
