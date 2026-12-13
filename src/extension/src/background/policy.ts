import { DEFAULT_DETECTION, maskSensitive, type CustomPattern, type DetectionOptions } from '../shared/detectors';
import type { CapturedEvent } from '../shared/protocol';
import { cleanSites, type SiteRules } from '../shared/sites';
import { normaliseServer } from './settings';

/**
 * ADR 0047: what a recording must respect, put together from three sources, each of which can only make recording
 * stricter: the organisation's managed settings (ADM-08, set by browser policy), the workspace's recording policy
 * (PRV-04, PRV-05, CAP-16, from the server) and the person's own settings (in the extension's options).
 */
export interface RecordingRules {
  /** CAP-16: blocked sites from every source; and each source's allowed sites, all of which a page must match. */
  sites: SiteRules;
  /**
   * PRV-04: strict mode, and why: the organisation, the workspace or the person asked for it, or the workspace's policy
   * has not been read yet (`unconfirmed`).
   */
  strict: boolean;
  strictBy?: StrictSource;
  /** PRV-05: CSS selectors whose elements are always blurred, and whose text stays out of steps. */
  selectors: string[];
  /** The detectors strict mode runs: the workspace's choices, or the server's defaults without a workspace policy. */
  detection: DetectionOptions;
}

export type StrictSource = 'organisation' | 'workspace' | 'person' | 'unconfirmed';

export const NO_RULES: RecordingRules = { sites: { blocked: [], allowed: [] }, strict: false, selectors: [], detection: DEFAULT_DETECTION };

/** PRV-04, PRV-05, CAP-16: a workspace's recording policy, as GET /api/v1/recordings/policy returns it (ADR 0047). */
export interface WorkspacePolicy {
  strictMode: boolean;
  detection: DetectionOptions;
  selectors: string[];
  windowNames: string[];
  blockedSites: string[];
  allowedSites: string[];
}

/** ADM-08: what an organisation sets for the extension through browser policy (chrome.storage.managed). */
export interface ManagedSettings {
  /** The server, which the person then cannot change, unless `lockServerUrl` is false. */
  serverUrl?: string;
  /**
   * ADM-08 (ADR 0082): set, as false, only with a server and when the policy's `lockServerUrl` is false. The server is
   * then only the one suggested: the person may add, choose and remove servers. Not set: the server is locked.
   */
  lockServerUrl?: false;
  /** Strict mode for everyone; false or missing leaves the choice to the workspace and the person. */
  strictMode?: boolean;
  blockedSites: string[];
  allowedSites: string[];
  selectors: string[];
}

/** CAP-16 and PRV-04: the person's own settings, in the extension's options. */
export interface PersonalSettings {
  strictMode: boolean;
  blockedSites: string[];
  allowedSites: string[];
}

export const NO_MANAGED: ManagedSettings = { blockedSites: [], allowedSites: [], selectors: [] };
export const NO_PERSONAL: PersonalSettings = { strictMode: false, blockedSites: [], allowedSites: [] };

/**
 * ADM-08 (ADR 0047): the rules of a recording. Every source can only add strictness: a site blocked anywhere is
 * blocked; each source's allowed sites narrow where recording happens (a page must be on every list that has any);
 * strict mode is on when any source turns it on; selector rules add up. The detectors are the workspace's.
 *
 * `workspace` is undefined when there is no workspace policy (a server older than it), and `'unknown'` when the server
 * has one that this computer has not read yet (never reached since this version was installed). The workspace may
 * require strict mode, so it is on until the policy is read, with the server's default detectors.
 */
export function mergeRules(managed: ManagedSettings, workspace: WorkspacePolicy | 'unknown' | undefined, personal: PersonalSettings): RecordingRules {
  const unique = (lists: string[][]): string[] => [...new Set(lists.flat())];
  const known = workspace === 'unknown' ? undefined : workspace;
  const strictBy: StrictSource | undefined = managed.strictMode
    ? 'organisation'
    : known?.strictMode ? 'workspace' : personal.strictMode ? 'person' : workspace === 'unknown' ? 'unconfirmed' : undefined;
  return {
    sites: {
      blocked: unique([managed.blockedSites, known?.blockedSites ?? [], personal.blockedSites]),
      allowed: [managed.allowedSites, known?.allowedSites ?? [], personal.allowedSites].filter((list) => list.length > 0),
    },
    strict: strictBy !== undefined,
    ...(strictBy ? { strictBy } : {}),
    selectors: unique([managed.selectors, known?.selectors ?? []]),
    detection: known?.detection ?? DEFAULT_DETECTION,
  };
}

/** ADM-08: the server the organisation set and locked, which is the only one the person may add or choose. */
export function lockedServer(managed: ManagedSettings): string | undefined {
  return managed.lockServerUrl === false ? undefined : managed.serverUrl;
}

/**
 * ADM-08 (ADR 0082): the server to switch to when the policy is read, if any. A locked server is always the one in
 * use once the person has connected to it; a suggested one (`lockServerUrl` false) only while no other is in use.
 */
export function managedServerToUse(managed: ManagedSettings, servers: string[], active: string | undefined): string | undefined {
  const server = managed.serverUrl;
  if (!server || !servers.includes(server) || server === active) {
    return undefined;
  }

  return managed.lockServerUrl === false && active !== undefined ? undefined : server;
}

/** The workspace's policy from the server's answer; undefined for anything that is not one. */
export function parseWorkspacePolicy(json: unknown): WorkspacePolicy | undefined {
  if (!isObject(json)) {
    return undefined;
  }

  const detectors = isObject(json['detectors']) ? json['detectors'] : {};
  const flag = (name: string): boolean => detectors[name] !== false;
  const sites = isObject(json['sites']) ? json['sites'] : {};
  return {
    strictMode: json['strictMode'] === true,
    detection: {
      emails: flag('emails'),
      phones: flag('phones'),
      cardNumbers: flag('cardNumbers'),
      ibans: flag('ibans'),
      apiKeys: flag('apiKeys'),
      nationalIdFormats: strings(detectors['nationalIdFormats'], 50) ?? [...DEFAULT_DETECTION.nationalIdFormats],
      patterns: patterns(detectors['patterns']),
    },
    selectors: selectors(json['selectors']),
    windowNames: strings(json['windowNames'], 500) ?? [],
    blockedSites: cleanSites(sites['blocked']),
    allowedSites: cleanSites(sites['allowed']),
  };
}

/**
 * ADM-08: the organisation's settings from chrome.storage.managed, as described in managed_schema.json; anything not
 * of the right shape is left out.
 */
export function parseManaged(raw: Record<string, unknown> | undefined): ManagedSettings {
  if (!raw) {
    return NO_MANAGED;
  }

  let serverUrl: string | undefined;
  if (typeof raw['serverUrl'] === 'string' && raw['serverUrl'].trim()) {
    try {
      serverUrl = normaliseServer(raw['serverUrl']);
    } catch {
      // Not an address the extension can use: as if it were not set.
    }
  }

  return {
    ...(serverUrl ? { serverUrl } : {}),
    // Only false unlocks it: true, anything else and not set keep the organisation's server locked.
    ...(serverUrl && raw['lockServerUrl'] === false ? { lockServerUrl: false as const } : {}),
    ...(raw['strictMode'] === true ? { strictMode: true } : {}),
    blockedSites: cleanSites(raw['blockedSites']),
    allowedSites: cleanSites(raw['allowedSites']),
    selectors: selectors(raw['selectorRules']),
  };
}

/**
 * PRV-04: in strict mode, sensitive text in what a step says is masked on this computer, before it is kept or
 * uploaded: typed values, the chosen option, the element's label and text, the page's address and title.
 */
export function maskEvent(event: CapturedEvent, detection: DetectionOptions): CapturedEvent {
  const mask = (text: string | undefined): string | undefined => (text === undefined ? undefined : maskSensitive(text, detection));
  const masked: CapturedEvent = { ...event };
  for (const key of ['value', 'option', 'url', 'title'] as const) {
    if (masked[key] !== undefined) {
      masked[key] = mask(masked[key]);
    }
  }

  if (event.target) {
    masked.target = { ...event.target };
    if (masked.target.label !== undefined) {
      masked.target.label = mask(masked.target.label);
    }

    if (masked.target.text !== undefined) {
      masked.target.text = mask(masked.target.text);
    }
  }

  return masked;
}

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function strings(value: unknown, maxLength: number): string[] | undefined {
  return Array.isArray(value) ? value.filter((s): s is string => typeof s === 'string' && s.length > 0 && s.length <= maxLength) : undefined;
}

/** CSS selectors, as the server allows them: no braces or angle brackets, at most 500 characters. */
function selectors(value: unknown): string[] {
  return [...new Set((strings(value, 500) ?? []).map((s) => s.trim()).filter((s) => s.length > 0 && !/[{}<>]/.test(s)))];
}

function patterns(value: unknown): CustomPattern[] {
  if (!Array.isArray(value)) {
    return [];
  }

  return value
    .filter((p): p is { id: unknown; pattern: unknown } => isObject(p))
    .filter((p) => typeof p.pattern === 'string' && p.pattern.length > 0 && p.pattern.length <= 500)
    .map((p) => ({ id: typeof p.id === 'string' ? p.id : '', pattern: p.pattern as string }));
}
