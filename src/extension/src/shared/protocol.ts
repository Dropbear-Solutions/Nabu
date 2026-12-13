/**
 * The recording format shared with the server (event format versions 1 and 2, ADR 0012 and ADR 0045) and the messages
 * exchanged between the content script, the service worker and the extension's pages.
 */
import type { DetectionOptions } from './detectors';
import type { Wording } from './i18n';

/** Event format version 1: what v0.1 servers take, numbered 1..n at upload. */
export const EVENT_VERSION = 1;

/** Event format version 2 (recording API v1.1): the step's id is in the address and its order in the event. */
export const EVENT_VERSION_2 = 2;

export type RecordedEventType = 'click' | 'doubleClick' | 'input' | 'select' | 'check' | 'navigate' | 'keyPress' | 'switchTab' | 'screenshot';

/** The kinds of event a v0.1 server knows; the others need recording API v1.1. */
export const VERSION_1_TYPES: ReadonlySet<RecordedEventType> = new Set(['click', 'doubleClick', 'input', 'select', 'check', 'navigate']);

/** A rectangle in CSS pixels of the viewport. */
export interface CssRect {
  x: number;
  y: number;
  width: number;
  height: number;
}

/** The size of a page's (or a frame's) viewport in CSS pixels. */
export interface Viewport {
  width: number;
  height: number;
}

/** CAP-03: the element an event happened on. */
export interface TargetInfo {
  tag: string;
  role?: string;
  label?: string;
  text?: string;
  selector?: string;
  inputType?: string;
  autocomplete?: string;
  boundingBox?: CssRect;
}

/**
 * CAP-26: a key and the modifiers held with it. The key is a letter or digit (upper case), a punctuation key or a named
 * key such as Enter or F5, never a character typed as text.
 */
export interface KeyCombination {
  key: string;
  ctrl: boolean;
  alt: boolean;
  shift: boolean;
  meta: boolean;
}

/** An event as the content script or the service worker observed it, before it is numbered. */
export interface CapturedEvent {
  type: RecordedEventType;
  timestamp: string;
  url?: string;
  title?: string;
  viewport?: { width: number; height: number };
  devicePixelRatio: number;
  target?: TargetInfo;
  /** Input only, and never for a password or one-time-code field (PRV-01). */
  value?: string;
  /** Input only: a password or one-time-code field whose value was not recorded. */
  masked?: boolean;
  option?: string;
  checked?: boolean;
  /** Key press only (CAP-26). Never recorded in a password field (PRV-01). */
  keys?: KeyCombination;
  /** Key press only: the operating system, which names some keys differently (mac, windows, linux, chromeos). */
  platform?: string;
  /** CAP-26: Enter in a text field that submitted its form ("Press Enter to submit"). */
  submits?: boolean;
  /**
   * CAP-14 (ADR 0076), click only: the person went into a frame whose page Nabu could not reach (another site's frame
   * the browser would not let it into), so what they did inside it is not known. Uploaded with the step.
   */
  frameNotReached?: boolean;
  /**
   * CAP-14, content script → service worker only: the focus went into this frame element, which may show a frame the
   * recorder does not run in. The service worker decides, and never stores or uploads this.
   */
  enteredFrame?: { frameId?: number; url?: string };
}

/** An event as uploaded to a v0.1 server: numbered from 1 within the recording. */
export interface RecordedEvent extends CapturedEvent {
  version: typeof EVENT_VERSION;
  sequence: number;
}

/** An event as uploaded with recording API v1.1: its id is in the address, its place in the recording here. */
export interface RecordedEventV2 extends CapturedEvent {
  version: typeof EVENT_VERSION_2;
  order: number;
}

/** Content script → service worker. */
export interface CapturedMessage {
  kind: 'nabu/captured';
  event: CapturedEvent;
  /** Take a screenshot of the visible tab for this event. */
  screenshot: boolean;
}

/** Content script → service worker: a button of the recording indicator, or Esc during the countdown (CAP-13). */
export interface OverlayActionMessage {
  kind: 'nabu/overlay-action';
  action: 'pause' | 'resume' | 'stop' | 'cancel-countdown';
}

/**
 * Content script → service worker (ADR 0076): the recorder loaded itself as a frame's document started, and asks
 * whether its frame is being recorded.
 */
export interface FrameHelloMessage {
  kind: 'nabu/frame-hello';
}

/** The service worker's answer to a {@link FrameHelloMessage}: record, with these settings, or do nothing. */
export type FrameHelloReply = { record: true; config: ContentConfig; frameId: number } | { record: false };

/**
 * EDT-10 (ADR 0076): "Capture for step N" in the guide editor of the person's Nabu server. The page and the bridge
 * (the extension's content script on the server's own pages) talk with window.postMessage, within the page's window
 * and origin only.
 */
export const PAGE_SOURCE = 'nabu-page';
export const EXTENSION_SOURCE = 'nabu-extension';

/** The editor page → the bridge: is the extension here, and capture a tab for a step. */
export type PageToExtension =
  | { source: typeof PAGE_SOURCE; type: 'hello' }
  | { source: typeof PAGE_SOURCE; type: 'capture'; requestId: string; workspaceId: string; step: number };

/** The bridge → the editor page. `image` is a PNG data URL, already blurred as the workspace's rules ask. */
export type ExtensionToPage =
  | { source: typeof EXTENSION_SOURCE; type: 'ready'; signedIn: boolean }
  | { source: typeof EXTENSION_SOURCE; type: 'captured'; requestId: string; image: string }
  | { source: typeof EXTENSION_SOURCE; type: 'capture-failed'; requestId: string; reason: 'cancelled' | 'refused'; message?: string };

/** The bridge → the service worker: whether the extension is signed in to the page's server. */
export interface BridgeHelloMessage {
  kind: 'nabu/bridge-hello';
}

/** The bridge → the service worker, after a click on "Capture for step N": open the tab chooser. */
export interface BridgeCaptureMessage {
  kind: 'nabu/bridge-capture';
  requestId: string;
  workspaceId: string;
  step: number;
}

/** The service worker → the bridge in the editor's tab: the screenshot, or why there is none. */
export interface BridgeResultMessage {
  kind: 'nabu/bridge-result';
  requestId: string;
  image?: string;
  failed?: 'cancelled' | 'refused';
  message?: string;
}

/** EDT-10: the tabs the chooser offers for a step's screenshot. */
export interface CaptureChoices {
  /** The Nabu server asking, as a host. */
  server: string;
  step: number;
  tabs: { id: number; title: string; host: string; allowed: boolean }[];
}

/** Service worker → content script. */
export interface DetachMessage {
  kind: 'nabu/detach';
}

/**
 * Service worker → content script (CAP-13): what the page shows. A countdown before recording starts, the recording
 * indicator, or nothing.
 */
export interface IndicatorMessage {
  kind: 'nabu/indicator';
  phase: 'countdown' | 'recording' | 'paused' | 'none';
  /** Countdown: the seconds left. */
  seconds?: number;
  /** Recording or paused: the steps so far. */
  steps?: number;
}

/**
 * Service worker → content script: hide everything Nabu shows in the page before a screenshot (CAP-13). The content
 * script answers once a frame without it has been painted.
 */
export interface ConcealMessage {
  kind: 'nabu/conceal';
}

/** Service worker → content script: the screenshot is taken; show again what was hidden. */
export interface RevealMessage {
  kind: 'nabu/reveal';
}

/** The content script's answer to a {@link ConcealMessage}. */
export interface ConcealReply {
  concealed: true;
}

/**
 * Service worker → content script, in every recorded frame (PRV-04, PRV-05, CAP-14): what to blur in a screenshot of
 * this frame, and where the frames it embeds are. With `framesOnly`, only where the frames are (to place an event).
 */
export interface MeasureMessage {
  kind: 'nabu/measure';
  /** PRV-05: CSS selectors whose elements are always blurred. */
  selectors: string[];
  /** PRV-04: strict mode, with the detectors it runs; undefined when strict mode is off. */
  strict?: DetectionOptions;
  framesOnly?: boolean;
}

/** A frame element (iframe or frame) in a document: the frame's id, and its content box in the document's viewport. */
export interface FrameBox {
  frameId: number;
  box: CssRect;
  /** The frame element's selector, to prefix the selectors of events inside it (CAP-14). */
  selector?: string;
}

/** The content script's answer to a {@link MeasureMessage}, in this frame's viewport. */
export interface MeasureReply {
  rects: CssRect[];
  frames: FrameBox[];
  viewport: Viewport;
  /** False when the frame could not be checked all through (strict mode then blurs it whole). */
  complete: boolean;
}

/** The settings the content script needs from the start, set before it runs (ADR 0047). */
export interface ContentConfig {
  /** PRV-05: CSS selectors whose elements' text is left out of steps (and which are blurred in screenshots). */
  selectors: string[];
}

/** Extension pages (popup, options) → service worker. */
export type CommandMessage =
  | { kind: 'nabu/status' }
  | { kind: 'nabu/start'; tabId?: number; countdown?: boolean }
  | { kind: 'nabu/pause' }
  | { kind: 'nabu/resume' }
  | { kind: 'nabu/stop' }
  | { kind: 'nabu/cancel-countdown' }
  | { kind: 'nabu/delete-last' }
  | { kind: 'nabu/screenshot' }
  | { kind: 'nabu/retry-upload'; id?: string }
  | { kind: 'nabu/discard'; id?: string }
  | { kind: 'nabu/add-server'; origin: string }
  | { kind: 'nabu/remove-server'; origin: string }
  | { kind: 'nabu/use-server'; origin: string }
  | { kind: 'nabu/sign-in' }
  | { kind: 'nabu/sign-out' }
  | { kind: 'nabu/select-workspace'; workspaceId: string }
  | { kind: 'nabu/personal' }
  | { kind: 'nabu/save-personal'; strictMode: boolean; blockedSites: string[]; allowedSites: string[]; sidePanelAddress?: SidePanelAddress }
  | { kind: 'nabu/guides-for-site'; url: string }
  | { kind: 'nabu/search-guides'; query: string }
  | { kind: 'nabu/capture-choices'; token: string }
  | { kind: 'nabu/capture-choose'; token: string; tabId: number }
  | { kind: 'nabu/capture-cancel'; token: string };

export type Message = CapturedMessage | OverlayActionMessage | FrameHelloMessage | BridgeHelloMessage | BridgeCaptureMessage | BridgeResultMessage
  | DetachMessage | IndicatorMessage | ConcealMessage | RevealMessage | MeasureMessage | CommandMessage;

/**
 * Where a recording is. While it is being made: countdown, recording or paused (one at a time). Then it waits on this
 * computer until the server confirms its guide (CAP-09, NFR-06): queued (for its turn, the network or the server),
 * uploading, generating, or failed (the person has to act: retry or discard).
 */
export type RecordingPhase = 'countdown' | 'recording' | 'paused' | 'queued' | 'uploading' | 'generating' | 'failed';

export interface WorkspaceInfo {
  id: string;
  name: string;
  role: string;
}

export interface ServerStatus {
  origin: string;
  signedIn: boolean;
  user?: { name: string; email: string };
  workspaces: WorkspaceInfo[];
  workspaceId?: string;
  /** Why the account could not be loaded, if it could not. */
  problem?: Wording;
  /** PRV-04: recordings into this workspace are in strict mode, and why (see RecordingRules.strictBy). */
  strict?: 'organisation' | 'workspace' | 'person' | 'unconfirmed';
  /** BRD-06 (ADR 0049): the person's colour mode in the web app (System, Light or Dark). */
  colourMode?: string;
}

/** ADM-08 (ADR 0047): what the organisation set for the extension through browser policy, for the options page. */
export interface ManagedStatus {
  serverUrl?: string;
  strictMode: boolean;
  blockedSites: string[];
  allowedSites: string[];
  selectors: number;
}

/**
 * GUI-01 (ADR 0076): what the side panel sends to the server to find a page's guides: the host name only (the default)
 * or the page's address too, without its query and fragment.
 */
export type SidePanelAddress = 'host' | 'page';

/** CAP-16 and PRV-04: the person's own settings, and what the organisation and the workspace already require. */
export interface PersonalStatus {
  strictMode: boolean;
  blockedSites: string[];
  allowedSites: string[];
  /** GUI-01 (ADR 0076). */
  sidePanelAddress: SidePanelAddress;
  managed: ManagedStatus;
  /** The workspace being recorded into requires strict mode. */
  workspaceStrict: boolean;
  /** The workspace's own blocked and allowed sites, to show next to the person's. */
  workspaceBlockedSites: string[];
  workspaceAllowedSites: string[];
}

/** GUI-01 and GUI-02 (ADR 0049): a guide as the side panel lists it. */
export interface GuideSummary {
  id: string;
  title: string;
  status: string;
  sourceDomain?: string;
  /** GUI-01 (ADR 0076): the guide has a step on the page in front (when its address was sent). */
  onPage?: boolean;
  owner: string;
  stepCount: number;
  updatedUtc: string;
}

/** GUI-01 and GUI-02: the side panel's lists, or why there are none. */
export interface GuideList {
  guides: GuideSummary[];
  total: number;
  /** The host the list is for (GUI-01), when it is about a site. */
  site?: string;
}

/** The recording being made. */
export interface RecordingStatus {
  phase: 'countdown' | 'recording' | 'paused';
  steps: number;
  /** What the newest step did, such as "Click “Save”" (L10N-01: put into words by the popup). */
  lastAction?: Wording;
  /** CAP-16 (ADR 0076): paused by itself on a site Nabu never records; it resumes when the person leaves the site. */
  pausedOnSite?: boolean;
}

/** CAP-09: a recording waiting on this computer for the server to confirm its guide. */
export interface UploadStatus {
  id: string;
  phase: 'queued' | 'uploading' | 'generating' | 'failed';
  startedAt: string;
  /** The server it goes to (host only). */
  server: string;
  steps: number;
  /** Steps the server has, and how far the screenshot being sent is (0 to 1). */
  uploaded: number;
  imageProgress?: number;
  /** Why the last attempt failed. */
  error?: Wording;
  /** Queued: when the next automatic attempt is (milliseconds since 1970). */
  nextAttemptAt?: number;
  /** The first page of the recording, to tell recordings apart. */
  title?: string;
}

export interface Status {
  servers: string[];
  server?: ServerStatus;
  recording?: RecordingStatus;
  uploads: UploadStatus[];
  redirectUri: string;
  /** ADM-08: the server the organisation set, which the person cannot change unless `managedServerUnlocked`. */
  managedServer?: string;
  /** ADM-08 (ADR 0082): the organisation's server is only suggested (`lockServerUrl` false): any server may be used. */
  managedServerUnlocked?: true;
}

/**
 * The background's answer to a command. A failure has the words the background put it in and, for an error of the
 * extension's own, its wording, which the page puts into words itself (L10N-01).
 */
export type Reply<T = undefined> = { ok: true; value: T } | { ok: false; error: string; wording?: Wording };
