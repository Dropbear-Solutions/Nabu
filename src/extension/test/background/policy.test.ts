// @vitest-environment node
import { describe as group, expect, it } from 'vitest';
import { NO_MANAGED, NO_PERSONAL, lockedServer, managedServerToUse, maskEvent, mergeRules, parseManaged, parseWorkspacePolicy, type ManagedSettings, type WorkspacePolicy } from '../../src/background/policy';
import { DEFAULT_DETECTION } from '../../src/shared/detectors';
import type { CapturedEvent } from '../../src/shared/protocol';
import { isRecordable } from '../../src/shared/sites';

/**
 * ADM-08, PRV-04, PRV-05 and CAP-16 (ADR 0047): the rules of a recording come from the organisation's managed
 * settings, the workspace's policy and the person's own settings, and each can only make recording stricter.
 */
const workspace: WorkspacePolicy = {
  strictMode: false,
  detection: { ...DEFAULT_DETECTION, phones: false },
  selectors: ['#account-number'],
  windowNames: [],
  blockedSites: ['*.bank.example'],
  allowedSites: ['*.corp.example'],
};

group('mergeRules (ADM-08)', () => {
  it('blocks a site blocked anywhere, and records only where every list of allowed sites allows', () => {
    const rules = mergeRules(
      { ...NO_MANAGED, blockedSites: ['payroll.corp.example'], allowedSites: ['*.corp.example', '*.partner.example'] },
      workspace,
      { ...NO_PERSONAL, blockedSites: ['*.bank.example', 'wiki.corp.example'], allowedSites: [] },
    );
    expect(rules.sites.blocked).toEqual(['payroll.corp.example', '*.bank.example', 'wiki.corp.example']);
    expect(rules.sites.allowed).toEqual([['*.corp.example', '*.partner.example'], ['*.corp.example']]);
    expect(isRecordable('https://crm.corp.example/', rules.sites)).toBe(true);
    expect(isRecordable('https://payroll.corp.example/', rules.sites)).toBe(false);
    expect(isRecordable('https://wiki.corp.example/', rules.sites)).toBe(false);
    // The organisation allows partner sites, but the workspace only its own.
    expect(isRecordable('https://app.partner.example/', rules.sites)).toBe(false);
  });

  it('turns strict mode on when any source does, and says which asked first', () => {
    expect(mergeRules(NO_MANAGED, workspace, NO_PERSONAL)).toMatchObject({ strict: false });
    expect(mergeRules(NO_MANAGED, workspace, { ...NO_PERSONAL, strictMode: true })).toMatchObject({ strict: true, strictBy: 'person' });
    expect(mergeRules(NO_MANAGED, { ...workspace, strictMode: true }, { ...NO_PERSONAL, strictMode: true })).toMatchObject({ strict: true, strictBy: 'workspace' });
    expect(mergeRules({ ...NO_MANAGED, strictMode: true }, { ...workspace, strictMode: true }, NO_PERSONAL)).toMatchObject({ strict: true, strictBy: 'organisation' });
    expect(mergeRules({ ...NO_MANAGED, strictMode: false }, workspace, NO_PERSONAL).strict).toBe(false);
  });

  it('records in strict mode, with the default detectors, while the workspace’s policy has not been read', () => {
    expect(mergeRules(NO_MANAGED, 'unknown', NO_PERSONAL)).toMatchObject({ strict: true, strictBy: 'unconfirmed', detection: DEFAULT_DETECTION, selectors: [] });
    expect(mergeRules(NO_MANAGED, 'unknown', { ...NO_PERSONAL, strictMode: true }).strictBy).toBe('person');
    expect(mergeRules({ ...NO_MANAGED, strictMode: true }, 'unknown', NO_PERSONAL).strictBy).toBe('organisation');
    // A server older than the policy has none: nothing to wait for.
    expect(mergeRules(NO_MANAGED, undefined, NO_PERSONAL).strict).toBe(false);
  });

  it('adds the organisation’s selector rules to the workspace’s, and uses the workspace’s detectors', () => {
    const rules = mergeRules({ ...NO_MANAGED, selectors: ['.salary', '#account-number'] }, workspace, NO_PERSONAL);
    expect(rules.selectors).toEqual(['.salary', '#account-number']);
    expect(rules.detection.phones).toBe(false);
    expect(mergeRules(NO_MANAGED, undefined, NO_PERSONAL).detection).toEqual(DEFAULT_DETECTION);
  });
});

group('parseManaged (ADM-08)', () => {
  it('reads the settings an organisation sets and leaves out anything of the wrong shape', () => {
    expect(parseManaged({
      serverUrl: 'nabu.example.com',
      strictMode: true,
      blockedSites: ['*.Bank.Example', '*', 42],
      allowedSites: 'corp.example',
      selectorRules: ['#iban', '.x { color: red }', 7, '  .salary  '],
      somethingElse: true,
    })).toEqual({
      serverUrl: 'https://nabu.example.com',
      strictMode: true,
      blockedSites: ['*.bank.example'],
      allowedSites: [],
      selectors: ['#iban', '.salary'],
    });
  });

  it('lets a server address it cannot use, strict mode that is not true or no policy at all change nothing', () => {
    expect(parseManaged({ serverUrl: 'http://nabu.example.com', strictMode: 'yes' })).toEqual(NO_MANAGED);
    expect(parseManaged(undefined)).toEqual(NO_MANAGED);
  });

  it('unlocks the organisation’s server only when lockServerUrl is false (ADR 0082)', () => {
    expect(parseManaged({ serverUrl: 'https://nabu.example.com', lockServerUrl: false })).toEqual({ ...NO_MANAGED, serverUrl: 'https://nabu.example.com', lockServerUrl: false });
    // Not set, true or of the wrong type: locked, as before the setting existed.
    for (const lockServerUrl of [undefined, true, 'false', 0, null]) {
      expect(parseManaged({ serverUrl: 'https://nabu.example.com', lockServerUrl })).toEqual({ ...NO_MANAGED, serverUrl: 'https://nabu.example.com' });
    }

    // Without a server there is nothing to lock or unlock.
    expect(parseManaged({ lockServerUrl: false })).toEqual(NO_MANAGED);
    expect(parseManaged({ serverUrl: 'http://nabu.example.com', lockServerUrl: false })).toEqual(NO_MANAGED);
  });
});

group('the organisation’s server (ADM-08, ADR 0082)', () => {
  const server = 'https://nabu.example.com';
  const other = 'https://other.example.com';
  const locked: ManagedSettings = { ...NO_MANAGED, serverUrl: server };
  const suggested: ManagedSettings = { ...locked, lockServerUrl: false };

  it('is the only server the person may add or choose when locked, and none is locked when it is only suggested', () => {
    expect(lockedServer(locked)).toBe(server);
    expect(lockedServer(suggested)).toBeUndefined();
    expect(lockedServer(NO_MANAGED)).toBeUndefined();
  });

  it('is put in use once connected: always when locked, and when suggested only while no other server is in use', () => {
    expect(managedServerToUse(locked, [server, other], other)).toBe(server);
    expect(managedServerToUse(locked, [server], undefined)).toBe(server);
    expect(managedServerToUse(suggested, [server, other], other)).toBeUndefined();
    expect(managedServerToUse(suggested, [server], undefined)).toBe(server);
  });

  it('is not put in use before the person connected to it, or when it already is', () => {
    expect(managedServerToUse(locked, [other], other)).toBeUndefined();
    expect(managedServerToUse(suggested, [], undefined)).toBeUndefined();
    expect(managedServerToUse(locked, [server], server)).toBeUndefined();
    expect(managedServerToUse(NO_MANAGED, [server], undefined)).toBeUndefined();
  });
});

group('parseWorkspacePolicy (PRV-04, PRV-05, CAP-16)', () => {
  it('reads the server’s answer', () => {
    expect(parseWorkspacePolicy({
      strictMode: true,
      detectors: { automaticRedaction: true, emails: true, phones: false, cardNumbers: true, ibans: true, apiKeys: true, nationalIdFormats: ['us-ssn', 'nl-bsn'], patterns: [{ id: 'r1', pattern: String.raw`EMP-\d{5}` }] },
      selectors: ['#account-number'],
      windowNames: ['Payroll'],
      sites: { blocked: ['*.bank.example'], allowed: ['intranet.example'] },
    })).toEqual({
      strictMode: true,
      detection: { emails: true, phones: false, cardNumbers: true, ibans: true, apiKeys: true, nationalIdFormats: ['us-ssn', 'nl-bsn'], patterns: [{ id: 'r1', pattern: String.raw`EMP-\d{5}` }] },
      selectors: ['#account-number'],
      windowNames: ['Payroll'],
      blockedSites: ['*.bank.example'],
      allowedSites: ['intranet.example'],
    });
  });

  it('is nothing for an answer that is not an object, and the defaults for parts that are missing', () => {
    expect(parseWorkspacePolicy('policy')).toBeUndefined();
    expect(parseWorkspacePolicy({})).toEqual({ strictMode: false, detection: DEFAULT_DETECTION, selectors: [], windowNames: [], blockedSites: [], allowedSites: [] });
  });
});

group('maskEvent (PRV-04)', () => {
  it('masks sensitive text in everything a step says, and nothing else', () => {
    const event: CapturedEvent = {
      type: 'input',
      timestamp: '2026-12-07T10:00:00.000Z',
      url: 'https://crm.example/customers/anna@example.com',
      title: 'Anna (anna@example.com)',
      devicePixelRatio: 1,
      value: 'Card 4111 1111 1111 1111',
      target: { tag: 'input', label: 'Email anna@example.com', text: 'IBAN GB82 WEST 1234 5698 7654 32', selector: '#email', boundingBox: { x: 1, y: 2, width: 3, height: 4 } },
    };
    expect(maskEvent(event, DEFAULT_DETECTION)).toEqual({
      ...event,
      url: 'https://crm.example/customers/••••••',
      title: 'Anna (••••••)',
      value: 'Card ••••••',
      target: { ...event.target, label: 'Email ••••••', text: 'IBAN ••••••' },
    });
    expect(event.value).toBe('Card 4111 1111 1111 1111');
  });
});
