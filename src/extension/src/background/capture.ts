import type { TabMeasurement } from './frames';
import type { RecordingRules } from './policy';
import { isRecordable } from './sites';

/** The recorded tab a screenshot is for, the window it is in, and the rules of the recording (ADR 0047). */
export interface CaptureTarget {
  tabId: number;
  windowId: number;
  rules?: RecordingRules;
}

/** Takes a screenshot of the target tab as a PNG data URL, or rejects when it cannot (see {@link guardedCapture}). */
export type CaptureFn = (target: CaptureTarget) => Promise<string>;

/** The parts of the tabs and windows APIs a capture needs (chrome.* in the extension, fakes in tests). */
export interface CaptureApi {
  getTab(tabId: number): Promise<{ active: boolean; windowId: number; url?: string }>;
  getWindow(windowId: number): Promise<{ state?: string }>;
  captureVisibleTab(windowId: number): Promise<string>;
  /**
   * CAP-13: asks the recorder in the tab to hide everything Nabu shows in the page (the countdown, the recording
   * indicator) and resolves once a frame without it has been painted. Rejects when the page does not answer.
   */
  conceal(tabId: number): Promise<void>;
  /** CAP-13: the screenshot is taken; the page shows the indicator again. */
  reveal(tabId: number): void;
  /**
   * PRV-04, PRV-05, CAP-14 and CAP-16: what must be blurred in a screenshot of the tab, in the top page's coordinates;
   * `'none'` when nothing needs checking (no selector rules, no strict mode, no frame Nabu may not record), undefined
   * when the page could not be checked.
   */
  measure?(target: CaptureTarget): Promise<TabMeasurement | 'none' | undefined>;
  /** PRV-04 and PRV-05: draws the blurs over the screenshot, on this computer (see redactScreenshot). */
  redact?(image: string, measurement: TabMeasurement): Promise<string>;
}

/**
 * Why a screenshot was not taken: nothing was being recorded, the recorded tab was not on screen, or its page could not
 * be recorded safely.
 */
export type SkipReason = 'not-recording' | 'not-showing' | 'not-recorded' | 'minimised' | 'not-measured' | 'not-blurred';

/**
 * The recorded tab was not the one on screen (or its page could not be checked or blurred), so no screenshot was
 * taken. Never shown to a person: the step is kept without a picture, and a screenshot taken on request says why in
 * the recorder's own words. So it carries a reason, not text (L10N-01).
 */
export class CaptureSkipped extends Error {
  constructor(readonly reason: SkipReason) {
    super(reason);
  }
}

/**
 * PRV-01: captureVisibleTab takes whatever tab is in front of the window, which is not always the recorded one (the
 * person may have switched tabs, or the step arrived after they did). A screenshot is taken only while the recorded
 * tab is the active tab of a window that is not minimised, and shows a page Nabu may record (never the extension's own
 * pages or a protected one, see {@link isRecordable}), checked before and again after the capture, so a step never
 * carries a picture of another tab. The step is kept without a screenshot otherwise.
 *
 * CAP-13: the page's recorder hides Nabu's countdown and indicator first and confirms a frame without them was
 * painted, so they are never in a screenshot. A page whose recorder does not confirm it is not captured.
 *
 * PRV-04, PRV-05, CAP-14 and CAP-16 (ADR 0047): what must be blurred (the elements of selector rules, in strict mode
 * sensitive text, and frames Nabu may not record) is measured just before and just after the capture, and both sets
 * of boxes are blurred over the image here, so only the blurred image ever leaves this function: the capture queue,
 * IndexedDB and the server never see the pixels under them. A page that could not be checked is not captured.
 */
export function guardedCapture(api: CaptureApi): CaptureFn {
  async function ensureShowing({ tabId, windowId, rules }: CaptureTarget): Promise<void> {
    const tab = await api.getTab(tabId);
    if (!tab.active || tab.windowId !== windowId) {
      throw new CaptureSkipped('not-showing');
    }

    if (!isRecordable(tab.url, rules?.sites)) {
      throw new CaptureSkipped('not-recorded');
    }

    const window = await api.getWindow(windowId);
    if (window.state === 'minimized') {
      throw new CaptureSkipped('minimised');
    }
  }

  async function measure(target: CaptureTarget): Promise<TabMeasurement | 'none'> {
    const measurement = api.measure ? await api.measure(target).catch(() => undefined) : 'none';
    if (measurement === undefined) {
      throw new CaptureSkipped('not-measured');
    }

    return measurement;
  }

  return async (target) => {
    await ensureShowing(target);
    try {
      await api.conceal(target.tabId);
    } catch {
      // Not CaptureSkipped: a page swapping for the next one cannot answer, and the newest screenshot of the same page
      // (taken with the overlay hidden too) may stand in. Never shown to a person, like CaptureSkipped.
      api.reveal(target.tabId);
      throw new Error('The page did not hide the recording indicator.');
    }

    try {
      const before = await measure(target);
      const image = await api.captureVisibleTab(target.windowId);
      await ensureShowing(target);
      const after = await measure(target);
      const measured = [before, after].filter((m): m is TabMeasurement => m !== 'none');
      const rects = measured.flatMap((m) => m.rects);
      if (rects.length === 0) {
        return image;
      }

      if (!api.redact) {
        throw new CaptureSkipped('not-blurred');
      }

      return await api.redact(image, { rects, viewport: measured.at(-1)!.viewport });
    } finally {
      api.reveal(target.tabId);
    }
  };
}

/**
 * Chrome lets an extension call captureVisibleTab about twice a second. Requests are queued so none is refused,
 * and a request within 300 ms of the previous one for the same tab shares its screenshot (a click and the change it
 * causes are one moment). Requests for different tabs never share one, and neither do requests either side of a
 * change of page (see {@link CaptureQueue.forget}).
 *
 * Chrome cannot take a screenshot while a tab is swapping one page for the next, which is just when a click that
 * submits a form or follows a link asks for one. A capture that fails that way gives the tab's newest screenshot
 * instead, but only one of the same page, taken since recording last started or resumed (see
 * {@link CaptureQueue.clear}): the page as it was a moment before the click. A capture refused because the
 * recorded tab was not showing ({@link CaptureSkipped}) never does.
 */
export class CaptureQueue {
  private tail: Promise<unknown> = Promise.resolve();
  private nextAllowed = 0;
  private last: { tabId: number; requestedAt: number; result: Promise<string> } | undefined;
  /** How many times the page in each tab has changed. */
  private readonly pages = new Map<number, number>();
  /** Moves on at every {@link clear}: nothing captured before it is shared or kept after it. */
  private epoch = 0;
  /** Each tab's newest screenshot and the page it shows, in this epoch. */
  private readonly kept = new Map<number, { page: number; image: string }>();

  constructor(
    private readonly capture: CaptureFn,
    private readonly now: () => number = () => Date.now(),
    private readonly sleep: (ms: number) => Promise<void> = (ms) => new Promise((resolve) => setTimeout(resolve, ms)),
    private readonly minIntervalMs = 550,
    private readonly shareWithinMs = 300,
  ) {}

  /** The page in a tab changed (a load or a route change): its next request takes a new screenshot. */
  forget(tabId: number): void {
    this.pages.set(tabId, this.page(tabId) + 1);
    if (this.last?.tabId === tabId) {
      this.last = undefined;
    }
  }

  /**
   * Recording started, paused, resumed or ended: no screenshot taken before now is shared with a later request or
   * given in place of one that failed. (Screenshots are asked for before the recorder knows whether it is paused.)
   */
  clear(): void {
    this.epoch += 1;
    this.last = undefined;
    this.kept.clear();
  }

  /**
   * A screenshot of the target tab. With `fresh` (CAP-12, a screenshot the person asked for) it is taken now: it is
   * never shared with an earlier request, and a capture that fails gives nothing in its place.
   */
  request(target: CaptureTarget, options: { fresh?: boolean } = {}): Promise<string> {
    const requestedAt = this.now();
    if (!options.fresh && this.last && this.last.tabId === target.tabId && requestedAt - this.last.requestedAt <= this.shareWithinMs) {
      return this.last.result;
    }

    const page = this.page(target.tabId);
    const epoch = this.epoch;
    const current = () => this.epoch === epoch && this.page(target.tabId) === page;
    const result = this.tail.then(async () => {
      const wait = this.nextAllowed - this.now();
      if (wait > 0) {
        await this.sleep(wait);
      }

      try {
        const image = await this.capture(target);
        if (current()) {
          this.kept.set(target.tabId, { page, image });
        }

        return image;
      } catch (error) {
        const kept = this.kept.get(target.tabId);
        if (!options.fresh && !(error instanceof CaptureSkipped) && kept?.page === page && this.epoch === epoch) {
          return kept.image;
        }

        throw error;
      } finally {
        this.nextAllowed = this.now() + this.minIntervalMs;
      }
    });
    this.tail = result.catch(() => undefined);
    this.last = { tabId: target.tabId, requestedAt, result };
    return result;
  }

  private page(tabId: number): number {
    return this.pages.get(tabId) ?? 0;
  }
}

/** Converts a data URL from captureVisibleTab into a Blob. */
export async function dataUrlToBlob(dataUrl: string): Promise<Blob> {
  const response = await fetch(dataUrl);
  return response.blob();
}
