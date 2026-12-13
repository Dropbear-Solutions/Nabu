// @vitest-environment node
import { afterEach, beforeEach, describe as group, expect, it } from 'vitest';
import type { Auth } from '../../src/background/auth';
import { CaptureQueue, type CaptureTarget } from '../../src/background/capture';
import { RecordingStore } from '../../src/background/db';
import type { FrameLevel } from '../../src/background/frames';
import { NO_RULES, type RecordingRules } from '../../src/background/policy';
import { Recorder, type BrowserPort, type TabInfo } from '../../src/background/recorder';
import { Settings } from '../../src/background/settings';
import { DEFAULT_DETECTION } from '../../src/shared/detectors';
import type { CapturedEvent, CapturedMessage } from '../../src/shared/protocol';
import { MemoryStore } from '../helpers';

/**
 * ADR 0046 and 0047 in the recorder: the site lists decide where it records (CAP-16), events from frames are placed in
 * the top page (CAP-14), strict mode masks what steps say before they are kept (PRV-04), and every screenshot is asked
 * for with the recording's rules, which the capture uses to blur.
 */
const ORIGIN = 'https://nabu.example.com';
const START = Date.parse('2026-12-07T10:00:00Z');
let name = 0;

async function setup(rules: RecordingRules) {
  const store = await RecordingStore.open(indexedDB, `recorder-rules-${++name}`);
  const settings = new Settings(new MemoryStore());
  await settings.addServer(ORIGIN);
  await settings.setWorkspace(ORIGIN, 'w1');
  const now = START;
  let ids = 0;
  const tabs = new Map<number, TabInfo>([
    [1, { id: 1, windowId: 10, url: 'https://app.example.com/expenses', title: 'Expenses', status: 'complete' }],
    [2, { id: 2, windowId: 10, url: 'https://online.bank.example/accounts', title: 'Bank', status: 'complete' }],
  ]);
  const injected: [number, RecordingRules | undefined][] = [];
  const injectedFrames: [number, number][] = [];
  const detached: number[] = [];
  const reconfigured: [number, RecordingRules][] = [];
  const indicated: number[] = [];
  const targets: CaptureTarget[] = [];
  const levels = new Map<number, FrameLevel[] | 'blocked'>();
  const following: boolean[] = [];
  const reach = new Map<string, 'recorded' | 'blocked' | 'unreached'>();
  const allowedFrames = new Set<string>(['1:0', '1:7']);
  const banners: [number, boolean][] = [];
  let current = rules;
  const browser: BrowserPort = {
    getTab: async (id) => tabs.get(id),
    activeTab: async () => tabs.get(1),
    inject: async (id, r) => void injected.push([id, r]),
    injectFrame: async (tabId, frameId) => void injectedFrames.push([tabId, frameId]),
    locateFrame: async (_tabId, frameId) => levels.get(frameId),
    reconfigure: async (id, r) => void reconfigured.push([id, r]),
    follow: async (on) => void following.push(on),
    frameRecordable: async (tabId, frameId) => allowedFrames.has(`${tabId}:${frameId}`),
    reachFrame: async (_tabId, _parent, entered) => reach.get(entered.url ?? '') ?? 'unreached',
    detach: async (id) => void detached.push(id),
    indicate: async (id) => void indicated.push(id),
    siteBanner: async (id, show) => void banners.push([id, show]),
    refreshBadge: async () => undefined,
    toBlob: async (dataUrl) => new Blob([dataUrl], { type: 'image/png' }),
  };
  const captures = new CaptureQueue(async (target) => (targets.push(target), `shot-${targets.length}`), () => now, async () => undefined);
  const auth = { isSignedIn: async () => true } as unknown as Auth;
  const refreshes: boolean[] = [];
  const recorder = new Recorder(store, captures, browser, auth, settings, {
    now: () => now,
    newId: () => `id-${++ids}`,
    later: () => undefined,
    rules: async (_origin, _workspace, { refresh }) => (refreshes.push(refresh), current),
  });
  const click = (extra: Partial<CapturedEvent> = {}): CapturedMessage => ({
    kind: 'nabu/captured',
    screenshot: true,
    event: { type: 'click', timestamp: new Date(now).toISOString(), url: 'https://pay.example/form', title: 'Pay', viewport: { width: 400, height: 300 }, devicePixelRatio: 1, target: { tag: 'button', label: 'Pay', selector: '#pay', boundingBox: { x: 10, y: 20, width: 80, height: 30 } }, ...extra },
  });
  return {
    store, recorder, tabs, injected, injectedFrames, detached, reconfigured, indicated, targets, levels, refreshes, click, following, reach, banners,
    setRules: (r: RecordingRules) => (current = r),
    events: async () => store.events((await store.active())!.id),
  };
}

let t: Awaited<ReturnType<typeof setup>>;
const blocked: RecordingRules = { ...NO_RULES, sites: { blocked: ['*.bank.example'], allowed: [] } };

afterEach(() => t.store.close());

group('site lists (CAP-16)', () => {
  beforeEach(async () => {
    t = await setup(blocked);
  });

  it('fetches the rules when recording starts, keeps them with the recording and injects with them', async () => {
    await t.recorder.start(1);
    expect(t.refreshes).toEqual([true]);
    expect((await t.store.active())!.rules).toEqual(blocked);
    expect(t.injected).toEqual([[1, blocked]]);
    expect(t.targets[0]!.rules).toEqual(blocked);
  });

  it('refuses to start on a blocked site, and says why', async () => {
    await expect(t.recorder.start(2)).rejects.toThrow(/does not record on this site/);
    expect(await t.store.active()).toBeUndefined();
    expect(t.injected).toEqual([]);
  });

  it('does not follow the person to a blocked site, and takes no screenshot there', async () => {
    await t.recorder.start(1);
    await t.recorder.onTabActivated(2);
    expect(t.injected.map(([id]) => id)).toEqual([1]);
    expect((await t.events()).map((e) => e.event.type)).toEqual(['navigate']);
  });

  it('leaves a tab that goes on to a blocked site', async () => {
    await t.recorder.start(1);
    await t.recorder.onTabUpdated(1, { url: 'https://online.bank.example/login', status: 'loading' }, { windowId: 10, url: 'https://online.bank.example/login', status: 'loading' });
    expect(t.detached).toEqual([1]);
  });

  it('follows the person’s new rules at once, in the pages already recorded too', async () => {
    await t.recorder.start(1);
    const stricter: RecordingRules = { ...blocked, sites: { blocked: ['*.bank.example', 'app.example.com'], allowed: [] }, selectors: ['#salary'] };
    t.setRules(stricter);
    t.indicated.length = 0;
    await t.recorder.refreshRules();
    expect((await t.store.active())!.rules!.sites.blocked).toContain('app.example.com');
    expect(t.refreshes).toEqual([true, false]);
    expect(t.reconfigured).toEqual([[1, stricter]]);
    expect(t.indicated).toEqual([1]);
  });

  it('records nothing more from a page whose site was blocked while recording', async () => {
    await t.recorder.start(1);
    await t.recorder.onCaptured(t.click({ url: 'https://app.example.com/expenses' }), 1, 10);
    t.setRules({ ...blocked, sites: { blocked: ['*.bank.example', 'app.example.com'], allowed: [] } });
    await t.recorder.refreshRules();
    await t.recorder.onCaptured(t.click({ url: 'https://app.example.com/expenses' }), 1, 10);
    expect((await t.events()).map((e) => e.event.type)).toEqual(['navigate', 'click']);
  });
});

group('pausing on a blocked site (CAP-16, ADR 0076)', () => {
  const bank = 'https://online.bank.example/login';
  const phase = async () => (await t.recorder.status())?.phase;
  /** Waits for what the recorder queued (a navigation it finishes once the page has loaded). */
  const settle = () => t.recorder.onTabRemoved(99);
  const goTo = async (tabId: number, url: string, title: string) => {
    t.tabs.set(tabId, { ...t.tabs.get(tabId)!, url, title, status: 'loading' });
    await t.recorder.onTabUpdated(tabId, { url, status: 'loading' }, t.tabs.get(tabId)!);
    t.tabs.set(tabId, { ...t.tabs.get(tabId)!, status: 'complete' });
    await t.recorder.onTabUpdated(tabId, { status: 'complete' }, t.tabs.get(tabId)!);
    await settle();
  };

  beforeEach(async () => {
    t = await setup(blocked);
    await t.recorder.start(1);
  });

  it('pauses by itself when the recorded tab goes on to a blocked site, says so in the page once it has loaded, and captures nothing there', async () => {
    t.tabs.set(1, { ...t.tabs.get(1)!, url: bank, title: 'Bank', status: 'loading' });
    await t.recorder.onTabUpdated(1, { url: bank, status: 'loading' }, t.tabs.get(1)!);
    expect(await t.recorder.status()).toMatchObject({ phase: 'paused', pausedOnSite: true });
    expect(t.banners).toEqual([]);

    await t.recorder.onTabUpdated(1, { status: 'complete' }, { ...t.tabs.get(1)!, status: 'complete' });
    expect(t.banners).toEqual([[1, true]]);
    await t.recorder.onCaptured(t.click({ url: bank }), 1, 10);
    await expect(t.recorder.takeScreenshot()).rejects.toThrow(/does not record on this site/);
    await settle();
    expect((await t.events()).map((e) => e.event.type)).toEqual(['navigate']);
    expect(t.targets).toHaveLength(1);
  });

  it('resumes by itself when the person leaves the blocked site, and records the page they go to', async () => {
    await goTo(1, bank, 'Bank');
    await goTo(1, 'https://app.example.com/reports', 'Reports');
    expect(await t.recorder.status()).toEqual({ phase: 'recording', steps: 2, lastAction: expect.objectContaining({ key: expect.any(String) }) });
    expect(t.banners).toEqual([[1, true], [1, false]]);
    expect((await t.events()).map((e) => [e.event.type, e.event.url])).toEqual([
      ['navigate', 'https://app.example.com/expenses'],
      ['navigate', 'https://app.example.com/reports'],
    ]);
  });

  it('pauses while the person is in a tab of a blocked site, and carries on in the next tab they go to', async () => {
    await t.recorder.onTabActivated(2);
    expect(await phase()).toBe('paused');
    expect(t.banners).toEqual([[2, true]]);
    await t.recorder.onCaptured(t.click({ url: 'https://app.example.com/expenses' }), 1, 10);

    t.tabs.set(3, { id: 3, windowId: 10, url: 'https://app.example.com/reports', title: 'Reports', status: 'complete' });
    await t.recorder.onTabActivated(3);
    expect(await phase()).toBe('recording');
    expect(t.banners).toEqual([[2, true], [2, false]]);
    expect(t.injected.map(([id]) => id)).toEqual([1, 3]);
    expect((await t.events()).map((e) => e.event.type)).toEqual(['navigate', 'switchTab']);
  });

  it('carries on when the person comes back to the tab they were recording', async () => {
    await t.recorder.onTabActivated(2);
    await t.recorder.onTabActivated(1);
    expect(await phase()).toBe('recording');
    await t.recorder.onCaptured(t.click({ url: 'https://app.example.com/expenses' }), 1, 10);
    expect((await t.events()).map((e) => e.event.type)).toEqual(['navigate', 'click']);
  });

  it('pauses again when the person goes back to the blocked site', async () => {
    await t.recorder.onTabActivated(2);
    t.tabs.set(3, { id: 3, windowId: 10, url: 'about:blank', status: 'complete' });
    await t.recorder.onTabActivated(3);
    expect(await phase()).toBe('recording');
    await t.recorder.onTabActivated(2);
    expect(await t.recorder.status()).toMatchObject({ phase: 'paused', pausedOnSite: true });
    expect(t.banners).toEqual([[2, true], [2, false], [2, true]]);
  });

  it('follows a blocked tab that goes on to a site Nabu may record', async () => {
    await t.recorder.onTabActivated(2);
    await goTo(2, 'https://app.example.com/reports', 'Reports');
    expect(await phase()).toBe('recording');
    expect(t.injected.map(([id]) => id)).toEqual([1, 2]);
    expect((await t.events()).map((e) => [e.event.type, e.event.url])).toEqual([
      ['navigate', 'https://app.example.com/expenses'],
      ['navigate', 'https://app.example.com/reports'],
    ]);
  });

  it('takes no screenshot while paused, for a click the page still reports', async () => {
    await t.recorder.pause();
    await t.recorder.onCaptured(t.click({ url: 'https://app.example.com/expenses' }), 1, 10);
    expect(t.targets).toHaveLength(1);
    await t.recorder.resume();
    await t.recorder.onCaptured(t.click({ url: 'https://app.example.com/expenses' }), 1, 10);
    expect(t.targets).toHaveLength(2);
  });

  it('leaves a pause the person chose as it is: no banner, and no resuming when they leave', async () => {
    await t.recorder.pause();
    await t.recorder.onTabActivated(2);
    await t.recorder.onTabActivated(1);
    expect(await t.recorder.status()).toEqual({ phase: 'paused', steps: 1, lastAction: expect.objectContaining({ key: expect.any(String) }) });
    expect(t.banners).toEqual([]);
  });

  it('says why Resume does nothing on the blocked site, and makes Pause there the person’s own', async () => {
    await t.recorder.onTabActivated(2);
    await expect(t.recorder.resume()).rejects.toThrow(/does not record on this site/);
    await t.recorder.pause();
    expect(t.banners).toEqual([[2, true], [2, false]]);
    await t.recorder.onTabActivated(1);
    expect(await phase()).toBe('paused');
    await t.recorder.resume();
    expect(await phase()).toBe('recording');
  });

  it('removes the banner when the recording stops on the blocked site', async () => {
    await t.recorder.onTabActivated(2);
    expect(await t.recorder.stop()).toBe(true);
    expect(t.banners).toEqual([[2, true], [2, false]]);
    expect((await t.store.waiting())[0]!.pausedOnSite).toBeUndefined();
  });

  it('pauses when new rules block the page the person is on, and resumes when the rules allow it again', async () => {
    t.setRules({ ...blocked, sites: { blocked: ['*.bank.example', 'app.example.com'], allowed: [] } });
    await t.recorder.refreshRules();
    expect(await t.recorder.status()).toMatchObject({ phase: 'paused', pausedOnSite: true });
    expect(t.banners).toEqual([[1, true]]);

    t.setRules(blocked);
    await t.recorder.refreshRules();
    expect(await phase()).toBe('recording');
    expect(t.banners).toEqual([[1, true], [1, false]]);
  });
});

group('frames (CAP-14)', () => {
  beforeEach(async () => {
    t = await setup(NO_RULES);
    await t.recorder.start(1);
  });

  it('places an event from a frame in the top page', async () => {
    t.levels.set(7, [{ box: { x: 100, y: 200, width: 400, height: 300 }, parentViewport: { width: 1280, height: 800 }, selector: '#checkout' }]);
    await t.recorder.onCaptured(t.click(), 1, 10, 7);
    const event = (await t.events()).at(-1)!.event;
    expect(event).toMatchObject({ url: 'https://app.example.com/expenses', title: 'Expenses', viewport: { width: 1280, height: 800 } });
    expect(event.target).toMatchObject({ selector: '#checkout >>> #pay', boundingBox: { x: 110, y: 220, width: 80, height: 30 } });
  });

  it('keeps a step from a frame it cannot place, without a box or a selector', async () => {
    await t.recorder.onCaptured(t.click(), 1, 10, 8);
    const target = (await t.events()).at(-1)!.event.target!;
    expect(target).not.toHaveProperty('boundingBox');
    expect(target).not.toHaveProperty('selector');
    expect(target.label).toBe('Pay');
  });

  it('records nothing from a frame the rules do not allow', async () => {
    t.levels.set(9, 'blocked');
    await t.recorder.onCaptured(t.click(), 1, 10, 9);
    expect((await t.events()).map((e) => e.event.type)).toEqual(['navigate']);
  });

  it('has the browser load the recorder into every frame while recording, and stops it when recording ends (ADR 0076)', async () => {
    expect(t.following).toEqual([true]);
    await t.recorder.onCaptured(t.click({ url: 'https://app.example.com/expenses' }), 1, 10);
    await t.recorder.stop();
    expect(t.following).toEqual([true, false]);
    await t.recorder.resumePending();
    expect(t.following).toEqual([true, false, false]);
  });

  it('tells a recorder that loaded itself whether its frame is recorded, with the recording’s settings (ADR 0076)', async () => {
    expect(await t.recorder.frameHello(1, 7)).toEqual(NO_RULES);
    expect(await t.recorder.frameHello(1, 8)).toBeUndefined();
    expect(await t.recorder.frameHello(2, 0)).toBeUndefined();
    await t.recorder.discard();
    expect(await t.recorder.frameHello(1, 7)).toBeUndefined();
  });

  it('keeps a click into a frame the recorder could not reach, noted, and nothing for a recorded or blocked one (ADR 0076)', async () => {
    t.reach.set('https://pay.example/form', 'recorded');
    t.reach.set('https://ads.bank.example/', 'blocked');
    const entered = (url: string): CapturedMessage => t.click({
      url: 'https://app.example.com/expenses',
      target: { tag: 'iframe', label: 'Card details', selector: '#card', boundingBox: { x: 100, y: 200, width: 400, height: 300 } },
      enteredFrame: { frameId: 7, url },
    });
    await t.recorder.onCaptured(entered('https://pay.example/form'), 1, 10);
    await t.recorder.onCaptured(entered('https://ads.bank.example/'), 1, 10);
    await t.recorder.onCaptured(entered('https://cards.example/widget'), 1, 10);
    const events = (await t.events()).map((e) => e.event);
    expect(events.map((e) => e.type)).toEqual(['navigate', 'click']);
    expect(events[1]).toMatchObject({ frameNotReached: true, target: { tag: 'iframe', label: 'Card details', selector: '#card' } });
    expect(events[1]).not.toHaveProperty('enteredFrame');
  });

  it('runs the recorder in a frame that loads later, while recording', async () => {
    await t.recorder.onFrameLoaded(1, 7);
    await t.recorder.onFrameLoaded(1, 0);
    await t.recorder.onFrameLoaded(3, 7);
    expect(t.injectedFrames).toEqual([[1, 7]]);
  });
});

group('strict mode (PRV-04)', () => {
  it('masks sensitive text in what a step says before it is kept', async () => {
    t = await setup({ ...NO_RULES, strict: true, detection: DEFAULT_DETECTION });
    await t.recorder.start(1);
    await t.recorder.onCaptured(t.click({ type: 'input', value: 'anna@example.com', url: 'https://app.example.com/expenses', title: 'Expenses', target: { tag: 'input', label: 'Card 4111 1111 1111 1111' } }), 1, 10);
    const event = (await t.events()).at(-1)!.event;
    expect(event.value).toBe('••••••');
    expect(event.target!.label).toBe('Card ••••••');
    expect(JSON.stringify(await t.events())).not.toContain('anna@example.com');
  });

  it('keeps what a step says outside strict mode, for the server to mask', async () => {
    t = await setup(NO_RULES);
    await t.recorder.start(1);
    await t.recorder.onCaptured(t.click({ type: 'input', value: 'anna@example.com', url: 'https://app.example.com/expenses' }), 1, 10);
    expect((await t.events()).at(-1)!.event.value).toBe('anna@example.com');
  });
});
