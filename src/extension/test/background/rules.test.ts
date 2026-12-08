// @vitest-environment node
import { describe as group, expect, it } from 'vitest';
import { ApiError } from '../../src/background/api';
import { RulesSource } from '../../src/background/rules';
import { Settings } from '../../src/background/settings';
import { MemoryStore } from '../helpers';

/**
 * ADR 0047: each workspace's policy is kept on this computer, so a recording started without a network still follows
 * the policy last seen; an older server has none; the organisation's settings come from managed storage.
 */
const ORIGIN = 'https://nabu.example.com';

function setup(options: { minor?: number; policy?: unknown; managed?: Record<string, unknown> | Error } = {}) {
  const local = new MemoryStore();
  const settings = new Settings(local);
  const calls: string[] = [];
  let policy: unknown = options.policy ?? { strictMode: true, selectors: ['#iban'], sites: { blocked: ['*.bank.example'], allowed: [] } };
  let failing: Error | undefined;
  const api = {
    serverInfo: async () => {
      calls.push('serverInfo');
      if (failing) {
        throw failing;
      }

      return { apiMinorVersion: options.minor ?? 2 };
    },
    recordingPolicy: async (origin: string, workspaceId: string) => {
      calls.push(`policy ${origin} ${workspaceId}`);
      return policy;
    },
  };
  const managed = options.managed;
  const source = new RulesSource(local, api, async () => {
    if (managed instanceof Error) {
      throw managed;
    }

    return managed;
  }, settings);
  return { source, settings, calls, setPolicy: (value: unknown) => (policy = value), fail: (error: Error | undefined) => (failing = error) };
}

group('RulesSource (ADR 0047)', () => {
  it('keeps the workspace’s policy and uses it with the person’s settings', async () => {
    const t = setup();
    await t.source.refresh(ORIGIN, 'w1');
    await t.settings.setPersonal({ strictMode: false, blockedSites: ['social.example'], allowedSites: [] });
    const rules = await t.source.rules(ORIGIN, 'w1');
    expect(rules).toMatchObject({ strict: true, strictBy: 'workspace', selectors: ['#iban'], sites: { blocked: ['*.bank.example', 'social.example'], allowed: [] } });
    expect(t.calls).toEqual(['serverInfo', `policy ${ORIGIN} w1`]);
  });

  it('keeps the policy it had when the server cannot be reached', async () => {
    const t = setup();
    await t.source.refresh(ORIGIN, 'w1');
    t.fail(new ApiError(0, 'offline'));
    await t.source.tryRefresh(ORIGIN, 'w1', 50);
    expect((await t.source.rules(ORIGIN, 'w1')).strict).toBe(true);
  });

  it('has no policy for a server older than it, and none for another workspace', async () => {
    const t = setup({ minor: 1 });
    await t.source.refresh(ORIGIN, 'w1');
    expect(t.calls).toEqual(['serverInfo']);
    expect(await t.source.workspacePolicy(ORIGIN, 'w1')).toBeUndefined();
    expect(await t.source.workspaceState(ORIGIN, 'w1')).toBeUndefined();
    expect((await t.source.rules(ORIGIN, 'w1')).strict).toBe(false);
  });

  it('records in strict mode into a workspace whose policy it never read', async () => {
    const t = setup();
    t.fail(new ApiError(0, 'offline'));
    await t.source.tryRefresh(ORIGIN, 'w1', 50);
    expect(await t.source.workspaceState(ORIGIN, 'w1')).toBe('unknown');
    expect(await t.source.rules(ORIGIN, 'w1')).toMatchObject({ strict: true, strictBy: 'unconfirmed' });

    t.fail(undefined);
    t.setPolicy({ strictMode: false });
    await t.source.refresh(ORIGIN, 'w1');
    expect((await t.source.rules(ORIGIN, 'w1')).strict).toBe(false);
  });

  it('reads the organisation’s settings, and none when the browser has no policy for the extension', async () => {
    expect((await setup({ managed: { strictMode: true, blockedSites: ['*.bank.example'] } }).source.rules(ORIGIN, 'w1')).strictBy).toBe('organisation');
    expect(await setup({ managed: new Error('Managed storage manifest not found') }).source.managed()).toEqual({ blockedSites: [], allowedSites: [], selectors: [] });
  });

  it('says whether the policy it keeps is recent', async () => {
    let now = 1_000_000;
    const local = new MemoryStore();
    const api = { serverInfo: async () => ({ apiMinorVersion: 2 }), recordingPolicy: async () => ({ strictMode: true }) };
    const source = new RulesSource(local, api, async () => undefined, new Settings(local), () => now);
    expect(await source.isFresh(ORIGIN, 'w1', 60_000)).toBe(false);
    await source.refresh(ORIGIN, 'w1');
    expect(await source.isFresh(ORIGIN, 'w1', 60_000)).toBe(true);
    now += 61_000;
    expect(await source.isFresh(ORIGIN, 'w1', 60_000)).toBe(false);
  });

  it('gives up on a server that does not answer in time', async () => {
    const t = setup();
    t.fail(undefined);
    const slow = { serverInfo: () => new Promise<never>(() => undefined), recordingPolicy: async () => ({}) };
    const source = new RulesSource(new MemoryStore(), slow, async () => undefined, t.settings);
    const started = Date.now();
    await source.tryRefresh(ORIGIN, 'w1', 30);
    expect(Date.now() - started).toBeLessThan(1000);
  });
});
