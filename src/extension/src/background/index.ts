import '../shared/browser';
import { t } from '../shared/i18n';
import { ALL_SITES } from '../shared/messaging';
import type { BridgeResultMessage, CommandMessage, ConcealReply, ContentConfig, FrameHelloReply, ManagedStatus, MeasureMessage, MeasureReply, Message, PersonalStatus, Reply, ServerStatus, Status } from '../shared/protocol';
import { ApiError, NabuApi, NotSignedInError, type Me } from './api';
import { Auth, SignInError, type KeyValueStore } from './auth';
import { badgeFor } from './badge';
import { hideSiteBanner, showSiteBanner, type SiteBannerText } from './banner';
import { CaptureQueue, dataUrlToBlob, guardedCapture } from './capture';
import { RecordingStore } from './db';
import { composeMeasurements, frameReach, recordableFrames, type FrameInfo, type FrameLevel } from './frames';
import { guidesForSite, searchGuides, type GuideApi } from './guides';
import { NO_RULES, lockedServer, managedServerToUse, type ManagedSettings, type RecordingRules } from './policy';
import { redactScreenshot } from './redact';
import { UploadQueue } from './queue';
import { Recorder, RecorderError, type BrowserPort, type TabInfo } from './recorder';
import { RulesSource } from './rules';
import { Settings, normaliseServer } from './settings';
import { StepCapture } from './stepcapture';

/*
 * The service worker (Chrome and Edge) or background page (Firefox, CAP-19). The browser may stop it at any time, so
 * listeners are registered synchronously at the top level and all state lives in chrome.storage and IndexedDB. An alarm
 * wakes it to retry uploads (CAP-09).
 */

function store(area: chrome.storage.StorageArea): KeyValueStore {
  return {
    get: (key) => area.get(key),
    set: (items) => area.set(items),
    remove: (key) => area.remove(key),
  };
}

const UPLOAD_ALARM = 'nabu/uploads';
/** CAP-13: how long a page may take to hide Nabu's overlay before a screenshot. */
const CONCEAL_TIMEOUT_MS = 1_500;
/** PRV-04 and CAP-14: how long the frames of a tab may take to say what must be blurred. */
const MEASURE_TIMEOUT_MS = 1_500;
/** CAP-14: how long the recorder in a frame may take to say it is there. */
const REACH_TIMEOUT_MS = 500;

const local = store(chrome.storage.local);
const redirectUri = chrome.identity.getRedirectURL();
const auth = new Auth({
  launchWebAuthFlow: (details) => chrome.identity.launchWebAuthFlow(details),
  fetch: (...args) => fetch(...args),
  session: store(chrome.storage.session),
  local,
  redirectUri,
});
const api = new NabuApi(auth);
const settings = new Settings(local);

/** ADM-08: chrome.storage.managed, which a browser without a policy for the extension answers with nothing (or an error). */
async function managedStorage(): Promise<Record<string, unknown> | undefined> {
  if (!chrome.storage.managed) {
    return undefined;
  }

  return (await chrome.storage.managed.get(null)) as Record<string, unknown>;
}

const rulesSource = new RulesSource(local, api, managedStorage, settings);

function send(tabId: number, message: Message): Promise<unknown> {
  return chrome.tabs.sendMessage(tabId, message, { frameId: 0 });
}

function sendToFrame<T>(tabId: number, frameId: number, message: Message, timeoutMs: number): Promise<T | undefined> {
  return Promise.race([
    chrome.tabs.sendMessage(tabId, message, { frameId }).then((reply) => reply as T | undefined, () => undefined),
    new Promise<undefined>((resolve) => setTimeout(() => resolve(undefined), timeoutMs)),
  ]);
}

/** CAP-14: the frames of a tab; just the page itself where the browser cannot list them. */
async function framesOf(tabId: number): Promise<FrameInfo[]> {
  const frames = chrome.webNavigation ? await chrome.webNavigation.getAllFrames({ tabId }).catch(() => null) : null;
  if (frames && frames.length > 0) {
    return frames.map((f) => ({ frameId: f.frameId, parentFrameId: f.parentFrameId, url: f.url }));
  }

  const tab = await chrome.tabs.get(tabId).catch(() => undefined);
  return [{ frameId: 0, parentFrameId: -1, url: tab?.url ?? '' }];
}

/** Frames, those nearer the page first. */
function byDepth(frames: FrameInfo[]): FrameInfo[] {
  const byId = new Map(frames.map((f) => [f.frameId, f]));
  const depth = (frame: FrameInfo): number => {
    let count = 0;
    for (let current = frame; current.parentFrameId >= 0 && count < 20; count++) {
      const parent = byId.get(current.parentFrameId);
      if (!parent) {
        break;
      }

      current = parent;
    }

    return count;
  };
  return [...frames].sort((a, b) => depth(a) - depth(b));
}

/** PRV-05: what the content script needs before it runs: the selector rules whose elements keep their text out of steps. */
function configOf(rules: RecordingRules): ContentConfig {
  return { selectors: rules.selectors };
}

/**
 * Sets the content script's settings, then runs it (it guards against running twice), in these frames of a tab.
 * CAP-14: each frame is told its frame id, and tells its parent frame, which can then say where it is (content
 * scripts in Chrome have no runtime.getFrameId to find out).
 */
async function injectInto(tabId: number, frameIds: number[], rules: RecordingRules): Promise<void> {
  for (const frameId of frameIds) {
    const target = { tabId, frameIds: [frameId] };
    await chrome.scripting.executeScript({
      target,
      func: (config: ContentConfig, id: number) => {
        globalThis.__nabuConfig = config;
        globalThis.__nabuFrameId = id;
        if (window.parent !== window) {
          window.parent.postMessage({ __nabuFrame: id }, '*');
        }
      },
      args: [configOf(rules), frameId],
      injectImmediately: true,
    });
    await chrome.scripting.executeScript({ target, files: ['content.js'], injectImmediately: true });
  }
}

/**
 * PRV-04, PRV-05, CAP-14 and CAP-16: what must be blurred in a screenshot of a tab, measured by the recorder in each of
 * its frames and put together in the top page's coordinates (see composeMeasurements). Nothing is measured when the
 * recording has no selector rules, is not in strict mode, and the tab has no frame Nabu may not record.
 */
async function measureTab(tabId: number, rules: RecordingRules): Promise<ReturnType<typeof composeMeasurements> | 'none'> {
  const frames = await framesOf(tabId);
  const recorded = recordableFrames(frames, rules.sites);
  if (!rules.strict && rules.selectors.length === 0 && frames.every((f) => recorded.has(f.frameId))) {
    return 'none';
  }

  const message: MeasureMessage = { kind: 'nabu/measure', selectors: rules.selectors, ...(rules.strict ? { strict: rules.detection } : {}) };
  const replies = new Map<number, MeasureReply>();
  await Promise.all(frames.filter((f) => recorded.has(f.frameId)).map(async (frame) => {
    const reply = await sendToFrame<MeasureReply>(tabId, frame.frameId, message, MEASURE_TIMEOUT_MS);
    if (reply && Array.isArray(reply.rects) && Array.isArray(reply.frames)) {
      replies.set(frame.frameId, reply);
    }
  }));
  return composeMeasurements(frames, recorded, replies, rules.strict);
}

/** CAP-14 (ADR 0076): the id of the recorder's content script, registered for every frame while a recording runs. */
const RECORDER_SCRIPT = 'nabu-recorder';
let following: Promise<void> = Promise.resolve();

/**
 * CAP-14 (ADR 0076): while a recording runs, the browser loads the recorder into every frame (all_frames) as its
 * document starts, including frames whose page has no address of its own (blob:, data:, about:) through
 * match_origin_as_fallback, which only a content script the browser loads can have. It is registered at run time, not
 * declared in the manifest, so the extension still asks for access to sites only when the person starts recording
 * (CAP-25), and no page runs Nabu's code while nothing is recorded. A browser that does not know
 * match_origin_as_fallback gets the script without it.
 */
function follow(on: boolean): Promise<void> {
  following = following.then(async () => {
    const scripting = chrome.scripting;
    if (!scripting?.registerContentScripts) {
      return;
    }

    const registered = await scripting.getRegisteredContentScripts({ ids: [RECORDER_SCRIPT] }).catch(() => []);
    if (!on) {
      if (registered.length > 0) {
        await scripting.unregisterContentScripts({ ids: [RECORDER_SCRIPT] }).catch(() => undefined);
      }

      return;
    }

    if (registered.length > 0) {
      return;
    }

    const script: chrome.scripting.RegisteredContentScript = {
      id: RECORDER_SCRIPT,
      js: ['content.js'],
      matches: ALL_SITES,
      allFrames: true,
      runAt: 'document_start',
      persistAcrossSessions: false,
    };
    try {
      await scripting.registerContentScripts([{ ...script, matchOriginAsFallback: true }]);
    } catch {
      await scripting.registerContentScripts([script]).catch(() => undefined);
    }
  }).catch(() => undefined);
  return following;
}

const captures = new CaptureQueue(guardedCapture({
  getTab: (tabId) => chrome.tabs.get(tabId),
  getWindow: (windowId) => chrome.windows.get(windowId),
  captureVisibleTab: (windowId) => chrome.tabs.captureVisibleTab(windowId, { format: 'png' }),
  async conceal(tabId) {
    // CAP-13: the page's recorder answers once a frame without the countdown or indicator was painted.
    const reply = await Promise.race([
      send(tabId, { kind: 'nabu/conceal' }),
      new Promise((resolve) => setTimeout(resolve, CONCEAL_TIMEOUT_MS)),
    ]) as ConcealReply | undefined;
    if (reply?.concealed !== true) {
      throw new Error('The page did not answer.');
    }
  },
  reveal(tabId) {
    void send(tabId, { kind: 'nabu/reveal' }).catch(() => undefined);
  },
  measure: (target) => measureTab(target.tabId, target.rules ?? NO_RULES),
  redact: (image, measurement) => redactScreenshot(image, measurement.rects, measurement.viewport),
}));

function tabInfo(tab: chrome.tabs.Tab | undefined): TabInfo | undefined {
  if (tab?.id === undefined) {
    return undefined;
  }

  return {
    id: tab.id,
    windowId: tab.windowId,
    incognito: tab.incognito,
    ...(tab.url ? { url: tab.url } : {}),
    ...(tab.title ? { title: tab.title } : {}),
    ...(tab.status ? { status: tab.status } : {}),
  };
}

/** EDT-10 (ADR 0076): the id of the bridge's content script, registered for the pages of the servers the extension knows. */
const BRIDGE_SCRIPT = 'nabu-bridge';
let bridging: Promise<void> = Promise.resolve();

/**
 * EDT-10 (ADR 0076): the bridge runs in the top page of every server the extension knows (whose access the person
 * granted when adding it), and nowhere else, so that the guide editor can ask for a step's screenshot. Pages already
 * open get it too. Called when the service worker starts and whenever the servers change.
 */
function syncBridge(): Promise<void> {
  bridging = bridging.then(async () => {
    const scripting = chrome.scripting;
    if (!scripting?.registerContentScripts) {
      return;
    }

    const servers = await settings.servers();
    const allowed: string[] = [];
    for (const origin of servers) {
      if (await chrome.permissions.contains({ origins: [`${origin}/*`] }).catch(() => false)) {
        allowed.push(origin);
      }
    }

    const registered = await scripting.getRegisteredContentScripts({ ids: [BRIDGE_SCRIPT] }).catch(() => []);
    if (registered.length > 0) {
      await scripting.unregisterContentScripts({ ids: [BRIDGE_SCRIPT] }).catch(() => undefined);
    }

    if (allowed.length === 0) {
      return;
    }

    const matches = allowed.map((origin) => `${origin}/*`);
    await scripting.registerContentScripts([{ id: BRIDGE_SCRIPT, js: ['bridge.js'], matches, runAt: 'document_idle', allFrames: false, persistAcrossSessions: false }]).catch(() => undefined);
    const open = await chrome.tabs.query({ url: matches }).catch(() => [] as chrome.tabs.Tab[]);
    for (const tab of open) {
      if (tab.id !== undefined) {
        await scripting.executeScript({ target: { tabId: tab.id, frameIds: [0] }, files: ['bridge.js'] }).catch(() => undefined);
      }
    }
  }).catch(() => undefined);
  return bridging;
}

/** EDT-10 (ADR 0076): "Capture for step N" from the guide editor. */
const stepCapture = new StepCapture({
  async getTab(tabId) {
    const tab = await chrome.tabs.get(tabId).catch(() => undefined);
    const info = tabInfo(tab);
    return info && tab?.favIconUrl ? { ...info, favIconUrl: tab.favIconUrl } : info;
  },
  async allTabs() {
    return (await chrome.tabs.query({})).map(tabInfo).filter((tab): tab is TabInfo => tab !== undefined);
  },
  async openChooser(token) {
    const window = await chrome.windows.create({ url: `${chrome.runtime.getURL('capture/capture.html')}#${token}`, type: 'popup', width: 480, height: 600, focused: true });
    return window?.id;
  },
  async closeWindow(windowId) {
    await chrome.windows.remove(windowId);
  },
  async showTab(tabId, windowId) {
    await chrome.tabs.update(tabId, { active: true });
    await chrome.windows.update(windowId, { focused: true });
  },
  inject: (tabId, rules) => browserPort.inject(tabId, rules),
  async detach(tabId) {
    await chrome.tabs.sendMessage(tabId, { kind: 'nabu/detach' } satisfies Message);
  },
  capture: (target) => captures.request(target, { fresh: true }),
  async reply(tabId, message: BridgeResultMessage) {
    await chrome.tabs.sendMessage(tabId, message, { frameId: 0 });
  },
  sleep: (ms) => new Promise((resolve) => setTimeout(resolve, ms)),
}, store(chrome.storage.session), {
  servers: () => settings.servers(),
  signedIn: (origin) => auth.isSignedIn(origin),
  async rules(origin, workspaceId) {
    await rulesSource.tryRefresh(origin, workspaceId);
    return rulesSource.rules(origin, workspaceId);
  },
  recording: async () => (await (await recorder()).status()) !== undefined,
});

let storePromise: Promise<RecordingStore> | undefined;
function recordings(): Promise<RecordingStore> {
  storePromise ??= RecordingStore.open();
  return storePromise;
}

async function refreshBadge(): Promise<void> {
  const [text, color] = badgeFor(await (await recordings()).all(), (await uploads()).uploadingId);
  await chrome.action.setBadgeText({ text });
  await chrome.action.setBadgeBackgroundColor({ color });
}

const browserPort: BrowserPort = {
  async getTab(tabId) {
    try {
      return tabInfo(await chrome.tabs.get(tabId));
    } catch {
      return undefined;
    }
  },
  async activeTab(windowId) {
    const [tab] = await chrome.tabs.query({ active: true, windowId }).catch(() => []);
    return tabInfo(tab);
  },
  async inject(tabId, rules = NO_RULES) {
    // The page itself must take the recorder; then CAP-14: every frame in it the rules allow, as far as it can, each
    // after the frame around it, which must be listening when it says who it is.
    await injectInto(tabId, [0], rules);
    const frames = await framesOf(tabId);
    const recorded = recordableFrames(frames, rules.sites);
    for (const frame of byDepth(frames).filter((f) => f.frameId !== 0 && recorded.has(f.frameId))) {
      await injectInto(tabId, [frame.frameId], rules).catch(() => undefined);
    }
  },
  async injectFrame(tabId, frameId, rules) {
    if (recordableFrames(await framesOf(tabId), rules.sites).has(frameId)) {
      await injectInto(tabId, [frameId], rules);
    }
  },
  async reconfigure(tabId, rules) {
    // CAP-16 and PRV-05: frames the new rules do not allow stop recording at once; the others get the new selector
    // rules (and a frame allowed only now gets the recorder), each after the frame around it.
    const frames = await framesOf(tabId);
    const recorded = recordableFrames(frames, rules.sites);
    for (const frame of byDepth(frames)) {
      if (recorded.has(frame.frameId)) {
        await injectInto(tabId, [frame.frameId], rules).catch(() => undefined);
      } else {
        await chrome.tabs.sendMessage(tabId, { kind: 'nabu/detach' } satisfies Message, { frameId: frame.frameId }).catch(() => undefined);
      }
    }
  },
  async locateFrame(tabId, frameId, rules) {
    const frames = await framesOf(tabId);
    if (!recordableFrames(frames, rules.sites).has(frameId)) {
      return 'blocked';
    }

    // CAP-14: each parent frame's recorder says where the frame element of its child is, up to the page itself.
    const byId = new Map(frames.map((f) => [f.frameId, f]));
    const levels: FrameLevel[] = [];
    for (let current = byId.get(frameId); current && current.frameId !== 0;) {
      const parent = await sendToFrame<MeasureReply>(tabId, current.parentFrameId, { kind: 'nabu/measure', selectors: [], framesOnly: true }, MEASURE_TIMEOUT_MS);
      const element = parent?.frames.find((f) => f.frameId === current!.frameId);
      if (!parent || !element) {
        return undefined;
      }

      levels.push({ box: element.box, parentViewport: parent.viewport, ...(element.selector ? { selector: element.selector } : {}) });
      current = byId.get(current.parentFrameId);
    }

    return levels;
  },
  async detach(tabId) {
    // Every frame of the tab (CAP-14).
    await chrome.tabs.sendMessage(tabId, { kind: 'nabu/detach' } satisfies Message);
  },
  follow,
  async frameRecordable(tabId, frameId, rules) {
    return recordableFrames(await framesOf(tabId), rules.sites).has(frameId);
  },
  async reachFrame(tabId, parentFrameId, entered, rules) {
    // CAP-14 (ADR 0076): a recorder in the frame answers at once; one that does not answer is not there.
    return frameReach(await framesOf(tabId), parentFrameId, entered, rules.sites, (frameId) =>
      sendToFrame<MeasureReply>(tabId, frameId, { kind: 'nabu/measure', selectors: [], framesOnly: true }, REACH_TIMEOUT_MS).then((reply) => reply !== undefined));
  },
  async indicate(tabId, message) {
    await send(tabId, message).catch(() => undefined);
  },
  async siteBanner(tabId, show) {
    // CAP-16 (ADR 0076): only the banner goes into a page of a blocked site, never the recorder.
    const target = { tabId, frameIds: [0] };
    if (show) {
      const text: SiteBannerText = { title: t('siteBannerTitle'), why: t('siteBannerWhy'), how: t('siteBannerHow'), hide: t('siteBannerHide') };
      await chrome.scripting.executeScript({ target, func: showSiteBanner, args: [text] });
    } else {
      await chrome.scripting.executeScript({ target, func: hideSiteBanner });
    }
  },
  refreshBadge,
  toBlob: dataUrlToBlob,
};

let queuePromise: Promise<UploadQueue> | undefined;
function uploads(): Promise<UploadQueue> {
  queuePromise ??= recordings().then((recordingStore) => new UploadQueue(recordingStore, api, {
    async openTab(url, active) {
      await chrome.tabs.create({ url, active });
    },
    refreshBadge,
    async scheduleWake(at) {
      if (at === undefined) {
        await chrome.alarms.clear(UPLOAD_ALARM);
      } else {
        await chrome.alarms.create(UPLOAD_ALARM, { when: at });
      }
    },
    online: () => navigator.onLine,
  }));
  return queuePromise;
}

let recorderPromise: Promise<Recorder> | undefined;
function recorder(): Promise<Recorder> {
  recorderPromise ??= recordings().then((recordingStore) => new Recorder(recordingStore, captures, browserPort, auth, settings, {
    onStopped: () => void uploads().then((queue) => queue.kick()),
    async rules(origin, workspaceId, { refresh }) {
      if (refresh) {
        await rulesSource.tryRefresh(origin, workspaceId);
      }

      return rulesSource.rules(origin, workspaceId);
    },
  }));
  return recorderPromise;
}

/** The account on each server, cached briefly so the popup's status polling does not call the server each time. */
const accounts = new Map<string, { me: Me | undefined; problem?: string; at: number }>();
const ACCOUNT_CACHE_MS = 60_000;

async function account(origin: string, refresh = false): Promise<{ me: Me | undefined; problem?: string }> {
  const cached = accounts.get(origin);
  if (!refresh && cached && Date.now() - cached.at < ACCOUNT_CACHE_MS) {
    return cached;
  }

  let entry: { me: Me | undefined; problem?: string; at: number };
  try {
    entry = { me: await api.me(origin), at: Date.now() };
  } catch (error) {
    entry = error instanceof NotSignedInError
      ? { me: undefined, at: Date.now() }
      : { me: undefined, problem: error instanceof ApiError ? error.message : 'The server could not be reached.', at: Date.now() - ACCOUNT_CACHE_MS + 5_000 };
  }

  accounts.set(origin, entry);
  return entry;
}

/** Picks a workspace the person can record in when none is chosen yet. */
async function ensureWorkspace(origin: string, me: Me): Promise<void> {
  const chosen = await settings.workspace(origin);
  if (chosen && me.workspaces.some((w) => w.id === chosen)) {
    return;
  }

  const recordable = me.workspaces.find((w) => ['Owner', 'Admin', 'Editor'].includes(w.role)) ?? me.workspaces[0];
  await settings.setWorkspace(origin, recordable?.id);
}

/** How old a kept workspace policy may be before the popup's status fetches it again (it is fetched at every start anyway). */
const POLICY_MAX_AGE_MS = 10 * 60_000;
const policyRefreshing = new Set<string>();

/** ADM-08: the organisation's server, if it set one and locked it (no other can be added or chosen). */
async function managedServer(): Promise<string | undefined> {
  return lockedServer(await rulesSource.managed());
}

async function status(): Promise<Status> {
  const result: Status = { servers: await settings.servers(), uploads: await (await uploads()).statuses(), redirectUri };
  const managed = await rulesSource.managed();
  if (managed.serverUrl) {
    result.managedServer = managed.serverUrl;
    if (managed.lockServerUrl === false) {
      result.managedServerUnlocked = true;
    }
  }

  const origin = await settings.activeServer();
  if (origin) {
    const server: ServerStatus = { origin, signedIn: false, workspaces: [] };
    if (await auth.isSignedIn(origin)) {
      const { me, problem } = await account(origin);
      if (me) {
        await ensureWorkspace(origin, me);
        server.signedIn = true;
        server.user = { name: me.displayName, email: me.email };
        server.workspaces = me.workspaces;
        if (me.colourMode) {
          server.colourMode = me.colourMode;
        }

        const workspaceId = await settings.workspace(origin);
        if (workspaceId) {
          server.workspaceId = workspaceId;
          const rules = await rulesSource.rules(origin, workspaceId);
          if (rules.strictBy) {
            server.strict = rules.strictBy;
          }

          // ADR 0047: a policy kept for a while is fetched again, in the background, while the popup is open.
          if (!policyRefreshing.has(`${origin} ${workspaceId}`) && !(await rulesSource.isFresh(origin, workspaceId, POLICY_MAX_AGE_MS))) {
            policyRefreshing.add(`${origin} ${workspaceId}`);
            void rulesSource.tryRefresh(origin, workspaceId).finally(() => policyRefreshing.delete(`${origin} ${workspaceId}`));
          }
        }
      } else if (problem) {
        server.signedIn = true;
        server.problem = problem;
      }
    }

    result.server = server;
  }

  const recording = await (await recorder()).status();
  if (recording) {
    result.recording = recording;
  }

  return result;
}

function managedStatus(managed: ManagedSettings): ManagedStatus {
  return {
    ...(managed.serverUrl ? { serverUrl: managed.serverUrl } : {}),
    strictMode: managed.strictMode === true,
    blockedSites: managed.blockedSites,
    allowedSites: managed.allowedSites,
    selectors: managed.selectors.length,
  };
}

/** CAP-16, PRV-04 and ADM-08: the person's own settings, with what the organisation and the workspace already require. */
async function personal(): Promise<PersonalStatus> {
  const [mine, managed, sidePanelAddress] = await Promise.all([settings.personal(), rulesSource.managed(), settings.sidePanelAddress()]);
  const origin = await settings.activeServer();
  const workspaceId = origin ? await settings.workspace(origin) : undefined;
  const workspace = origin && workspaceId ? await rulesSource.workspacePolicy(origin, workspaceId) : undefined;
  return {
    ...mine,
    sidePanelAddress,
    managed: managedStatus(managed),
    workspaceStrict: workspace?.strictMode === true,
    workspaceBlockedSites: workspace?.blockedSites ?? [],
    workspaceAllowedSites: workspace?.allowedSites ?? [],
  };
}

/** GUI-01 and GUI-02: the library API of the server and workspace in use, for the side panel. */
async function guideApi(): Promise<GuideApi> {
  const origin = await requireServer();
  const workspaceId = await settings.workspace(origin);
  if (!workspaceId) {
    throw new RecorderError('Choose a workspace in the extension options first.');
  }

  return { listGuides: (query) => api.listGuides(origin, workspaceId, query) };
}

async function command(message: CommandMessage): Promise<unknown> {
  switch (message.kind) {
    case 'nabu/status':
      return status();
    case 'nabu/start':
      if (message.tabId === undefined) {
        throw new RecorderError('Open the page you want to record first.');
      }

      return (await recorder()).start(message.tabId, { countdown: message.countdown === true });
    case 'nabu/pause':
      return (await recorder()).pause();
    case 'nabu/resume':
      return (await recorder()).resume();
    case 'nabu/stop':
      return (await recorder()).stop();
    case 'nabu/cancel-countdown':
      return (await recorder()).cancelCountdown();
    case 'nabu/delete-last':
      return (await recorder()).deleteLast();
    case 'nabu/screenshot':
      return (await recorder()).takeScreenshot();
    case 'nabu/retry-upload': {
      const id = message.id ?? (await (await recordings()).waiting()).find((r) => r.phase === 'failed')?.id;
      if (!id) {
        throw new RecorderError('There is no upload to retry.');
      }

      return (await uploads()).retry(id);
    }
    case 'nabu/discard': {
      // Without an id: the recording being made.
      const active = await (await recordings()).active();
      if (message.id === undefined || message.id === active?.id) {
        return (await recorder()).discard();
      }

      return (await uploads()).discard(message.id);
    }
    case 'nabu/add-server': {
      const origin = normaliseServer(message.origin);
      const managed = await managedServer();
      if (managed && origin !== managed) {
        throw new RecorderError('Your organisation set the Nabu server this extension uses.');
      }

      if (!(await chrome.permissions.contains({ origins: [`${origin}/*`] }))) {
        throw new RecorderError('Allow the extension to reach this server, then try again.');
      }

      const info = await api.serverInfo(origin);
      if (info.product !== 'Nabu') {
        throw new RecorderError('This address is not a Nabu server.');
      }

      await settings.addServer(origin);
      await syncBridge();
      return origin;
    }
    case 'nabu/remove-server':
      if (await managedServer()) {
        throw new RecorderError('Your organisation set the Nabu server this extension uses.');
      }

      await auth.signOut(message.origin);
      accounts.delete(message.origin);
      await settings.removeServer(message.origin);
      await syncBridge();
      return undefined;
    case 'nabu/use-server': {
      const managed = await managedServer();
      if (managed && message.origin !== managed) {
        throw new RecorderError('Your organisation set the Nabu server this extension uses.');
      }

      return settings.useServer(message.origin);
    }
    case 'nabu/sign-in': {
      const origin = await requireServer();
      await auth.signIn(origin);
      const { me, problem } = await account(origin, true);
      if (!me) {
        throw new RecorderError(problem ?? 'Signed in, but your account could not be loaded.');
      }

      await ensureWorkspace(origin, me);
      const workspaceId = await settings.workspace(origin);
      if (workspaceId) {
        // ADR 0047: the workspace's recording policy, kept for recordings started without a network.
        await rulesSource.tryRefresh(origin, workspaceId);
      }

      // CAP-09: uploads that waited for this sign-in continue.
      await (await uploads()).signedIn(origin);
      return undefined;
    }
    case 'nabu/sign-out': {
      const origin = await requireServer();
      await auth.signOut(origin);
      accounts.delete(origin);
      return undefined;
    }
    case 'nabu/select-workspace': {
      const origin = await requireServer();
      const { me } = await account(origin);
      if (!me?.workspaces.some((w) => w.id === message.workspaceId)) {
        throw new RecorderError('You are not a member of that workspace.');
      }

      await settings.setWorkspace(origin, message.workspaceId);
      await rulesSource.tryRefresh(origin, message.workspaceId);
      return undefined;
    }
    case 'nabu/personal':
      return personal();
    case 'nabu/save-personal':
      await settings.setPersonal({ strictMode: message.strictMode === true, blockedSites: message.blockedSites, allowedSites: message.allowedSites });
      if (message.sidePanelAddress) {
        await settings.setSidePanelAddress(message.sidePanelAddress);
      }

      await (await recorder()).refreshRules();
      return personal();
    case 'nabu/guides-for-site':
      return guidesForSite(await guideApi(), message.url, await settings.sidePanelAddress());
    case 'nabu/search-guides':
      return searchGuides(await guideApi(), message.query);
    case 'nabu/capture-choices':
      return stepCapture.choices(message.token);
    case 'nabu/capture-choose':
      return stepCapture.choose(message.token, message.tabId);
    case 'nabu/capture-cancel':
      return stepCapture.cancel(message.token);
  }
}

/**
 * CAP-12 and CAP-17: the keyboard shortcuts (chrome://extensions/shortcuts). Start (with the countdown) or stop, a
 * screenshot step, and deleting the last step. When one cannot be done (not set up, nothing recording), the popup
 * opens to say why, where the browser allows it.
 */
async function shortcut(name: string, tab: chrome.tabs.Tab | undefined): Promise<void> {
  const r = await recorder();
  try {
    switch (name) {
      case 'toggle-recording': {
        const current = await r.status();
        if (current?.phase === 'countdown') {
          await r.cancelCountdown();
        } else if (current) {
          await r.stop();
        } else if (tab?.id !== undefined && (await chrome.permissions.contains({ origins: ALL_SITES }))) {
          await r.start(tab.id, { countdown: true });
        } else {
          // The first recording asks for access to the pages it records, which only the popup can do.
          await openPopup();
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
    await openPopup();
  }
}

async function openPopup(): Promise<void> {
  try {
    await chrome.action.openPopup();
  } catch {
    // Older browsers only let a click open the popup; the badge still shows the state.
  }
}

async function requireServer(): Promise<string> {
  const origin = await settings.activeServer();
  if (!origin) {
    throw new RecorderError('Add your Nabu server first.');
  }

  return origin;
}

/**
 * ADM-08: the server the organisation set is the one in use, once the person connected to it (which asks the browser
 * to let Nabu reach it); no other server can be added or chosen. With `lockServerUrl` false (ADR 0082) it is only
 * suggested: it is used while no other server is.
 */
async function applyManagedServer(): Promise<void> {
  const server = managedServerToUse(await rulesSource.managed(), await settings.servers(), await settings.activeServer());
  if (server) {
    await settings.useServer(server);
  }
}

function isExtensionPage(sender: chrome.runtime.MessageSender): boolean {
  return sender.id === chrome.runtime.id && (sender.url ?? '').startsWith(chrome.runtime.getURL(''));
}

function errorMessage(error: unknown): string {
  if (error instanceof RecorderError || error instanceof SignInError || error instanceof ApiError) {
    return error.message;
  }

  return error instanceof Error && error.message ? error.message : 'Something went wrong.';
}

chrome.runtime.onMessage.addListener((message: Message, sender, sendResponse) => {
  if (message.kind === 'nabu/bridge-hello' || message.kind === 'nabu/bridge-capture') {
    // EDT-10 (ADR 0076): only from the bridge, in the top page of a tab; StepCapture checks the page is a server's.
    const tab = sender.tab;
    if (sender.id !== chrome.runtime.id || tab?.id === undefined || sender.frameId !== 0 || isExtensionPage(sender)) {
      return false;
    }

    const url = sender.url ?? tab.url ?? '';
    const work = message.kind === 'nabu/bridge-hello'
      ? stepCapture.hello(url)
      : stepCapture.request({ tabId: tab.id, windowId: tab.windowId, frameId: 0, url, incognito: tab.incognito }, message);
    work.then(
      (value) => sendResponse({ ok: true, value } satisfies Reply<unknown>),
      (error: unknown) => sendResponse({ ok: false, error: errorMessage(error) } satisfies Reply<unknown>),
    );
    return true;
  }

  if (message.kind === 'nabu/bridge-result') {
    return false;
  }

  if (message.kind === 'nabu/frame-hello') {
    // CAP-14 (ADR 0076): the recorder loaded itself into a frame; it records only in a recorded tab the rules allow.
    if (sender.id !== chrome.runtime.id || sender.tab?.id === undefined || sender.frameId === undefined || isExtensionPage(sender)) {
      return false;
    }

    const { id } = sender.tab;
    const frameId = sender.frameId;
    void recorder()
      .then((r) => r.frameHello(id, frameId))
      .then(
        (rules) => sendResponse((rules ? { record: true, config: configOf(rules), frameId } : { record: false }) satisfies FrameHelloReply),
        () => sendResponse({ record: false } satisfies FrameHelloReply),
      );
    return true;
  }

  if (message.kind === 'nabu/captured' || message.kind === 'nabu/overlay-action') {
    // Only from the content script in a tab (CAP-14: in any of its frames; the overlay is in the top frame only); the
    // recorder checks the tab is being recorded and the frame may be.
    if (sender.id === chrome.runtime.id && sender.tab?.id !== undefined && sender.frameId !== undefined && !isExtensionPage(sender)) {
      const { id, windowId } = sender.tab;
      const frameId = sender.frameId;
      if (message.kind === 'nabu/captured') {
        void recorder().then((r) => r.onCaptured(message, id, windowId, frameId));
      } else if (frameId === 0) {
        void recorder().then((r) => r.onOverlayAction(message, id));
      }
    }

    return false;
  }

  if (message.kind === 'nabu/detach' || message.kind === 'nabu/indicator' || message.kind === 'nabu/conceal' || message.kind === 'nabu/reveal' || message.kind === 'nabu/measure' || !isExtensionPage(sender)) {
    return false;
  }

  command(message).then(
    (value) => sendResponse({ ok: true, value } satisfies Reply<unknown>),
    (error: unknown) => sendResponse({ ok: false, error: errorMessage(error) } satisfies Reply<unknown>),
  );
  return true;
});

chrome.tabs.onUpdated.addListener((tabId, change, tab) => {
  if (change.url !== undefined || change.status !== undefined) {
    void recorder().then((r) => r.onTabUpdated(tabId, change, tab));
  }
});

// CAP-14: a frame of a recorded tab that loads after the page (or loads another page) gets the recorder too.
chrome.webNavigation?.onCompleted.addListener((details) => {
  if (details.frameId !== 0) {
    void recorder().then((r) => r.onFrameLoaded(details.tabId, details.frameId));
  }
});

chrome.tabs.onCreated.addListener((tab) => {
  void recorder().then((r) => r.onTabCreated(tab));
});

// CAP-11: the person moves to another tab, or another window.
chrome.tabs.onActivated.addListener(({ tabId }) => {
  void recorder().then((r) => r.onTabActivated(tabId));
});

chrome.windows.onFocusChanged.addListener((windowId) => {
  if (windowId !== chrome.windows.WINDOW_ID_NONE) {
    void recorder().then((r) => r.onWindowFocused(windowId));
  }
});

chrome.tabs.onRemoved.addListener((tabId) => {
  void recorder().then((r) => r.onTabRemoved(tabId));
  void stepCapture.onTabRemoved(tabId);
});

// EDT-10: the chooser's window closed without a choice.
chrome.windows.onRemoved.addListener((windowId) => {
  void stepCapture.onWindowRemoved(windowId);
});

// EDT-10: access to a server's pages granted or taken back: the bridge follows.
chrome.permissions.onAdded?.addListener(() => void syncBridge());
chrome.permissions.onRemoved?.addListener(() => void syncBridge());

chrome.commands.onCommand.addListener((name, tab) => {
  void shortcut(name, tab);
});

// CAP-09: the alarm set for the next retry, and the network coming back.
chrome.alarms.onAlarm.addListener((alarm) => {
  if (alarm.name === UPLOAD_ALARM) {
    void uploads().then((queue) => queue.kick());
  }
});

addEventListener('online', () => {
  void uploads().then((queue) => queue.online());
});

// ADM-08 and CAP-16: a change of the organisation's policy, or of the person's own settings, applies at once.
chrome.storage.onChanged.addListener((changes, area) => {
  if (area === 'managed' || (area === 'local' && 'personal' in changes)) {
    void recorder().then((r) => r.refreshRules());
  }

  if (area === 'managed') {
    void applyManagedServer();
  }
});

chrome.runtime.onInstalled.addListener((details) => {
  if (details.reason === 'install') {
    void chrome.runtime.openOptionsPage();
  }
});

// Every time the service worker starts: restore the badge, and continue uploads that are due or were interrupted.
void recorder().then((r) => r.resumePending());
void uploads().then((queue) => queue.kick());
void applyManagedServer();
void syncBridge();
