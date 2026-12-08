// @vitest-environment node
// The service worker has no DOM: test it with the platform fetch, FormData and Blob.
import { describe as group, expect, it } from 'vitest';
import { CaptureQueue, CaptureSkipped, guardedCapture, type CaptureApi, type CaptureTarget } from '../../src/background/capture';
import type { TabMeasurement } from '../../src/background/frames';
import { DEFAULT_DETECTION } from '../../src/shared/detectors';

const tab1: CaptureTarget = { tabId: 1, windowId: 10 };
const tab2: CaptureTarget = { tabId: 2, windowId: 10 };
const otherWindow: CaptureTarget = { tabId: 3, windowId: 20 };

function setup() {
  let now = 0;
  const calls: { target: CaptureTarget; at: number }[] = [];
  const sleeps: number[] = [];
  const queue = new CaptureQueue(
    async (target) => {
      calls.push({ target, at: now });
      return `data:image/png;base64,${calls.length}`;
    },
    () => now,
    async (ms) => {
      sleeps.push(ms);
      now += ms;
    },
  );
  return { queue, calls, sleeps, advance: (ms: number) => (now += ms) };
}

group('CaptureQueue (CAP-02)', () => {
  it('shares one screenshot between requests within 300 ms for the same tab', async () => {
    const t = setup();
    const a = t.queue.request(tab1);
    t.advance(200);
    const b = t.queue.request(tab1);
    expect(await a).toBe(await b);
    expect(t.calls).toHaveLength(1);
  });

  it('takes a new screenshot after 300 ms, no sooner than Chrome allows', async () => {
    const t = setup();
    await t.queue.request(tab1);
    t.advance(350);
    const second = await t.queue.request(tab1);
    expect(second).toBe('data:image/png;base64,2');
    expect(t.sleeps).toEqual([200]);
    expect(t.calls[1]!.at - t.calls[0]!.at).toBeGreaterThanOrEqual(550);
  });

  it('never shares a screenshot between tabs, even in the same window', async () => {
    const t = setup();
    const [a, b, c] = await Promise.all([t.queue.request(tab1), t.queue.request(tab2), t.queue.request(otherWindow)]);
    expect(new Set([a, b, c]).size).toBe(3);
    expect(t.calls.map((c) => c.target.tabId)).toEqual([1, 2, 3]);
  });

  it('takes a new screenshot after the page in the tab changed, however soon', async () => {
    const t = setup();
    const before = t.queue.request(tab1);
    t.advance(100);
    t.queue.forget(tab2.tabId);
    expect(t.queue.request(tab1)).toBe(before);
    t.queue.forget(tab1.tabId);
    const after = t.queue.request(tab1);
    expect(await after).not.toBe(await before);
  });

  it('keeps going after a failed capture', async () => {
    let fail = true;
    let now = 0;
    const queue = new CaptureQueue(async () => {
      if (fail) {
        fail = false;
        throw new Error('hidden');
      }

      return 'ok';
    }, () => now, async (ms) => void (now += ms));
    await expect(queue.request(tab1)).rejects.toThrow('hidden');
    now += 1000;
    expect(await queue.request(tab1)).toBe('ok');
  });
});

group('CaptureQueue when Chrome cannot take the screenshot (CAP-02)', () => {
  /** A queue whose captures fail while `failWith` is set, and which takes `during` while capturing. */
  function failing() {
    let now = 0;
    let shots = 0;
    const state: { failWith?: Error; during?: () => void } = {};
    const queue = new CaptureQueue(async ({ tabId }) => {
      state.during?.();
      if (state.failWith) {
        throw state.failWith;
      }

      return `shot-${++shots}-tab-${tabId}`;
    }, () => now, async (ms) => void (now += ms));
    return { queue, state, advance: (ms: number) => (now += ms) };
  }

  const invisible = new Error('Failed to capture tab: view is invisible');

  it('gives the newest screenshot of the same page, as it was a moment before', async () => {
    const t = failing();
    expect(await t.queue.request(tab1)).toBe('shot-1-tab-1');
    t.advance(1000);
    expect(await t.queue.request(tab1)).toBe('shot-2-tab-1');
    t.advance(1000);
    t.state.failWith = invisible;
    expect(await t.queue.request(tab1)).toBe('shot-2-tab-1');
  });

  it('gives one of the page the request was for, even when the page changes while the capture fails', async () => {
    const t = failing();
    await t.queue.request(tab1);
    t.advance(1000);
    t.state.failWith = invisible;
    t.state.during = () => t.queue.forget(tab1.tabId);
    expect(await t.queue.request(tab1)).toBe('shot-1-tab-1');
  });

  it('never gives a screenshot of another page', async () => {
    const t = failing();
    await t.queue.request(tab1);
    t.queue.forget(tab1.tabId);
    t.advance(1000);
    t.state.failWith = invisible;
    await expect(t.queue.request(tab1)).rejects.toBe(invisible);
  });

  it('never keeps one taken while the page was changing', async () => {
    const t = failing();
    t.state.during = () => t.queue.forget(tab1.tabId);
    expect(await t.queue.request(tab1)).toBe('shot-1-tab-1');
    t.advance(1000);
    t.state.during = undefined;
    t.state.failWith = invisible;
    await expect(t.queue.request(tab1)).rejects.toBe(invisible);
  });

  it('never gives a screenshot of another tab', async () => {
    const t = failing();
    await t.queue.request(tab2);
    t.advance(1000);
    t.state.failWith = invisible;
    await expect(t.queue.request(tab1)).rejects.toBe(invisible);
  });

  it('gives nothing when the recorded tab was not showing', async () => {
    const t = failing();
    await t.queue.request(tab1);
    t.advance(1000);
    const skipped = new CaptureSkipped('The recorded tab is not the one showing.');
    t.state.failWith = skipped;
    await expect(t.queue.request(tab1)).rejects.toBe(skipped);
  });

  it('neither shares nor gives a screenshot taken before it was cleared', async () => {
    const t = failing();
    const before = await t.queue.request(tab1);
    t.queue.clear();
    const after = await t.queue.request(tab1);
    expect(after).not.toBe(before);
    t.queue.clear();
    t.advance(1000);
    t.state.failWith = invisible;
    await expect(t.queue.request(tab1)).rejects.toBe(invisible);
  });

  it('keeps nothing from a capture that ends after it was cleared', async () => {
    const t = failing();
    t.state.during = () => t.queue.clear();
    await t.queue.request(tab1);
    t.advance(1000);
    t.state.during = undefined;
    t.state.failWith = invisible;
    await expect(t.queue.request(tab1)).rejects.toBe(invisible);
  });
});

group('guardedCapture (PRV-01, CAP-13)', () => {
  /**
   * A browser with tabs 1 and 2 in window 10; `active` is the tab in front, which `onCapture` may change. The page in
   * each tab is `urls[tab]`; `log` records the order of concealing, capturing and revealing.
   */
  function browser(options: { active: number; state?: string; onCapture?: (b: { active: number }) => void; urls?: Record<number, string>; conceal?: () => Promise<void> }) {
    const state = { active: options.active };
    const captured: number[] = [];
    const log: string[] = [];
    const api: CaptureApi = {
      getTab: async (tabId) => ({ active: state.active === tabId, windowId: 10, url: options.urls?.[tabId] ?? `https://app.example.com/${tabId}` }),
      getWindow: async () => ({ state: options.state ?? 'normal' }),
      captureVisibleTab: async (windowId) => {
        captured.push(windowId);
        log.push('capture');
        const shot = `picture of tab ${state.active}`;
        options.onCapture?.(state);
        return shot;
      },
      conceal: async (tabId) => {
        log.push(`conceal ${tabId}`);
        await options.conceal?.();
      },
      reveal: (tabId) => void log.push(`reveal ${tabId}`),
    };
    return { capture: guardedCapture(api), captured, log };
  }

  it('takes the screenshot while the recorded tab is the one showing', async () => {
    const b = browser({ active: 1 });
    expect(await b.capture(tab1)).toBe('picture of tab 1');
    expect(b.captured).toEqual([10]);
  });

  it('hides the countdown and indicator in the page first, and shows them again after', async () => {
    const b = browser({ active: 1 });
    await b.capture(tab1);
    expect(b.log).toEqual(['conceal 1', 'capture', 'reveal 1']);
  });

  it('takes nothing when the page does not confirm the indicator is hidden', async () => {
    const b = browser({ active: 1, conceal: () => Promise.reject(new Error('Could not establish connection. Receiving end does not exist.')) });
    await expect(b.capture(tab1)).rejects.toThrow(/did not hide/);
    expect(b.captured).toEqual([]);
    expect(b.log).toEqual(['conceal 1', 'reveal 1']);
  });

  it('shows the indicator again when the capture fails', async () => {
    const b = browser({ active: 1, onCapture: (s) => void (s.active = 2) });
    await expect(b.capture(tab1)).rejects.toBeInstanceOf(CaptureSkipped);
    expect(b.log.at(-1)).toBe('reveal 1');
  });

  it('takes nothing while another tab is in front', async () => {
    const b = browser({ active: 2 });
    await expect(b.capture(tab1)).rejects.toBeInstanceOf(CaptureSkipped);
    expect(b.captured).toEqual([]);
  });

  it.each([
    ['chrome-extension://abcdefghijklmnop/popup/popup.html'],
    ['chrome://extensions/'],
    ['https://chromewebstore.google.com/'.replace('https', 'about')],
  ])('never takes a screenshot of a page Nabu does not record (%s)', async (url) => {
    const b = browser({ active: 1, urls: { 1: url } });
    await expect(b.capture(tab1)).rejects.toBeInstanceOf(CaptureSkipped);
    expect(b.captured).toEqual([]);
    expect(b.log).toEqual([]);
  });

  it('throws the screenshot away when the person switched tabs during the capture', async () => {
    const b = browser({ active: 1, onCapture: (s) => void (s.active = 2) });
    await expect(b.capture(tab1)).rejects.toBeInstanceOf(CaptureSkipped);
  });

  it('takes nothing from a minimised window', async () => {
    const b = browser({ active: 1, state: 'minimized' });
    await expect(b.capture(tab1)).rejects.toBeInstanceOf(CaptureSkipped);
    expect(b.captured).toEqual([]);
  });

  it('takes nothing when the tab moved to another window', async () => {
    const b = browser({ active: 3 });
    await expect(b.capture(otherWindow)).rejects.toBeInstanceOf(CaptureSkipped);
  });
});

group('guardedCapture with blurs and site lists (PRV-04, PRV-05, CAP-16)', () => {
  const viewport = { width: 1280, height: 800 };
  const rules = { sites: { blocked: ['*.bank.example'], allowed: [] }, strict: true, selectors: ['#iban'], detection: DEFAULT_DETECTION };

  function browser(measurements: (TabMeasurement | 'none' | undefined)[], url = 'https://app.example.com/1') {
    const log: string[] = [];
    const api: CaptureApi = {
      getTab: async () => ({ active: true, windowId: 10, url }),
      getWindow: async () => ({ state: 'normal' }),
      captureVisibleTab: async () => (log.push('capture'), 'raw picture'),
      conceal: async () => void log.push('conceal'),
      reveal: () => void log.push('reveal'),
      measure: async (target) => (log.push(`measure ${target.rules?.strict ? 'strict' : 'plain'}`), measurements.shift()),
      redact: async (image, measurement) => (log.push(`redact ${measurement.rects.length}`), `blurred ${image}`),
    };
    return { capture: guardedCapture(api), log };
  }

  it('measures just before and just after the capture, and only the blurred picture leaves', async () => {
    const b = browser([{ rects: [{ x: 1, y: 2, width: 3, height: 4 }], viewport }, { rects: [{ x: 5, y: 6, width: 7, height: 8 }], viewport }]);
    expect(await b.capture({ ...tab1, rules })).toBe('blurred raw picture');
    expect(b.log).toEqual(['conceal', 'measure strict', 'capture', 'measure strict', 'redact 2', 'reveal']);
  });

  it('keeps the picture as it is when there is nothing to blur', async () => {
    const b = browser(['none', { rects: [], viewport }]);
    expect(await b.capture({ ...tab1, rules })).toBe('raw picture');
  });

  it('takes nothing when the page could not be checked', async () => {
    const b = browser([undefined]);
    await expect(b.capture({ ...tab1, rules })).rejects.toBeInstanceOf(CaptureSkipped);
    expect(b.log).toEqual(['conceal', 'measure strict', 'reveal']);
  });

  it('never takes a screenshot of a blocked site', async () => {
    const b = browser([], 'https://online.bank.example/accounts');
    await expect(b.capture({ ...tab1, rules })).rejects.toBeInstanceOf(CaptureSkipped);
    expect(b.log).toEqual([]);
  });
});
