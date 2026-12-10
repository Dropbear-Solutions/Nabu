# 56. The editor's undo and redo, and its keyboard shortcuts

- Status: Accepted; amended 2026-12-09 (status and screenshot changes are undone; shortcuts for the focused row)
- Date: 2026-12-07
- Requirement: EDT-06, EDT-13; A11Y-02 (in part)
- Builds on: ADR 0015 (the editor saves every change at once, one save at a time, with row versions), ADR 0033
  (headings are rows of the list), ADR 0055 (annotations are layers of the view)

## Context

EDT-06 asks for undo and redo in the editor, EDT-13 for keyboard shortcuts throughout it. The editor has no draft to
roll back: every change is saved through the API as it is made (ADR 0015), and other people may be editing the same
guide. Since v0.1 a deleted step could be brought back from the toast that announces the delete (EDT-02), and text
boxes undo typing while they have focus, as any text box does. Nothing undid a move, an image change or an edit once
the person had moved on.

## Decision

- **Actions, not snapshots.** Each change the editor makes is recorded as an action that can reverse and replay
  itself through the same API calls the change used:

  | Action | Undo | Redo |
  |---|---|---|
  | Editing a field: a step's text, a heading's title, the guide's title or description. One action per visit to the field, from focus to blur | Puts back the text the field had on focus, and saves it | Puts back the text it had on blur |
  | Changing a screenshot's layers in the image editor (highlight, crop, blurs, annotations) | Saves the view from before | Saves the view from after |
  | Adding or duplicating a step | Deletes it | Restores it |
  | Deleting a step or heading | Restores it (the toast's Undo does the same) | Deletes it again |
  | Moving steps (drag, the menu, or the keyboard), and a heading with its steps | Saves the order from before | Saves the order from after |
  | Adding a heading or a callout, changing a callout's style | Deletes it, or saves the style from before | Restores it, or saves the style from after |
  | Merging a step with the next (EDT-09) | Restores the next step, puts back the first step's text, and takes off the screenshot it was given | Merges again |
  | Splitting a step at the cursor | Deletes the new step and puts back the whole text | Restores the new step and shortens the text again |
  | Inserting steps from another guide (EDT-11) | Deletes the copies | Restores them |

- **Undo and redo are ordinary saves.** They go through the save queue after any save waiting, with the row versions
  the editor holds, so a conflict with someone else's change is handled as any save is (ADR 0015): retried when
  nobody else touched those fields, otherwise the person is asked to reload. The server's rules still apply to what
  is sent back: a region Nabu found and someone removed is not brought back, a screenshot whose review ended keeps its
  blurs, and a step deleted more than an hour ago can no longer be restored (its undo then fails with that message).
- **Not undone** (changed by the amendment below): the guide's status (publishing ends the review of the screenshots, ADR 0043), finishing the review,
  and replacing or removing a screenshot (the old picture is not kept with the step; the version history of EDT-12
  will restore it). Removing one asks first. When a screenshot is replaced, the step's earlier layer changes are dropped from the history, as they were
  drawn on the other picture.
- **The history lasts as long as the page:** the last 100 actions; reloading starts afresh. The version history
  (EDT-12, M15) is what keeps changes for good.
- **Keyboard shortcuts (EDT-13).** `Ctrl+Z` undoes and `Ctrl+Shift+Z` or `Ctrl+Y` redoes (`⌘` on a Mac) when the
  focus is not in a text box; in a text box they undo typing, as people expect. `Ctrl+S` saves everything now (no
  browser "Save page" dialog). `Alt+↑` and `Alt+↓` move the step the focus is in, outside text boxes. `?` opens the
  list of shortcuts, which the keyboard button in the toolbar also opens. In the image editor, the arrow keys move
  the selected box or annotation by one pixel of the screenshot (ten with `Shift`), `Delete` removes it and `Escape`
  ends freehand drawing. No shortcut is a single character typed in a text box (WCAG 2.1.4), and the `Alt`
  shortcuts stay out of text boxes, where `Option+↑` moves the cursor on a Mac.
- **Saying what happened.** The Undo and Redo buttons name the action they would undo or redo ("Undo: Move step 3"),
  and a polite live region announces each undo and redo to screen readers.

## Consequences

- Every new kind of change in the editor (callouts, merging, splitting, inserting steps from another guide) must be
  recorded as an action with its undo and redo, or be listed above as not undone.
- The undo of a text edit restores the whole field, not single keystrokes; typing in a field is still undone
  keystroke by keystroke while the field has focus.
- Undo cannot reach changes from before a reload or by other people; that is the version history's job (EDT-12).

## Alternatives considered

- **Snapshots of the whole guide, restored on undo.** Restoring a snapshot would overwrite changes other people saved
  in the meantime, and would need a "restore guide" API that replaces every row at once.
- **Undo on the server (an operation log per editing session).** It would survive reloads, but it duplicates what the
  version history of EDT-12 will keep, and needs a session concept the API does not have.
- **Recording every keystroke in the global history.** Text boxes already undo typing; one action per visit to a
  field is what people expect from "Undo" once they have left it.

## Amendment (2026-12-09): the status and screenshots are undone; shortcuts for the focused row

**The guide's status is undone.** Changing it in the editor is an action ("Change the status to Published"); undo
saves the status from before, redo the one after. Undo cannot take back what publishing did to the screenshots: the
blurs it drew into them stay drawn in (ADR 0043). In a folder that requires approvals (COL-04) only a review sets
"In review" or "Published", so a change away from one of them is not recorded. Finishing a review is still not undone.

**Replacing or removing a screenshot is undone, within the hour.** The editor never sends a stored file's key: the
server cannot trust one from the browser (keys are content addresses, ADR 0027, so a key would reach any picture
stored in the server). Instead, the answer to a replace or a remove carries `imageUndo`, a token sealed with Data
Protection. It holds the screenshot the step had (its key, size, layers and review state), the guide and step it was
taken from, and the time. Undo sends it back to `POST …/steps/{stepId}/image/restore`, which:

- refuses a token that was not sealed by this server, was made for another step or guide, or is older than an hour
  (the same window as restoring a deleted step);
- refuses a screenshot whose file is no longer stored, or that a version of the guide marks as redacted (blurs were
  drawn into it since, ADR 0043): it must not come back unblurred;
- puts the screenshot back with its layers and its review: blurs in review keep their review time, and are drawn in
  at once if that time has passed. The original kept for Owners and Admins does not come back;
- answers with a token for the screenshot it replaced, which is the redo.

Files stay long enough for this: the clean-up deletes a file only a day after nothing shows it (ADR 0027), and the
token lasts an hour. No column or table was added. Removing a screenshot no longer asks first; the toast offers Undo,
as it does for a delete. Pasting an image on a step that has a screenshot replaces it (EDT-10), with the same undo.

**Shortcuts for the focused row (EDT-13).** When a step, heading or callout has the focus, but not its text, single
letters act on that row: `N` adds a step below, `H` a heading, `C` a callout, `I` inserts steps from another guide,
`D` duplicates, `Delete` or `Backspace` deletes (undo brings it back), `M` merges with the next step, `S` splits it,
`E` edits the image, `R` replaces the screenshot with a file, `T` takes one with screen sharing and `X` asks the
extension. `Ctrl+Shift+Enter` (`⌘` on a Mac) publishes the guide after a question, or opens the review dialog in a
folder that requires approvals. The letters are the same in every language (on another keyboard layout, the key in
that place works too). WCAG 2.1.4 allows single-letter shortcuts that work only while their part of the page has the
focus: these never work in a text box, a list, a dialog or a side panel, where screen readers and the browser use the
keys. The `?` list shows them all, and the menu items say their key (`aria-keyshortcuts`).

## Amendment (2026-12-10): a key for each image editor tool

The third check of the brief found that the image editor's tools had buttons but no keys. In the image editor, `A`,
`R`, `O`, `L`, `T`, `N` and `S` add an arrow, a rectangle, an ellipse, a line, a text label, a numbered badge and a
spotlight, in the middle and selected, so the arrow keys place them; `P` starts or stops freehand drawing, `B` adds a
blur, `H` shows or hides the highlight and `C` turns cropping on or off. Like the editor's single keys they work only
outside text boxes and without a modifier (WCAG 2.1.4), each button names its key in `aria-keyshortcuts`, and the
list behind `?` shows them.
