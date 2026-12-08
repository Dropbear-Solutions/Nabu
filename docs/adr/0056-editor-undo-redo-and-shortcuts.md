# 56. The editor's undo and redo, and its keyboard shortcuts

- Status: Accepted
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
- **Not undone:** the guide's status (publishing ends the review of the screenshots, ADR 0043), finishing the review,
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
