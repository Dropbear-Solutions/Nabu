import type { CapturedEvent, CapturedMessage, IndicatorMessage, OverlayActionMessage, RecordingStatus } from '../shared/protocol';
import type { Auth } from './auth';
import { CaptureSkipped, type CaptureQueue, type CaptureTarget } from './capture';
import type { LocalRecording, RecordingStore } from './db';
import { describeAction } from './describe';
import { placeEvent, type FrameLevel } from './frames';
import { NO_RULES, maskEvent, type RecordingRules } from './policy';
import type { Settings } from './settings';
import { isRecordable } from './sites';

export { isWebPage } from './sites';

/** A browser tab as the recorder sees it. */
export interface TabInfo {
  id: number;
  windowId: number;
  url?: string;
  title?: string;
  status?: string;
  incognito?: boolean;
}

/** What the recorder needs from the browser; the service worker passes the real chrome APIs. */
export interface BrowserPort {
  getTab(tabId: number): Promise<TabInfo | undefined>;
  /** CAP-11: the tab in front in a window, when the window gets the focus. */
  activeTab(windowId: number): Promise<TabInfo | undefined>;
  /**
   * Injects the content script into a tab (it guards against running twice), with the recording's rules: into its page,
   * which must succeed, and every frame in it the rules allow (CAP-14, CAP-16).
   */
  inject(tabId: number, rules?: RecordingRules): Promise<void>;
  /** CAP-14: injects the content script into one frame that has just loaded, if the rules allow it. */
  injectFrame?(tabId: number, frameId: number, rules: RecordingRules): Promise<void>;
  /**
   * CAP-14: where a frame is in its tab: the frame elements around it, innermost first; `'blocked'` when the rules do
   * not allow it (or a frame around it); undefined when it cannot be placed.
   */
  locateFrame?(tabId: number, frameId: number, rules: RecordingRules): Promise<FrameLevel[] | 'blocked' | undefined>;
  /**
   * CAP-16 and PRV-05: the rules changed while recording. The recorder stops in every frame of the tab the new rules do
   * not allow, and runs with the new selector rules in every frame they do.
   */
  reconfigure?(tabId: number, rules: RecordingRules): Promise<void>;
  /** Tells the content script in every frame of a tab to stop listening and remove what it shows. */
  detach(tabId: number): Promise<void>;
  /**
   * CAP-14 (ADR 0076): while a recording runs (`on`), the browser loads the recorder into every frame of every tab as
   * the frame's document starts (all frames, and blob:, data: and about: frames through match_origin_as_fallback);
   * each asks whether it is being recorded (see {@link Recorder.frameHello}). Off when no recording runs.
   */
  follow?(on: boolean): Promise<void>;
  /** CAP-14 and CAP-16: whether the rules let the recorder run in this frame of a tab (and the frames around it). */
  frameRecordable?(tabId: number, frameId: number, rules: RecordingRules): Promise<boolean>;
  /**
   * CAP-14 (ADR 0076): the focus went from a frame of a recorded tab into a frame element. `'recorded'` when the
   * recorder runs in the frame it shows (which reports its own clicks), `'blocked'` when the rules do not allow that
   * frame's site (CAP-16), `'unreached'` when the recorder could not get into it.
   */
  reachFrame?(tabId: number, parentFrameId: number, entered: { frameId?: number; url?: string }, rules: RecordingRules): Promise<'recorded' | 'blocked' | 'unreached'>;
  /** CAP-13: what the page shows: the countdown, the recording indicator or nothing. */
  indicate(tabId: number, message: IndicatorMessage): Promise<void>;
  /**
   * CAP-16 (ADR 0076): shows (or removes) the banner in the page of a tab on a site Nabu never records, saying that the
   * recording is paused, why, and how to carry on.
   */
  siteBanner?(tabId: number, show: boolean): Promise<void>;
  /** Shows the state of the recordings on the toolbar button. */
  refreshBadge(): Promise<void>;
  toBlob(dataUrl: string): Promise<Blob>;
}

export interface RecorderOptions {
  now?: () => number;
  /** CAP-13: how long the countdown lasts. */
  countdownSeconds?: number;
  /** Runs an action later (setTimeout; tests run it themselves). */
  later?: (ms: number, action: () => Promise<unknown>) => void;
  newId?: () => string;
  /** CAP-09: a recording was stopped and waits to upload. */
  onStopped?: (id: string) => void;
  /**
   * ADR 0047: the rules of a recording into this server's workspace (site lists, strict mode, selector rules), fresh from
   * the server when it can be reached. No rules when not given.
   */
  rules?: (origin: string, workspaceId: string, options: { refresh: boolean }) => Promise<RecordingRules>;
}

export class RecorderError extends Error {}

/** A navigation this soon after a click or a key press was caused by it: the server merges them, so it needs no screenshot. */
const CLICK_NAVIGATION_MS = 10_000;
/** SPA route changes have no "complete" status: wait briefly for the page to render. */
const SPA_SETTLE_MS = 600;
const LOAD_TIMEOUT_MS = 8_000;
/** CAP-11: a tab a recorded page opened, shown within this time, was shown by the browser as it opened, not by the person. */
const OPENED_TAB_MS = 3_000;

/**
 * CAP-01, CAP-02, CAP-06, CAP-11 to CAP-13 and CAP-17: the state machine of the recording being made, in the service
 * worker. Every change is kept in IndexedDB straight away, so a service worker that Chrome stops between events loses
 * nothing. When it stops, the recording joins the upload queue (CAP-09, {@link UploadQueue}).
 *
 * CAP-11: the recording follows the person from tab to tab and window to window of the same browser: tabs a recorded
 * page opens, and any tab of a page Nabu may record that they move to, which gets a "Switch to tab" step. Screenshots
 * are only ever of the tab they are in.
 */
export class Recorder {
  private queue: Promise<unknown> = Promise.resolve();
  private readonly pendingNavigations = new Map<number, { url: string; timer: ReturnType<typeof setTimeout> }>();
  /** The rules of the recording being made, as last read or changed (ADR 0047). */
  private rulesCache: RecordingRules | undefined;
  /** Whether the recording being made is recording (not counting down or paused), as last changed; unknown after a restart. */
  private capturing: boolean | undefined;

  constructor(
    private readonly store: RecordingStore,
    private readonly captures: CaptureQueue,
    private readonly browser: BrowserPort,
    private readonly auth: Auth,
    private readonly settings: Settings,
    private readonly options: RecorderOptions = {},
  ) {}

  private get now(): number {
    return (this.options.now ?? Date.now)();
  }

  async status(): Promise<RecordingStatus | undefined> {
    const recording = await this.store.active();
    if (!recording || (recording.phase !== 'countdown' && recording.phase !== 'recording' && recording.phase !== 'paused')) {
      return undefined;
    }

    const status: RecordingStatus = { phase: recording.phase, steps: recording.steps };
    if (recording.lastAction) {
      status.lastAction = recording.lastAction;
    }

    if (recording.phase === 'paused' && recording.pausedOnSite) {
      status.pausedOnSite = true;
    }

    return status;
  }

  /**
   * CAP-01: starts recording a tab in the active server's chosen workspace. CAP-13: with a countdown, the page shows
   * 3, 2, 1 first (Esc cancels it), and recording starts when it ends.
   */
  start(tabId: number, options: { countdown?: boolean } = {}): Promise<void> {
    return this.exclusive(async () => {
      if (await this.store.active()) {
        throw new RecorderError('A recording is already in progress.');
      }

      const origin = await this.settings.activeServer();
      if (!origin) {
        throw new RecorderError('Choose your Nabu server in the extension options first.');
      }

      if (!(await this.auth.isSignedIn(origin))) {
        throw new RecorderError('Sign in to your Nabu server first.');
      }

      const workspaceId = await this.settings.workspace(origin);
      if (!workspaceId) {
        throw new RecorderError('Choose a workspace in the extension options first.');
      }

      const tab = await this.browser.getTab(tabId);
      if (!tab || !isRecordable(tab.url)) {
        throw new RecorderError('Open the web page you want to record (http or https) and start again.');
      }

      // ADR 0047: the rules as they are now, the workspace's fetched again when the server can be reached.
      const rules = await this.rulesFor(origin, workspaceId, true);
      if (!isRecordable(tab.url, rules.sites)) {
        throw new RecorderError('Nabu does not record on this site: it is on a list of sites never recorded, or not on a list of the only sites recorded.');
      }

      const recording: LocalRecording = {
        id: this.newId(),
        origin,
        workspaceId,
        tabIds: [tabId],
        activeTabId: tabId,
        incognito: tab.incognito ?? false,
        phase: options.countdown ? 'countdown' : 'recording',
        startedAt: new Date(this.now).toISOString(),
        nextSequence: 1,
        steps: 0,
        uploaded: 0,
        rules,
        ...(tab.title ? { title: tab.title } : {}),
      };
      try {
        await this.browser.inject(tabId, rules);
      } catch {
        throw new RecorderError('This page cannot be recorded. Browser pages and extension stores are protected.');
      }

      await this.store.save(recording);
      this.capturing = false;
      await this.browser.follow?.(true).catch(() => undefined);
      await this.browser.refreshBadge();
      this.captures.clear();
      if (options.countdown) {
        const seconds = this.options.countdownSeconds ?? 3;
        await this.browser.indicate(tabId, { kind: 'nabu/indicator', phase: 'countdown', seconds });
        this.later(seconds * 1000, () => this.finishCountdown(recording.id));
        return;
      }

      await this.begin(recording, tab);
    });
  }

  /** CAP-13: the countdown ran out: recording starts, and its first step shows where the process starts. */
  finishCountdown(id?: string): Promise<void> {
    return this.exclusive(async () => {
      const recording = await this.store.active();
      if (recording?.phase !== 'countdown' || (id !== undefined && recording.id !== id)) {
        return;
      }

      const tab = await this.browser.getTab(recording.activeTabId ?? recording.tabIds[0]!);
      if (!tab || !isRecordable(tab.url, rulesOf(recording).sites)) {
        // The tab was closed, or left the web (or for a site never recorded), while counting down: there is nothing to record.
        this.capturing = undefined;
        await this.browser.follow?.(false).catch(() => undefined);
        await this.store.delete(recording.id);
        await this.browser.refreshBadge();
        return;
      }

      recording.phase = 'recording';
      await this.store.save(recording);
      await this.browser.refreshBadge();
      this.captures.clear();
      await this.begin(recording, tab);
    });
  }

  /** CAP-13: Esc in the page while counting down, Cancel in the popup, or the hotkey again. */
  cancelCountdown(): Promise<void> {
    return this.exclusive(async () => {
      const recording = await this.store.active();
      if (recording?.phase === 'countdown') {
        await this.forget(recording);
      }
    });
  }

  pause(): Promise<void> {
    return this.exclusive(async () => {
      const recording = await this.active();
      if (recording.pausedOnSite) {
        // CAP-16: paused on a blocked site already; the person's own pause stays when they leave it.
        const { tabId } = recording.pausedOnSite;
        delete recording.pausedOnSite;
        await this.store.save(recording);
        await this.browser.siteBanner?.(tabId, false).catch(() => undefined);
        return;
      }

      await this.changePhase(recording, 'recording', 'paused');
    });
  }

  resume(): Promise<void> {
    return this.exclusive(async () => {
      const recording = await this.active();
      if (recording.pausedOnSite) {
        const tab = await this.browser.getTab(recording.pausedOnSite.tabId);
        if (tab && onBlockedSite(tab.url, rulesOf(recording))) {
          throw new RecorderError('Nabu does not record on this site. Recording carries on by itself when you go back to the page you were recording, or on to a site Nabu may record.');
        }

        await this.resumeFromSite(recording);
        return;
      }

      await this.changePhase(recording, 'paused', 'recording');
    });
  }

  /** CAP-17: removes the last captured step. */
  deleteLast(): Promise<void> {
    return this.exclusive(async () => {
      const recording = await this.active();
      const removed = await this.store.deleteLast(recording.id);
      if (!removed) {
        return;
      }

      const remaining = await this.store.events(recording.id);
      const last = remaining.at(-1);
      recording.steps = remaining.length;
      recording.lastAction = describeAction(last?.event);
      recording.lastType = last?.event.type;
      recording.lastAt = last ? Date.parse(last.event.timestamp) : undefined;
      await this.store.save(recording);
      await this.indicateActive(recording);
    });
  }

  /** CAP-12: a step with a screenshot of the page the person is on, taken on request (the hotkey or the popup). */
  takeScreenshot(): Promise<void> {
    return this.exclusive(async () => {
      const recording = await this.store.active();
      if (recording?.phase !== 'recording') {
        throw new RecorderError(recording?.pausedOnSite
          ? 'Nabu does not record on this site.'
          : recording?.phase === 'paused' ? 'Resume recording to take a screenshot.' : 'Nothing is being recorded.');
      }

      const tab = await this.browser.getTab(recording.activeTabId ?? recording.tabIds.at(-1)!);
      if (!tab || !isRecordable(tab.url, rulesOf(recording).sites)) {
        throw new RecorderError('Go back to the page you are recording to take a screenshot of it.');
      }

      const event: CapturedEvent = { type: 'screenshot', timestamp: new Date(this.now).toISOString(), url: tab.url!, ...(tab.title ? { title: tab.title } : {}), devicePixelRatio: 1 };
      if (!(await this.record(recording, event, this.captures.request(target(tab, recording), { fresh: true }), { requireImage: true }))) {
        throw new RecorderError('The page could not be captured. Keep the recorded tab in front and try again.');
      }
    });
  }

  /** CAP-08: stops capturing; the recording waits on this computer to upload (CAP-09). Returns false when nothing was recorded. */
  stop(): Promise<boolean> {
    return this.exclusive(async () => {
      const recording = await this.store.active();
      if (!recording) {
        throw new RecorderError('Nothing is being recorded.');
      }

      if (recording.phase === 'countdown' || recording.steps === 0) {
        await this.forget(recording);
        return false;
      }

      this.rulesCache = undefined;
      this.capturing = undefined;
      await this.browser.follow?.(false).catch(() => undefined);
      await this.detachAll(recording);
      this.captures.clear();
      recording.phase = 'queued';
      recording.stoppedAt = new Date(this.now).toISOString();
      recording.attempts = 0;
      recording.nextAttemptAt = this.now;
      delete recording.openedTabs;
      await this.store.save(recording);
      await this.browser.refreshBadge();
      this.options.onStopped?.(recording.id);
      return true;
    });
  }

  /** Throws away the recording being made. */
  discard(): Promise<void> {
    return this.exclusive(async () => {
      const recording = await this.store.active();
      if (recording) {
        await this.forget(recording);
      }
    });
  }

  /** After the service worker restarts: restore the badge, and start a recording whose countdown was cut short. */
  async resumePending(): Promise<void> {
    await this.browser.refreshBadge();
    const recording = await this.store.active();
    await this.browser.follow?.(recording !== undefined && ['countdown', 'recording', 'paused'].includes(recording.phase)).catch(() => undefined);
    if (recording?.phase === 'countdown') {
      await this.finishCountdown(recording.id);
    }
  }

  /**
   * CAP-02 to CAP-05, CAP-10, CAP-26: an event from the content script in a recorded tab. CAP-14: from a frame in it,
   * the event is placed in the top page (see {@link placeEvent}); a frame the rules do not allow is not recorded.
   */
  onCaptured(message: CapturedMessage, tabId: number, windowId: number, frameId = 0): Promise<void> {
    // Ask for the screenshot now, before anything else waits: the page is about to react to the click.
    const screenshot = message.screenshot ? this.screenshotFor(tabId, windowId) : undefined;
    screenshot?.catch(() => undefined);
    return this.exclusive(async () => {
      const recording = await this.store.active();
      if (recording?.phase !== 'recording' || !recording.tabIds.includes(tabId)) {
        return;
      }

      // CAP-16: a page the rules no longer allow (its site was blocked while recording) records nothing more.
      if (frameId === 0 && !isRecordable(message.event.url, rulesOf(recording).sites)) {
        return;
      }

      let event = message.event;
      if (event.enteredFrame) {
        // CAP-14 (ADR 0076): the focus went into a frame. Only a frame the recorder could not get into is a step here,
        // noted; a recorded frame reports its own clicks, and a frame of a site never recorded is left out (CAP-16).
        const { enteredFrame, ...rest } = event;
        const reach = this.browser.reachFrame ? await this.browser.reachFrame(tabId, frameId, enteredFrame, rulesOf(recording)).catch(() => 'unreached' as const) : 'unreached';
        if (reach !== 'unreached') {
          return;
        }

        event = { ...rest, frameNotReached: true };
      }

      if (frameId !== 0) {
        const levels = this.browser.locateFrame ? await this.browser.locateFrame(tabId, frameId, rulesOf(recording)).catch(() => undefined) : undefined;
        if (levels === 'blocked') {
          return;
        }

        const tab = await this.browser.getTab(tabId);
        event = placeEvent(event, levels ?? [], { ...(tab?.url ? { url: tab.url } : {}), ...(tab?.title ? { title: tab.title } : {}) });
        if (!levels && event.target) {
          // Not known where the frame is: no highlight in the wrong place, and no selector that leads nowhere.
          delete event.target.boundingBox;
          delete event.target.selector;
        }
      }

      await this.record(recording, event, screenshot);
    });
  }

  /**
   * CAP-14 (ADR 0076): the recorder loaded itself into a frame as its document started, and asks whether to record.
   * The rules of the recording when the frame belongs to a recorded tab and the rules allow it; undefined otherwise,
   * and the recorder there does nothing.
   */
  async frameHello(tabId: number, frameId: number): Promise<RecordingRules | undefined> {
    const recording = await this.store.active();
    if (!recording || !['countdown', 'recording', 'paused'].includes(recording.phase) || !recording.tabIds.includes(tabId)) {
      return undefined;
    }

    const rules = rulesOf(recording);
    return (await this.browser.frameRecordable?.(tabId, frameId, rules).catch(() => false)) ? rules : undefined;
  }

  /** CAP-14: a frame of a recorded tab finished loading; the recorder runs in it if the rules allow. */
  onFrameLoaded(tabId: number, frameId: number): Promise<void> {
    return this.exclusive(async () => {
      const recording = await this.store.active();
      if (frameId === 0 || !recording || (recording.phase !== 'recording' && recording.phase !== 'paused') || !recording.tabIds.includes(tabId)) {
        return;
      }

      await this.browser.injectFrame?.(tabId, frameId, rulesOf(recording)).catch(() => undefined);
    });
  }

  /**
   * ADR 0047: the person's settings or the organisation's changed while recording: the recording follows the new rules
   * from now on (the workspace's are the ones fetched when it started), in the pages already open too.
   */
  refreshRules(): Promise<void> {
    return this.exclusive(async () => {
      const recording = await this.store.active();
      if (!recording) {
        return;
      }

      const rules = await this.rulesFor(recording.origin, recording.workspaceId, false);
      recording.rules = rules;
      await this.store.save(recording);
      if (recording.phase === 'recording' || recording.phase === 'paused') {
        for (const tabId of recording.tabIds) {
          await this.browser.reconfigure?.(tabId, rules).catch(() => undefined);
        }

        // CAP-16 (ADR 0076): the page the person is on was blocked, or the blocked site they are on is allowed now.
        const tabId = recording.pausedOnSite?.tabId ?? recording.activeTabId;
        const tab = tabId === undefined ? undefined : await this.browser.getTab(tabId);
        if (tab && recording.phase === 'recording' && onBlockedSite(tab.url, rules)) {
          await this.pauseOnSite(recording, tab.id, true);
        } else if (recording.pausedOnSite && !(tab && onBlockedSite(tab.url, rules))) {
          await this.resumeFromSite(recording);
          if (tab && isRecordable(tab.url, rules.sites) && !recording.tabIds.includes(tab.id)
            && (await this.browser.inject(tab.id, rules).then(() => true, () => false))) {
            recording.tabIds.push(tab.id);
            recording.activeTabId = tab.id;
            await this.store.save(recording);
          }
        }

        // A page the recorder runs in again shows the indicator again.
        await this.indicateActive(recording);
      }
    });
  }

  /** CAP-13: a button of the recording indicator, or Esc during the countdown, in a recorded tab. */
  async onOverlayAction(message: OverlayActionMessage, tabId: number): Promise<void> {
    const recording = await this.store.active();
    if (!recording?.tabIds.includes(tabId)) {
      return;
    }

    switch (message.action) {
      case 'pause':
        return this.pause();
      case 'resume':
        return this.resume();
      case 'stop':
        await this.stop();
        return;
      case 'cancel-countdown':
        return this.cancelCountdown();
    }
  }

  /** CAP-06: page loads and single-page-app route changes in recorded tabs. */
  onTabUpdated(tabId: number, change: { url?: string; status?: string }, tab: { windowId: number; url?: string; title?: string; status?: string }): Promise<void> {
    // At once, not in turn: a step that arrives after the page changed must not reuse a screenshot from before.
    if (change.url || change.status === 'loading') {
      this.captures.forget(tabId);
    }

    return this.exclusive(async () => {
      const recording = await this.store.active();
      const pausedHere = recording?.pausedOnSite?.tabId === tabId;
      if (!recording || (recording.phase !== 'recording' && recording.phase !== 'paused') || !(recording.tabIds.includes(tabId) || pausedHere)) {
        return;
      }

      const rules = rulesOf(recording);
      const url = change.url ?? tab.url;
      if ((change.url || change.status === 'complete') && (tabId === recording.activeTabId || pausedHere)) {
        if (onBlockedSite(url, rules)) {
          // CAP-16 (ADR 0076): the person went on to a site Nabu never records: recording pauses at once, and the page
          // says so once it has loaded.
          await this.pauseOnSite(recording, tabId, change.status === 'complete');
        } else if (pausedHere) {
          // They left it: recording carries on, in this tab.
          await this.resumeFromSite(recording);
          if (!recording.tabIds.includes(tabId)) {
            recording.tabIds.push(tabId);
          }

          recording.activeTabId = tabId;
          await this.store.save(recording);
        }
      }

      if (!recording.tabIds.includes(tabId)) {
        return;
      }

      if (change.status === 'complete' && isRecordable(tab.url, rules.sites)) {
        if (await this.browser.inject(tabId, rules).then(() => true, () => false)) {
          await this.browser.indicate(tabId, this.indicator(recording));
        }
      } else if (change.status === 'complete' || (change.url && !isRecordable(change.url, rules.sites))) {
        // CAP-16: the tab went on to a page Nabu may not record: nothing of Nabu stays in it.
        await this.browser.detach(tabId).catch(() => undefined);
      }

      if (change.url && isRecordable(change.url, rules.sites)) {
        const previous = this.pendingNavigations.get(tabId);
        if (previous) {
          clearTimeout(previous.timer);
        }

        const loading = (change.status ?? tab.status) === 'loading';
        const timer = setTimeout(() => void this.finishNavigation(tabId), loading ? LOAD_TIMEOUT_MS : SPA_SETTLE_MS);
        this.pendingNavigations.set(tabId, { url: change.url, timer });
      } else if (change.status === 'complete' && this.pendingNavigations.has(tabId)) {
        clearTimeout(this.pendingNavigations.get(tabId)!.timer);
        void this.finishNavigation(tabId);
      }
    });
  }

  /** CAP-06: a tab opened from a recorded tab is recorded too. */
  onTabCreated(tab: { id?: number; openerTabId?: number }): Promise<void> {
    return this.exclusive(async () => {
      const recording = await this.store.active();
      if (tab.id === undefined || tab.openerTabId === undefined || !recording || recording.phase !== 'recording' || !recording.tabIds.includes(tab.openerTabId)) {
        return;
      }

      recording.tabIds.push(tab.id);
      recording.openedTabs = { ...recording.openedTabs, [tab.id]: this.now };
      await this.store.save(recording);
    });
  }

  /**
   * CAP-11: the person moved to another tab (or the browser showed one). A tab of a page Nabu may record, of the same
   * kind (private or not) as the first one, is followed: the recorder is injected if it is new, and the move is a
   * "Switch to tab" step with a screenshot of it. Other tabs (the browser's or the extension's own pages, protected
   * sites) are not followed, and nothing in them is captured. A tab a recorded page has just opened is not a switch:
   * its page load is a step of its own, which the server merges into the click that opened it.
   */
  onTabActivated(tabId: number): Promise<void> {
    return this.exclusive(async () => {
      const recording = await this.store.active();
      if (!recording || (recording.phase !== 'recording' && recording.phase !== 'paused') || recording.pausedOnSite?.tabId === tabId) {
        return;
      }

      const tab = await this.browser.getTab(tabId);
      const rules = rulesOf(recording);
      const sameKind = (tab?.incognito ?? false) === (recording.incognito ?? false);
      if (tab && sameKind && onBlockedSite(tab.url, rules)) {
        // CAP-16 (ADR 0076): a tab of a site Nabu never records: recording pauses while the person is there.
        await this.pauseOnSite(recording, tabId, true);
        return;
      }

      if (recording.pausedOnSite) {
        // They left the blocked site: recording carries on (and follows them if this tab may be recorded).
        await this.resumeFromSite(recording);
      }

      if (recording.activeTabId === tabId || !tab || !isRecordable(tab.url, rules.sites) || !sameKind) {
        return;
      }

      if (!recording.tabIds.includes(tabId)) {
        if (!(await this.browser.inject(tabId, rules).then(() => true, () => false))) {
          return;
        }

        recording.tabIds.push(tabId);
      }

      const openedAt = recording.openedTabs?.[tabId];
      if (openedAt !== undefined) {
        delete recording.openedTabs![tabId];
      }

      recording.activeTabId = tabId;
      await this.store.save(recording);
      await this.browser.indicate(tabId, this.indicator(recording));
      if (recording.phase !== 'recording' || (openedAt !== undefined && this.now - openedAt <= OPENED_TAB_MS)) {
        return;
      }

      const event: CapturedEvent = { type: 'switchTab', timestamp: new Date(this.now).toISOString(), url: tab.url!, ...(tab.title ? { title: tab.title } : {}), devicePixelRatio: 1 };
      await this.record(recording, event, this.captures.request(target(tab, recording)));
    });
  }

  /** CAP-11: another window got the focus: the tab in front of it is where the person is now. */
  async onWindowFocused(windowId: number): Promise<void> {
    const tab = await this.browser.activeTab(windowId);
    if (tab) {
      await this.onTabActivated(tab.id);
    }
  }

  /** A recorded tab was closed. */
  onTabRemoved(tabId: number): Promise<void> {
    return this.exclusive(async () => {
      const recording = await this.store.active();
      if (!recording?.tabIds.includes(tabId)) {
        return;
      }

      recording.tabIds = recording.tabIds.filter((id) => id !== tabId);
      if (recording.openedTabs) {
        delete recording.openedTabs[tabId];
      }

      await this.store.save(recording);
    });
  }

  private finishNavigation(tabId: number): Promise<void> {
    const pending = this.pendingNavigations.get(tabId);
    this.pendingNavigations.delete(tabId);
    if (!pending) {
      return Promise.resolve();
    }

    return this.exclusive(async () => {
      const recording = await this.store.active();
      const tab = await this.browser.getTab(tabId);
      if (recording?.phase !== 'recording' || !tab) {
        return;
      }

      const caused = (recording.lastType === 'click' || recording.lastType === 'keyPress')
        && recording.lastAt !== undefined && this.now - recording.lastAt <= CLICK_NAVIGATION_MS;
      const url = isRecordable(tab.url, rulesOf(recording).sites) ? tab.url! : pending.url;
      await this.record(recording, navigateEvent(url, tab.title, this.now), caused ? undefined : this.captures.request(target(tab, recording)));
    });
  }

  /**
   * The screenshot of a step, asked for at once, only while recording: nothing is captured while the recording counts
   * down or is paused (CAP-16). The recording's rules and phase are known here unless the service worker has just
   * started, when they are read first.
   */
  private screenshotFor(tabId: number, windowId: number): Promise<string> {
    const rules = this.rulesCache;
    if (rules && this.capturing !== undefined) {
      return this.capturing ? this.captures.request({ tabId, windowId, rules }) : Promise.reject(new CaptureSkipped('Not recording.'));
    }

    return this.store.active().then((r) => r?.phase === 'recording'
      ? this.captures.request({ tabId, windowId, rules: rulesOf(r) })
      : Promise.reject(new CaptureSkipped('Not recording.')));
  }

  private async begin(recording: LocalRecording, tab: TabInfo): Promise<void> {
    this.capturing = true;
    await this.browser.indicate(tab.id, this.indicator(recording));

    // The first step shows where the process starts.
    await this.record(recording, navigateEvent(tab.url!, tab.title, this.now), this.captures.request(target(tab, recording)));
  }

  /** ADR 0047: the rules for a recording into this workspace, fetched again from the server when `refresh` is set. */
  private async rulesFor(origin: string, workspaceId: string, refresh: boolean): Promise<RecordingRules> {
    const rules = this.options.rules ? await this.options.rules(origin, workspaceId, { refresh }).catch(() => NO_RULES) : NO_RULES;
    this.rulesCache = rules;
    return rules;
  }

  /**
   * Keeps an event (with its screenshot, if one could be taken) and returns whether it did. PRV-04: in strict mode,
   * sensitive text in what the step says is masked first, so it is never kept or uploaded.
   */
  private async record(recording: LocalRecording, captured: CapturedEvent, screenshot: Promise<string> | undefined, options: { requireImage?: boolean } = {}): Promise<boolean> {
    const rules = rulesOf(recording);
    this.rulesCache = rules;
    const event = rules.strict ? maskEvent(captured, rules.detection) : captured;
    let image: Blob | undefined;
    if (screenshot) {
      try {
        image = await this.browser.toBlob(await screenshot);
      } catch {
        // The recorded tab was not on screen (CaptureSkipped) or the window closed: keep the step without a picture.
      }
    }

    if (options.requireImage && !image) {
      return false;
    }

    // CAP-09 (ADR 0045): the step's id is given now, when it is captured, so every upload of it is the same step.
    const sequence = recording.nextSequence;
    await this.store.addEvent({ recordingId: recording.id, sequence, id: this.newId(), event, ...(image ? { image } : {}) });
    recording.nextSequence = sequence + 1;
    recording.steps += 1;
    recording.lastAction = describeAction(event);
    recording.lastType = event.type;
    recording.lastAt = Date.parse(event.timestamp);
    await this.store.save(recording);
    await this.indicateActive(recording);
    return true;
  }

  /** Pauses or resumes; the indicator in every recorded page but `blockedTab` (whose recorder is gone, CAP-16) says so. */
  private async changePhase(recording: LocalRecording, from: 'recording' | 'paused', to: 'recording' | 'paused', blockedTab?: number): Promise<void> {
    if (recording.phase === from) {
      recording.phase = to;
      await this.store.save(recording);
      this.capturing = to === 'recording';
      await this.browser.refreshBadge();
      this.captures.clear();
      for (const tabId of recording.tabIds.filter((id) => id !== blockedTab)) {
        await this.browser.indicate(tabId, this.indicator(recording));
      }
    }
  }

  /**
   * CAP-16 (ADR 0076): the person is on a site Nabu never records, in this tab. A recording that is recording pauses
   * itself (nothing is captured while it is paused) and the page shows a banner saying why and how to carry on, when
   * `banner` is set (the page has loaded). A pause the person chose stays theirs, with no banner.
   */
  private async pauseOnSite(recording: LocalRecording, tabId: number, banner: boolean): Promise<void> {
    if (recording.phase === 'recording') {
      recording.pausedOnSite = { tabId };
      await this.changePhase(recording, 'recording', 'paused', tabId);
    } else if (!recording.pausedOnSite) {
      return;
    } else if (recording.pausedOnSite.tabId !== tabId) {
      await this.browser.siteBanner?.(recording.pausedOnSite.tabId, false).catch(() => undefined);
      recording.pausedOnSite = { tabId };
      await this.store.save(recording);
    }

    if (banner) {
      await this.browser.siteBanner?.(tabId, true).catch(() => undefined);
    }
  }

  /** CAP-16 (ADR 0076): the person left the blocked site: recording carries on, and the banner goes. */
  private async resumeFromSite(recording: LocalRecording): Promise<void> {
    const tabId = recording.pausedOnSite?.tabId;
    delete recording.pausedOnSite;
    await this.changePhase(recording, 'paused', 'recording');
    if (tabId !== undefined) {
      await this.browser.siteBanner?.(tabId, false).catch(() => undefined);
    }
  }

  private async active(): Promise<LocalRecording> {
    const recording = await this.store.active();
    if (!recording || (recording.phase !== 'recording' && recording.phase !== 'paused')) {
      throw new RecorderError('Nothing is being recorded.');
    }

    return recording;
  }

  /** CAP-13: what the page shows while recording. */
  private indicator(recording: LocalRecording): IndicatorMessage {
    return { kind: 'nabu/indicator', phase: recording.phase === 'paused' ? 'paused' : 'recording', steps: recording.steps };
  }

  private async indicateActive(recording: LocalRecording): Promise<void> {
    if (recording.activeTabId !== undefined) {
      await this.browser.indicate(recording.activeTabId, this.indicator(recording));
    }
  }

  /** Deletes the recording being made, and everything it shows in pages. */
  private async forget(recording: LocalRecording): Promise<void> {
    this.rulesCache = undefined;
    this.capturing = undefined;
    await this.browser.follow?.(false).catch(() => undefined);
    await this.detachAll(recording);
    this.captures.clear();
    await this.store.delete(recording.id);
    await this.browser.refreshBadge();
  }

  private async detachAll(recording: LocalRecording): Promise<void> {
    for (const tabId of recording.tabIds) {
      await this.browser.detach(tabId).catch(() => undefined);
    }

    if (recording.pausedOnSite) {
      await this.browser.siteBanner?.(recording.pausedOnSite.tabId, false).catch(() => undefined);
      delete recording.pausedOnSite;
    }
  }

  private later(ms: number, action: () => Promise<unknown>): void {
    (this.options.later ?? ((delay, run) => void setTimeout(() => void run().catch(() => undefined), delay)))(ms, action);
  }

  private newId(): string {
    return (this.options.newId ?? (() => crypto.randomUUID()))();
  }

  /** Runs one change at a time, in the order the events arrived. */
  private exclusive<T>(action: () => Promise<T>): Promise<T> {
    const result = this.queue.then(action);
    this.queue = result.catch(() => undefined);
    return result;
  }
}

function navigateEvent(url: string, title: string | undefined, now: number): CapturedEvent {
  return { type: 'navigate', timestamp: new Date(now).toISOString(), url, ...(title ? { title } : {}), devicePixelRatio: 1 };
}

/** CAP-16: a page on the web that the site lists keep Nabu off (not a browser page, which is never recorded anyway). */
function onBlockedSite(url: string | undefined, rules: RecordingRules): boolean {
  return isRecordable(url) && !isRecordable(url, rules.sites);
}

/** ADR 0047: a recording's rules; none for a recording made before the extension kept them. */
function rulesOf(recording: LocalRecording | undefined): RecordingRules {
  return recording?.rules ?? NO_RULES;
}

/** A screenshot of a tab, with the recording's rules. */
function target(tab: TabInfo, recording: LocalRecording): CaptureTarget {
  return { tabId: tab.id, windowId: tab.windowId, rules: rulesOf(recording) };
}
