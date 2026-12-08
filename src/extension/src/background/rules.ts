import type { KeyValueStore } from './auth';
import { mergeRules, parseManaged, parseWorkspacePolicy, type ManagedSettings, type RecordingRules, type WorkspacePolicy } from './policy';
import type { Settings } from './settings';

/** What the rules need from the server (see NabuApi). */
export interface PolicyApi {
  serverInfo(origin: string): Promise<{ apiMinorVersion?: number }>;
  recordingPolicy(origin: string, workspaceId: string): Promise<unknown>;
}

/** A workspace's policy as kept on this computer, and when it was fetched. */
interface StoredPolicy {
  policy?: WorkspacePolicy;
  /** The server is older than the recording policy (apiMinorVersion below 2): there is none to follow. */
  unsupported?: boolean;
  fetchedAt: number;
}

/** The server's API minor version that has GET /recordings/policy (ADR 0047). */
export const POLICY_API_MINOR_VERSION = 2;

/**
 * ADR 0047: the rules a recording follows, from the organisation's managed settings (ADM-08), the workspace's policy
 * and the person's own settings. Each workspace's policy is kept on this computer (chrome.storage.local), fetched again
 * when recording starts, when the person signs in and when they choose a workspace, so a recording started without a
 * network still follows the policy last seen. A recording into a workspace whose policy was never read is in strict
 * mode (see mergeRules).
 */
export class RulesSource {
  constructor(
    private readonly local: KeyValueStore,
    private readonly api: PolicyApi,
    private readonly managedStore: () => Promise<Record<string, unknown> | undefined>,
    private readonly settings: Settings,
    private readonly now: () => number = () => Date.now(),
  ) {}

  /** ADM-08: the organisation's settings; none when the browser has no policy for the extension. */
  async managed(): Promise<ManagedSettings> {
    try {
      return parseManaged(await this.managedStore());
    } catch {
      // Browsers without managed storage (or with an unreadable policy): nothing is managed.
      return parseManaged(undefined);
    }
  }

  /** The workspace's policy as last fetched, if it ever was. */
  async workspacePolicy(origin: string, workspaceId: string): Promise<WorkspacePolicy | undefined> {
    const state = await this.workspaceState(origin, workspaceId);
    return state === 'unknown' ? undefined : state;
  }

  /**
   * The workspace's policy as last fetched; undefined when the server has none (it is older than the policy); and
   * `'unknown'` when it was never fetched, so the workspace may require strict mode without this computer knowing.
   */
  async workspaceState(origin: string, workspaceId: string): Promise<WorkspacePolicy | 'unknown' | undefined> {
    const stored = (await this.local.get(key(origin, workspaceId)))[key(origin, workspaceId)] as StoredPolicy | undefined;
    if (stored?.policy) {
      return parseWorkspacePolicy(toJson(stored.policy)) ?? 'unknown';
    }

    return stored?.unsupported ? undefined : 'unknown';
  }

  /**
   * Fetches the workspace's policy and keeps it. A server that cannot be reached, or answers with an error, leaves the
   * policy kept before as it is; a server older than the policy has none.
   */
  async refresh(origin: string, workspaceId: string): Promise<void> {
    const info = await this.api.serverInfo(origin);
    if ((info.apiMinorVersion ?? 0) < POLICY_API_MINOR_VERSION) {
      await this.local.set({ [key(origin, workspaceId)]: { unsupported: true, fetchedAt: this.now() } satisfies StoredPolicy });
      return;
    }

    const policy = parseWorkspacePolicy(await this.api.recordingPolicy(origin, workspaceId));
    if (policy) {
      await this.local.set({ [key(origin, workspaceId)]: { policy, fetchedAt: this.now() } satisfies StoredPolicy });
    }
  }

  /** Whether the workspace's policy was fetched less than `maxAgeMs` ago (or found missing on an older server). */
  async isFresh(origin: string, workspaceId: string, maxAgeMs: number): Promise<boolean> {
    const stored = (await this.local.get(key(origin, workspaceId)))[key(origin, workspaceId)] as StoredPolicy | undefined;
    return stored !== undefined && this.now() - stored.fetchedAt < maxAgeMs;
  }

  /** Fetches the policy, giving up after `timeoutMs`; never throws. */
  async tryRefresh(origin: string, workspaceId: string, timeoutMs = 3_000): Promise<void> {
    await Promise.race([this.refresh(origin, workspaceId).catch(() => undefined), new Promise((resolve) => setTimeout(resolve, timeoutMs))]);
  }

  /** The rules of a recording to this server's workspace, as of now. */
  async rules(origin: string, workspaceId: string): Promise<RecordingRules> {
    const [managed, workspace, personal] = await Promise.all([this.managed(), this.workspaceState(origin, workspaceId), this.settings.personal()]);
    return mergeRules(managed, workspace, personal);
  }
}

function key(origin: string, workspaceId: string): string {
  return `policy:${origin}:${workspaceId}`;
}

/** A stored policy goes through the same checks as one from the server. */
function toJson(policy: WorkspacePolicy): unknown {
  return {
    strictMode: policy.strictMode,
    detectors: policy.detection,
    selectors: policy.selectors,
    windowNames: policy.windowNames,
    sites: { blocked: policy.blockedSites, allowed: policy.allowedSites },
  };
}
