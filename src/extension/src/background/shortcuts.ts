import type { RecordingStatus } from '../shared/protocol';

/** The hotkeys the extension declares (scripts/build.mjs, `commands`); the browser lets the person change the keys. */
export type ShortcutName = 'toggle-recording' | 'take-screenshot' | 'delete-last-step';

/** What a hotkey drives: the recorder (see {@link import('./recorder').Recorder}). */
export interface ShortcutRecorder {
  status(): Promise<RecordingStatus | undefined>;
  start(tabId: number, options: { countdown?: boolean }): Promise<void>;
  cancelCountdown(): Promise<void>;
  stop(): Promise<boolean>;
  takeScreenshot(): Promise<void>;
  deleteLast(): Promise<void>;
}

export interface ShortcutContext {
  recorder: ShortcutRecorder;
  /** Whether the person granted access to the pages to record (the first recording asks, from the popup). */
  mayRecordPages(): Promise<boolean>;
  /** Opens the popup, where the browser allows it, to say what the hotkey could not do. */
  openPopup(): Promise<void>;
}

/**
 * CAP-12 and CAP-17: what a keyboard shortcut does. Start (with the countdown, CAP-13) or stop, Esc-free cancelling of a
 * countdown, a screenshot step, and deleting the last step. When one cannot be done (not set up, nothing recording, no
 * access to the pages yet), the popup opens to say why. The same code in Chrome, Edge and Firefox: the browsers'
 * own hotkeys cannot be pressed from an end-to-end test, which sends these commands' messages instead.
 */
export async function runShortcut(name: string, tabId: number | undefined, context: ShortcutContext): Promise<void> {
  const r = context.recorder;
  try {
    switch (name as ShortcutName) {
      case 'toggle-recording': {
        const current = await r.status();
        if (current?.phase === 'countdown') {
          await r.cancelCountdown();
        } else if (current) {
          await r.stop();
        } else if (tabId !== undefined && (await context.mayRecordPages())) {
          await r.start(tabId, { countdown: true });
        } else {
          // The first recording asks for access to the pages it records, which only the popup can do.
          await context.openPopup();
        }

        return;
      }
      case 'take-screenshot':
        await r.takeScreenshot();
        return;
      case 'delete-last-step':
        await r.deleteLast();
        return;
    }
  } catch {
    await context.openPopup();
  }
}
