// @vitest-environment node
import { readFileSync } from 'node:fs';
import { beforeEach, describe as group, expect, it } from 'vitest';
import type { RecordingStatus } from '../../src/shared/protocol';
import { runShortcut, type ShortcutContext, type ShortcutRecorder } from '../../src/background/shortcuts';

/** CAP-12 and CAP-17: what each hotkey does, in every browser. */
let calls: string[];
let current: RecordingStatus | undefined;
let access: boolean;
let failing: string | undefined;

const recorder: ShortcutRecorder = {
  status: async () => current,
  start: async (tabId, options) => void calls.push(`start ${tabId} countdown=${options.countdown === true}`),
  cancelCountdown: async () => void calls.push('cancelCountdown'),
  stop: async () => {
    calls.push('stop');
    return true;
  },
  takeScreenshot: async () => {
    if (failing === 'takeScreenshot') {
      throw new Error('Nothing is being recorded.');
    }

    calls.push('takeScreenshot');
  },
  deleteLast: async () => void calls.push('deleteLast'),
};

const context = (): ShortcutContext => ({
  recorder,
  mayRecordPages: async () => access,
  openPopup: async () => void calls.push('openPopup'),
});

beforeEach(() => {
  calls = [];
  current = undefined;
  access = true;
  failing = undefined;
});

group('runShortcut', () => {
  it('starts recording the tab in front with the countdown (CAP-13) when nothing is recording', async () => {
    await runShortcut('toggle-recording', 7, context());
    expect(calls).toEqual(['start 7 countdown=true']);
  });

  it('cancels a countdown, and stops a recording or a paused one', async () => {
    current = { phase: 'countdown', steps: 0 };
    await runShortcut('toggle-recording', 7, context());
    current = { phase: 'recording', steps: 3 };
    await runShortcut('toggle-recording', 7, context());
    current = { phase: 'paused', steps: 3 };
    await runShortcut('toggle-recording', 7, context());
    expect(calls).toEqual(['cancelCountdown', 'stop', 'stop']);
  });

  it('opens the popup to ask for access to the pages before the first recording, and when there is no tab', async () => {
    access = false;
    await runShortcut('toggle-recording', 7, context());
    access = true;
    await runShortcut('toggle-recording', undefined, context());
    expect(calls).toEqual(['openPopup', 'openPopup']);
  });

  it('takes a screenshot step and deletes the last step', async () => {
    await runShortcut('take-screenshot', 7, context());
    await runShortcut('delete-last-step', 7, context());
    expect(calls).toEqual(['takeScreenshot', 'deleteLast']);
  });

  it('opens the popup to say why when the recorder refuses', async () => {
    failing = 'takeScreenshot';
    await runShortcut('take-screenshot', 7, context());
    expect(calls).toEqual(['openPopup']);
  });

  it('handles every hotkey the manifest declares', async () => {
    const build = readFileSync(new URL('../../scripts/build.mjs', import.meta.url), 'utf8');
    const declared = [...build.slice(build.indexOf('commands: {')).matchAll(/'([a-z-]+)': \{ suggested_key/g)].map((m) => m[1] ?? '');
    expect(declared).toEqual(['toggle-recording', 'take-screenshot', 'delete-last-step']);
    for (const name of declared) {
      calls = [];
      current = { phase: 'recording', steps: 1 };
      await runShortcut(name, 7, context());
      expect(calls, name).toHaveLength(1);
      expect(calls[0], name).not.toBe('openPopup');
    }
  });

  it('ignores a command it does not know', async () => {
    await runShortcut('something-else', 7, context());
    expect(calls).toEqual([]);
  });
});
