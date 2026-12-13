// @vitest-environment node
import { afterEach, beforeEach, describe as group, expect, it } from 'vitest';
import type { Auth } from '../../src/background/auth';
import { CaptureQueue } from '../../src/background/capture';
import { RecordingStore } from '../../src/background/db';
import { Recorder, type BrowserPort, type TabInfo } from '../../src/background/recorder';
import { Settings } from '../../src/background/settings';
import { words } from '../../src/shared/i18n';
import type { CapturedEvent, CapturedMessage, IndicatorMessage, RecordingStatus } from '../../src/shared/protocol';
import { MemoryStore } from '../helpers';

const ORIGIN = 'https://nabu.example.com';
const START = Date.parse('2026-12-06T10:00:00Z');

let name = 0;

async function setup(options: { signedIn?: boolean; server?: string | null; workspace?: string | null } = {}) {
  const store = await RecordingStore.open(indexedDB, `recorder-${++name}`);
  const local = new MemoryStore();
  const settings = new Settings(local);
  if (options.server !== null) {
    await settings.addServer(options.server ?? ORIGIN);
    if (options.workspace !== null) {
      await settings.setWorkspace(options.server ?? ORIGIN, options.workspace ?? 'w1');
    }
  }

  let now = START;
  let ids = 0;
  const tabs = new Map<number, TabInfo>([[1, { id: 1, windowId: 10, url: 'https://app.example.com/expenses', title: 'Expenses', status: 'complete' }]]);
  const active = new Map<number, number>([[10, 1]]);
  const injected: number[] = [];
  const detached: number[] = [];
  const indicated: [number, IndicatorMessage][] = [];
  const later: { ms: number; action: () => Promise<unknown> }[] = [];
  const stopped: string[] = [];
  let badges = 0;
  let shots = 0;
  let capturing = true;
  const browser: BrowserPort = {
    getTab: async (id) => tabs.get(id),
    activeTab: async (windowId) => tabs.get(active.get(windowId) ?? -1),
    inject: async (id) => {
      if (!tabs.get(id)?.url?.startsWith('http') || tabs.get(id)?.url?.includes('protected')) {
        throw new Error('Cannot access contents of the page');
      }

      injected.push(id);
    },
    detach: async (id) => void detached.push(id),
    indicate: async (id, message) => void indicated.push([id, message]),
    refreshBadge: async () => void badges++,
    toBlob: async (dataUrl) => new Blob([dataUrl], { type: 'image/png' }),
  };
  const captures = new CaptureQueue(async ({ tabId, windowId }) => {
    if (!capturing) {
      throw new Error('Failed to capture tab: view is invisible');
    }

    return `shot-${++shots}-tab-${tabId}-window-${windowId}`;
  }, () => now, async (ms) => void (now += ms));
  const auth = { isSignedIn: async () => options.signedIn ?? true } as unknown as Auth;
  const recorder = new Recorder(store, captures, browser, auth, settings, {
    now: () => now,
    later: (ms, action) => void later.push({ ms, action }),
    newId: () => `id-${++ids}`,
    onStopped: (id) => void stopped.push(id),
  });

  const message = (type: CapturedEvent['type'], extra: Partial<CapturedEvent> = {}, screenshot = type !== 'doubleClick'): CapturedMessage => ({
    kind: 'nabu/captured',
    screenshot,
    event: { type, timestamp: new Date(now).toISOString(), url: tabs.get(1)!.url!, title: 'Expenses', devicePixelRatio: 1, target: { tag: 'button', label: 'Save' }, ...extra },
  });

  return {
    store, settings, recorder, tabs, active, injected, detached, indicated, later, stopped, message,
    badges: () => badges,
    advance: (ms: number) => (now += ms),
    /** Chrome cannot take screenshots for a while, as when the page is being swapped for the next one. */
    canCapture: (yes: boolean) => (capturing = yes),
    events: async () => {
      const current = await store.active() ?? await store.current();
      return current ? store.events(current.id) : [];
    },
    /** Runs what the recorder asked to run later (the end of the countdown). */
    runLater: async () => {
      for (const { action } of later.splice(0)) {
        await action();
      }
    },
  };
}

let t: Awaited<ReturnType<typeof setup>>;

/** The status as the popup shows it: the last step's wording in words. */
function said(status: RecordingStatus | undefined): Record<string, unknown> | undefined {
  return status && { ...status, ...(status.lastAction === undefined ? {} : { lastAction: words(status.lastAction) }) };
}

beforeEach(async () => {
  t = await setup();
});

afterEach(() => {
  t.store.close();
});

group('starting (CAP-01, CAP-25)', () => {
  it('injects the recorder, shows the indicator and records where the process starts', async () => {
    await t.recorder.start(1);
    expect(t.injected).toEqual([1]);
    expect(t.badges()).toBeGreaterThan(0);
    const events = await t.events();
    expect(events).toHaveLength(1);
    expect(events[0]!.event).toMatchObject({ type: 'navigate', url: 'https://app.example.com/expenses', title: 'Expenses' });
    expect(events[0]!.image).toBeDefined();
    expect(said(await t.recorder.status())).toMatchObject({ phase: 'recording', steps: 1, lastAction: 'Go to Expenses' });
    expect(t.indicated.at(-1)).toEqual([1, { kind: 'nabu/indicator', phase: 'recording', steps: 1 }]);
  });

  it.each([
    [{ server: null }, /Choose your Nabu server/],
    [{ signedIn: false }, /Sign in/],
    [{ workspace: null }, /Choose a workspace/],
  ])('refuses to start when set up incompletely (%o)', async (options, message) => {
    t.store.close();
    t = await setup(options as Parameters<typeof setup>[0]);
    await expect(t.recorder.start(1)).rejects.toThrow(message);
    expect(await t.store.current()).toBeUndefined();
  });

  it('refuses pages that are not web pages', async () => {
    t.tabs.set(2, { id: 2, windowId: 10, url: 'chrome://settings/' });
    await expect(t.recorder.start(2)).rejects.toThrow(/http or https/);
  });

  it('refuses a second recording while one is being made, but not while others wait to upload (CAP-09)', async () => {
    await t.recorder.start(1);
    await expect(t.recorder.start(1)).rejects.toThrow(/already in progress/);
    await t.recorder.stop();
    await t.recorder.start(1);
    expect((await t.store.all()).map((r) => r.phase)).toEqual(['queued', 'recording']);
  });
});

group('the countdown (CAP-13)', () => {
  it('counts down in the page first and records nothing until it ends', async () => {
    await t.recorder.start(1, { countdown: true });
    expect(await t.recorder.status()).toMatchObject({ phase: 'countdown', steps: 0 });
    expect(t.indicated).toEqual([[1, { kind: 'nabu/indicator', phase: 'countdown', seconds: 3 }]]);
    expect(t.later.map((l) => l.ms)).toEqual([3000]);

    t.advance(1000);
    await t.recorder.onCaptured(t.message('click'), 1, 10);
    expect(await t.events()).toHaveLength(0);

    await t.runLater();
    expect(said(await t.recorder.status())).toMatchObject({ phase: 'recording', steps: 1, lastAction: 'Go to Expenses' });
    expect(t.indicated.at(-1)).toEqual([1, { kind: 'nabu/indicator', phase: 'recording', steps: 1 }]);
  });

  it('is cancelled with Esc in the page, which leaves nothing behind', async () => {
    await t.recorder.start(1, { countdown: true });
    await t.recorder.onOverlayAction({ kind: 'nabu/overlay-action', action: 'cancel-countdown' }, 1);
    expect(await t.store.all()).toEqual([]);
    expect(t.detached).toEqual([1]);

    // The timer still runs out, and changes nothing.
    await t.runLater();
    expect(await t.store.all()).toEqual([]);
  });

  it('starts recording after a service worker restart that cut the countdown short', async () => {
    await t.recorder.start(1, { countdown: true });
    t.later.length = 0;
    await t.recorder.resumePending();
    expect(await t.recorder.status()).toMatchObject({ phase: 'recording', steps: 1 });
  });

  it('stopping during the countdown is cancelling it', async () => {
    await t.recorder.start(1, { countdown: true });
    expect(await t.recorder.stop()).toBe(false);
    expect(await t.store.all()).toEqual([]);
  });
});

group('capturing (CAP-02 to CAP-06)', () => {
  it('records events from the recorded tab with a screenshot, each with the id it gets when captured', async () => {
    await t.recorder.start(1);
    t.advance(2000);
    await t.recorder.onCaptured(t.message('click'), 1, 10);
    t.advance(2000);
    await t.recorder.onCaptured(t.message('doubleClick'), 1, 10);
    const events = await t.events();
    expect(events.map((e) => [e.sequence, e.event.type, e.image !== undefined])).toEqual([[1, 'navigate', true], [2, 'click', true], [3, 'doubleClick', false]]);
    expect(events.map((e) => e.id)).toEqual(['id-2', 'id-3', 'id-4']);
  });

  it('ignores other tabs and anything while paused', async () => {
    await t.recorder.start(1);
    await t.recorder.onCaptured(t.message('click'), 99, 10);
    await t.recorder.pause();
    expect(t.indicated.at(-1)).toEqual([1, { kind: 'nabu/indicator', phase: 'paused', steps: 1 }]);
    await t.recorder.onCaptured(t.message('click'), 1, 10);
    expect(await t.events()).toHaveLength(1);
    await t.recorder.resume();
    t.advance(1000);
    await t.recorder.onCaptured(t.message('click'), 1, 10);
    expect(await t.events()).toHaveLength(2);
  });

  it('records a navigation a click or a key press caused without a screenshot, and a typed one with', async () => {
    await t.recorder.start(1);
    t.advance(2000);
    await t.recorder.onCaptured(t.message('click'), 1, 10);
    t.advance(500);
    t.tabs.set(1, { ...t.tabs.get(1)!, url: 'https://app.example.com/expenses/new', title: 'New expense', status: 'loading' });
    await t.recorder.onTabUpdated(1, { url: 'https://app.example.com/expenses/new', status: 'loading' }, t.tabs.get(1)!);
    await t.recorder.onTabUpdated(1, { status: 'complete' }, { ...t.tabs.get(1)!, status: 'complete' });
    await t.recorder.onCaptured(t.message('doubleClick'), 1, 10); // flushes the queue

    t.advance(20_000);
    await t.recorder.onCaptured(t.message('keyPress', { keys: { key: 'R', ctrl: true, alt: false, shift: false, meta: false } }), 1, 10);
    t.advance(300);
    t.tabs.set(1, { ...t.tabs.get(1)!, url: 'https://app.example.com/expenses/new?reloaded', status: 'loading' });
    await t.recorder.onTabUpdated(1, { url: 'https://app.example.com/expenses/new?reloaded', status: 'loading' }, t.tabs.get(1)!);
    await t.recorder.onTabUpdated(1, { status: 'complete' }, { ...t.tabs.get(1)!, status: 'complete' });
    await t.recorder.onCaptured(t.message('doubleClick'), 1, 10);

    t.advance(20_000);
    t.tabs.set(1, { ...t.tabs.get(1)!, url: 'https://app.example.com/reports', title: 'Reports', status: 'loading' });
    await t.recorder.onTabUpdated(1, { url: 'https://app.example.com/reports', status: 'loading' }, t.tabs.get(1)!);
    await t.recorder.onTabUpdated(1, { status: 'complete' }, { ...t.tabs.get(1)!, status: 'complete' });
    await t.recorder.onCaptured(t.message('doubleClick'), 1, 10);

    const navigations = (await t.events()).filter((e) => e.event.type === 'navigate').slice(1);
    expect(navigations.map((e) => [e.event.url, e.image !== undefined])).toEqual([
      ['https://app.example.com/expenses/new', false],
      ['https://app.example.com/expenses/new?reloaded', false],
      ['https://app.example.com/reports', true],
    ]);
    // The recorder is injected again into each new page, and shows the indicator there.
    expect(t.injected).toEqual([1, 1, 1, 1]);
    expect(t.indicated.filter(([, m]) => m.phase === 'recording').length).toBeGreaterThanOrEqual(4);
  });

  it('never gives a step a screenshot from before the page changed', async () => {
    await t.recorder.start(1);
    t.advance(2000);
    await t.recorder.onCaptured(t.message('click'), 1, 10);
    t.advance(100);
    t.tabs.set(1, { ...t.tabs.get(1)!, url: 'https://app.example.com/expenses/new', status: 'loading' });
    await t.recorder.onTabUpdated(1, { url: 'https://app.example.com/expenses/new', status: 'loading' }, t.tabs.get(1)!);
    await t.recorder.onTabUpdated(1, { status: 'complete' }, { ...t.tabs.get(1)!, status: 'complete' });
    t.advance(100);
    await t.recorder.onCaptured(t.message('click'), 1, 10);

    const clicks = (await t.events()).filter((e) => e.event.type === 'click');
    const shots = await Promise.all(clicks.map((e) => e.image!.text()));
    expect(shots).toHaveLength(2);
    expect(shots[0]).not.toBe(shots[1]);
  });

  it('gives a click Chrome could not capture the page as it was a moment before, never one from a pause', async () => {
    await t.recorder.start(1);
    t.advance(2000);
    await t.recorder.onCaptured(t.message('input'), 1, 10);
    t.advance(2000);
    t.canCapture(false);
    await t.recorder.onCaptured(t.message('click'), 1, 10);

    t.canCapture(true);
    await t.recorder.pause();
    t.advance(2000);
    await t.recorder.onCaptured(t.message('click'), 1, 10); // ignored, but its screenshot is taken
    await t.recorder.resume();
    t.advance(2000);
    t.canCapture(false);
    await t.recorder.onCaptured(t.message('click'), 1, 10);

    const events = await t.events();
    const shots = await Promise.all(events.map((e) => e.image?.text()));
    expect(events.map((e) => e.event.type)).toEqual(['navigate', 'input', 'click', 'click']);
    expect(shots).toEqual(['shot-1-tab-1-window-10', 'shot-2-tab-1-window-10', 'shot-2-tab-1-window-10', undefined]);
  });

  it('deletes the last step (CAP-17)', async () => {
    await t.recorder.start(1);
    t.advance(1000);
    await t.recorder.onCaptured(t.message('click', { target: { tag: 'button', label: 'Submit' } }), 1, 10);
    await t.recorder.deleteLast();
    expect(await t.events()).toHaveLength(1);
    expect(said(await t.recorder.status())).toMatchObject({ steps: 1, lastAction: 'Go to Expenses' });
    expect(t.indicated.at(-1)).toEqual([1, { kind: 'nabu/indicator', phase: 'recording', steps: 1 }]);
    // The next step continues the numbering: the order sent to the server keeps the gap.
    t.advance(1000);
    await t.recorder.onCaptured(t.message('click'), 1, 10);
    expect((await t.events()).map((e) => e.sequence)).toEqual([1, 3]);
  });

  it('takes a screenshot step on request (CAP-12)', async () => {
    await t.recorder.start(1);
    t.advance(1000);
    await t.recorder.takeScreenshot();
    const last = (await t.events()).at(-1)!;
    expect(last.event).toMatchObject({ type: 'screenshot', url: 'https://app.example.com/expenses', title: 'Expenses' });
    expect(await last.image!.text()).toBe('shot-2-tab-1-window-10');
    expect(said(await t.recorder.status())).toMatchObject({ steps: 2, lastAction: 'Screenshot of Expenses' });
  });

  it('records no screenshot step when there is nothing to capture, or while paused', async () => {
    await t.recorder.start(1);
    t.advance(1000);
    t.canCapture(false);
    await expect(t.recorder.takeScreenshot()).rejects.toThrow(/could not be captured/);
    await t.recorder.pause();
    await expect(t.recorder.takeScreenshot()).rejects.toThrow(/Resume/);
    expect(await t.events()).toHaveLength(1);
  });

  it('takes the indicator buttons from a recorded tab only (CAP-13)', async () => {
    await t.recorder.start(1);
    await t.recorder.onOverlayAction({ kind: 'nabu/overlay-action', action: 'pause' }, 2);
    expect(await t.recorder.status()).toMatchObject({ phase: 'recording' });
    await t.recorder.onOverlayAction({ kind: 'nabu/overlay-action', action: 'pause' }, 1);
    expect(await t.recorder.status()).toMatchObject({ phase: 'paused' });
    await t.recorder.onOverlayAction({ kind: 'nabu/overlay-action', action: 'stop' }, 1);
    expect(await t.recorder.status()).toBeUndefined();
    expect((await t.store.all())[0]).toMatchObject({ phase: 'queued' });
  });
});

group('tabs and windows (CAP-11)', () => {
  beforeEach(() => {
    t.tabs.set(2, { id: 2, windowId: 10, url: 'https://reports.example.com/q4', title: 'Q4 report', status: 'complete' });
  });

  it('follows the person to another tab, with a "Switch to tab" step showing it', async () => {
    await t.recorder.start(1);
    t.advance(2000);
    await t.recorder.onTabActivated(2);
    t.advance(2000);
    await t.recorder.onCaptured({ ...t.message('click'), event: { ...t.message('click').event, url: 'https://reports.example.com/q4' } }, 2, 10);

    const events = await t.events();
    expect(events.map((e) => [e.event.type, e.event.url])).toEqual([
      ['navigate', 'https://app.example.com/expenses'],
      ['switchTab', 'https://reports.example.com/q4'],
      ['click', 'https://reports.example.com/q4'],
    ]);
    expect(events[1]!.event.title).toBe('Q4 report');
    expect(await events[1]!.image!.text()).toBe('shot-2-tab-2-window-10');
    expect(t.injected).toEqual([1, 2]);
    expect(t.indicated.some(([tab, m]) => tab === 2 && m.phase === 'recording')).toBe(true);
    expect((await t.store.active())!.activeTabId).toBe(2);
  });

  it('follows the person to another window', async () => {
    t.tabs.set(3, { id: 3, windowId: 20, url: 'https://mail.example.com/', title: 'Inbox', status: 'complete' });
    t.active.set(20, 3);
    await t.recorder.start(1);
    t.advance(2000);
    await t.recorder.onWindowFocused(20);
    const last = (await t.events()).at(-1)!;
    expect(last.event).toMatchObject({ type: 'switchTab', url: 'https://mail.example.com/' });
    expect(await last.image!.text()).toBe('shot-2-tab-3-window-20');

    // Back to the first window, where the first tab is still in front.
    t.advance(2000);
    await t.recorder.onWindowFocused(10);
    expect((await t.events()).at(-1)!.event).toMatchObject({ type: 'switchTab', url: 'https://app.example.com/expenses' });
  });

  it.each([
    ['the extension\'s own pages', 'chrome-extension://abcdefghijklmnop/popup/popup.html'],
    ['the browser\'s pages', 'chrome://settings/'],
    ['protected sites', 'https://protected.example.com/'],
  ])('does not follow the person to %s, and captures nothing there', async (_, url) => {
    t.tabs.set(2, { id: 2, windowId: 10, url, title: 'Elsewhere', status: 'complete' });
    await t.recorder.start(1);
    t.advance(2000);
    await t.recorder.onTabActivated(2);
    expect(await t.events()).toHaveLength(1);
    expect(t.injected).toEqual([1]);
    expect((await t.store.active())!.activeTabId).toBe(1);

    // Coming back from there is not a switch either: the person never left the recorded tab as far as Nabu knows.
    await t.recorder.onTabActivated(1);
    expect(await t.events()).toHaveLength(1);
  });

  it('does not follow the person between private and normal windows', async () => {
    t.tabs.set(2, { ...t.tabs.get(2)!, incognito: true });
    await t.recorder.start(1);
    await t.recorder.onTabActivated(2);
    expect(await t.events()).toHaveLength(1);
  });

  it('does not count a tab the recorded page opened as a switch when the browser shows it at once', async () => {
    await t.recorder.start(1);
    t.advance(2000);
    await t.recorder.onCaptured(t.message('click'), 1, 10);
    await t.recorder.onTabCreated({ id: 2, openerTabId: 1 });
    t.advance(200);
    await t.recorder.onTabActivated(2);
    expect((await t.events()).map((e) => e.event.type)).toEqual(['navigate', 'click']);

    // Moving back and forth later is.
    t.advance(5000);
    await t.recorder.onTabActivated(1);
    t.advance(5000);
    await t.recorder.onTabActivated(2);
    expect((await t.events()).map((e) => e.event.type)).toEqual(['navigate', 'click', 'switchTab', 'switchTab']);
  });

  it('follows tabs opened from the recorded tab, and no others', async () => {
    await t.recorder.start(1);
    await t.recorder.onTabCreated({ id: 2, openerTabId: 1 });
    await t.recorder.onTabCreated({ id: 3, openerTabId: 42 });
    t.advance(1000);
    await t.recorder.onCaptured(t.message('click'), 2, 10);
    await t.recorder.onCaptured(t.message('click'), 3, 10);
    expect(await t.events()).toHaveLength(2);
  });

  it('follows the person while paused, without recording the switch', async () => {
    await t.recorder.start(1);
    await t.recorder.pause();
    await t.recorder.onTabActivated(2);
    expect(await t.events()).toHaveLength(1);
    expect((await t.store.active())!.activeTabId).toBe(2);
    expect(t.indicated.at(-1)).toEqual([2, { kind: 'nabu/indicator', phase: 'paused', steps: 1 }]);
  });

  it('forgets closed tabs', async () => {
    await t.recorder.start(1);
    await t.recorder.onTabActivated(2);
    await t.recorder.onTabRemoved(2);
    expect((await t.store.active())!.tabIds).toEqual([1]);
  });
});

group('stopping (CAP-08, CAP-09)', () => {
  it('stops listening and leaves the recording waiting to upload', async () => {
    await t.recorder.start(1);
    t.advance(1000);
    await t.recorder.onCaptured(t.message('click'), 1, 10);
    expect(await t.recorder.stop()).toBe(true);
    expect(t.detached).toEqual([1]);
    const waiting = (await t.store.all())[0]!;
    expect(waiting).toMatchObject({ phase: 'queued', attempts: 0, nextAttemptAt: START + 1000, stoppedAt: new Date(START + 1000).toISOString() });
    expect(t.stopped).toEqual([waiting.id]);
    expect(await t.recorder.status()).toBeUndefined();
  });

  it('discards the recording being made', async () => {
    await t.recorder.start(1);
    await t.recorder.discard();
    expect(await t.store.all()).toEqual([]);
    expect(t.detached).toEqual([1]);
  });
});
