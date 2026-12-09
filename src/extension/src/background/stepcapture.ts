import type { BridgeCaptureMessage, BridgeResultMessage, CaptureChoices } from '../shared/protocol';
import type { KeyValueStore } from './auth';
import type { CaptureTarget } from './capture';
import type { RecordingRules } from './policy';
import { RecorderError, type TabInfo } from './recorder';
import { isRecordable, isWebPage } from './sites';

/**
 * EDT-10 (ADR 0076): "Capture for step N" in the guide editor of the person's Nabu server. The editor asks through the
 * bridge (the extension's content script on the server's own pages, see bridge/index.ts); the extension opens a window
 * of its own listing the person's tabs; the person chooses one; the extension shows that tab, takes its screenshot with
 * the rules of the guide's workspace (strict mode, selector rules, frames of blocked sites blurred, ADR 0047), and gives
 * it to the editor, which uploads it with the editor's own image replace, where the server's checks for personal data
 * run as for any picture.
 *
 * What keeps it safe:
 * - Only the top page of a server the extension knows and is signed in to can ask; the bridge runs on no other site and
 *   passes on only messages from the page's own window and origin, sent just after a click.
 * - Nothing is captured until the person chooses a tab in the extension's own window, which no web page can reach or
 *   click for them. Tabs of sites Nabu never records are shown but cannot be chosen; private tabs are offered only to
 *   a private editor, and the editor's own tab never.
 * - The screenshot goes back only to the tab that asked, while it still shows the same server.
 * - One request at a time, kept in session storage (so a service worker that restarts goes on), and none while a
 *   recording is being made.
 */
export interface StepCapturePort {
  getTab(tabId: number): Promise<(TabInfo & { favIconUrl?: string }) | undefined>;
  /** Every tab in every window. */
  allTabs(): Promise<TabInfo[]>;
  /** Opens the chooser (capture/capture.html#token) in a window of its own; returns the window's id. */
  openChooser(token: string): Promise<number | undefined>;
  closeWindow(windowId: number): Promise<void>;
  /** Puts a tab in front of its window, and the window in front. */
  showTab(tabId: number, windowId: number): Promise<void>;
  /** The recorder in the tab, to hide nothing (no indicator is shown) and measure what must be blurred (ADR 0047). */
  inject(tabId: number, rules: RecordingRules): Promise<void>;
  detach(tabId: number): Promise<void>;
  /** A screenshot taken now, blurred as the rules ask (guardedCapture through the capture queue). */
  capture(target: CaptureTarget): Promise<string>;
  /** To the bridge in the top frame of a tab. */
  reply(tabId: number, message: BridgeResultMessage): Promise<void>;
  sleep(ms: number): Promise<void>;
}

export interface StepCaptureOptions {
  /** The servers the extension knows (CAP-25). */
  servers(): Promise<string[]>;
  signedIn(origin: string): Promise<boolean>;
  /** The rules of the guide's workspace, fetched again when the server can be reached (ADR 0047). */
  rules(origin: string, workspaceId: string): Promise<RecordingRules>;
  /** Whether a recording is being made (counting down, recording or paused). */
  recording(): Promise<boolean>;
  newToken?: () => string;
}

/** Who asked: the editor's tab, as the browser reported the message's sender. */
export interface CaptureSender {
  tabId: number;
  windowId: number;
  frameId: number;
  url: string;
  incognito: boolean;
}

/** The request being served, kept in session storage. */
export interface PendingCapture {
  token: string;
  requestId: string;
  origin: string;
  workspaceId: string;
  step: number;
  tabId: number;
  windowId: number;
  incognito: boolean;
  chooserWindowId?: number;
}

const KEY = 'stepCapture';
/** How long the chosen tab has to paint after being put in front, before its screenshot. */
const SHOW_SETTLE_MS = 350;
const REQUEST_ID = /^[A-Za-z0-9-]{1,64}$/;
const WORKSPACE_ID = /^[0-9a-fA-F-]{36}$/;

export class StepCapture {
  private queue: Promise<unknown> = Promise.resolve();

  constructor(
    private readonly port: StepCapturePort,
    private readonly session: KeyValueStore,
    private readonly options: StepCaptureOptions,
  ) {}

  /** Whether the extension is signed in to the server of a page the bridge runs in. */
  async hello(url: string | undefined): Promise<{ signedIn: boolean }> {
    const origin = await this.knownOrigin(url);
    return { signedIn: origin !== undefined && (await this.options.signedIn(origin)) };
  }

  /** The editor asked for a step's screenshot: the chooser opens. Throws (with what to tell the person) when it cannot. */
  request(sender: CaptureSender, message: BridgeCaptureMessage): Promise<void> {
    return this.exclusive(async () => {
      const origin = sender.frameId === 0 ? await this.knownOrigin(sender.url) : undefined;
      if (!origin || !REQUEST_ID.test(message.requestId) || !WORKSPACE_ID.test(message.workspaceId)
        || !Number.isInteger(message.step) || message.step < 1 || message.step > 10_000) {
        throw new RecorderError('This page cannot ask the extension for a screenshot.');
      }

      if (!(await this.options.signedIn(origin))) {
        throw new RecorderError(`Sign in to ${new URL(origin).host} in the Nabu extension's settings first.`);
      }

      if (await this.options.recording()) {
        throw new RecorderError('Finish the recording you are making first.');
      }

      // One request at a time: an earlier one that is still open ends.
      const earlier = await this.pending();
      if (earlier) {
        await this.finish(earlier, { failed: 'cancelled' });
      }

      const pending: PendingCapture = {
        token: (this.options.newToken ?? (() => crypto.randomUUID()))(),
        requestId: message.requestId,
        origin,
        workspaceId: message.workspaceId,
        step: message.step,
        tabId: sender.tabId,
        windowId: sender.windowId,
        incognito: sender.incognito,
      };
      await this.save(pending);
      const chooserWindowId = await this.port.openChooser(pending.token);
      if (chooserWindowId === undefined) {
        await this.session.remove(KEY);
        throw new RecorderError('The extension could not open its window.');
      }

      await this.save({ ...pending, chooserWindowId });
    });
  }

  /** What the chooser offers: the person's tabs of the editor's kind (private or not), but the editor's own. */
  async choices(token: string): Promise<CaptureChoices> {
    const pending = await this.pendingFor(token);
    const rules = await this.options.rules(pending.origin, pending.workspaceId);
    const tabs = (await this.port.allTabs())
      .filter((tab) => tab.id !== pending.tabId && isWebPage(tab.url) && (tab.incognito ?? false) === pending.incognito)
      .map((tab) => ({ id: tab.id, title: tab.title ?? tab.url!, host: new URL(tab.url!).host, allowed: isRecordable(tab.url, rules.sites) }));
    return { server: new URL(pending.origin).host, step: pending.step, tabs };
  }

  /** The person chose a tab: its screenshot goes to the editor, and the editor comes back to the front. */
  choose(token: string, tabId: number): Promise<void> {
    return this.exclusive(async () => {
      const pending = await this.pendingFor(token);
      const tab = await this.port.getTab(tabId);
      if (!tab || tab.id === pending.tabId || !isWebPage(tab.url) || (tab.incognito ?? false) !== pending.incognito) {
        throw new RecorderError('That tab cannot be captured. Choose another one.');
      }

      if (await this.options.recording()) {
        throw new RecorderError('Finish the recording you are making first.');
      }

      const rules = await this.options.rules(pending.origin, pending.workspaceId);
      if (!isRecordable(tab.url, rules.sites)) {
        throw new RecorderError('Nabu does not take screenshots of this site: it is on a list of sites never recorded, or not on a list of the only sites recorded.');
      }

      await this.port.showTab(tab.id, tab.windowId);
      await this.port.sleep(SHOW_SETTLE_MS);
      let image: string;
      try {
        await this.port.inject(tab.id, rules);
        image = await this.port.capture({ tabId: tab.id, windowId: tab.windowId, rules });
      } catch {
        throw new RecorderError('The tab could not be captured. Keep it open and try again.');
      } finally {
        await this.port.detach(tab.id).catch(() => undefined);
      }

      await this.finish(pending, { image });
    });
  }

  /** Cancel in the chooser. */
  cancel(token: string): Promise<void> {
    return this.exclusive(async () => {
      const pending = await this.pending();
      if (pending?.token === token) {
        await this.finish(pending, { failed: 'cancelled' });
      }
    });
  }

  /** The chooser's window was closed: the request ends, unless it already did. */
  onWindowRemoved(windowId: number): Promise<void> {
    return this.exclusive(async () => {
      const pending = await this.pending();
      if (pending?.chooserWindowId === windowId) {
        await this.finish({ ...pending, chooserWindowId: undefined }, { failed: 'cancelled' });
      }
    });
  }

  /** The editor's tab was closed: there is nobody to give a screenshot to. */
  onTabRemoved(tabId: number): Promise<void> {
    return this.exclusive(async () => {
      const pending = await this.pending();
      if (pending?.tabId === tabId) {
        await this.session.remove(KEY);
        if (pending.chooserWindowId !== undefined) {
          await this.port.closeWindow(pending.chooserWindowId).catch(() => undefined);
        }
      }
    });
  }

  /** Ends a request: tells the editor (only while its tab still shows the same server), brings it back, closes the chooser. */
  private async finish(pending: PendingCapture, result: { image: string } | { failed: 'cancelled' }): Promise<void> {
    await this.session.remove(KEY);
    const editor = await this.port.getTab(pending.tabId);
    if (editor?.url && originOf(editor.url) === pending.origin) {
      await this.port.reply(pending.tabId, { kind: 'nabu/bridge-result', requestId: pending.requestId, ...result }).catch(() => undefined);
      await this.port.showTab(editor.id, editor.windowId).catch(() => undefined);
    }

    if (pending.chooserWindowId !== undefined) {
      await this.port.closeWindow(pending.chooserWindowId).catch(() => undefined);
    }
  }

  private async knownOrigin(url: string | undefined): Promise<string | undefined> {
    const origin = originOf(url);
    return origin && (await this.options.servers()).includes(origin) ? origin : undefined;
  }

  private async pending(): Promise<PendingCapture | undefined> {
    return (await this.session.get(KEY))[KEY] as PendingCapture | undefined;
  }

  private async pendingFor(token: string): Promise<PendingCapture> {
    const pending = await this.pending();
    if (!pending || pending.token !== token) {
      throw new RecorderError('This request has ended. Ask again from the guide editor.');
    }

    return pending;
  }

  private save(pending: PendingCapture): Promise<void> {
    return this.session.set({ [KEY]: pending });
  }

  private exclusive<T>(action: () => Promise<T>): Promise<T> {
    const result = this.queue.then(action);
    this.queue = result.catch(() => undefined);
    return result;
  }
}

function originOf(url: string | undefined): string | undefined {
  try {
    const parsed = new URL(url ?? '');
    return parsed.protocol === 'https:' || parsed.protocol === 'http:' ? parsed.origin : undefined;
  } catch {
    return undefined;
  }
}
