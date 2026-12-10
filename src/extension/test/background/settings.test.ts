// @vitest-environment node
// The service worker has no DOM: test it with the platform fetch, FormData and Blob.
import { describe as group, expect, it } from 'vitest';
import { describeAction } from '../../src/background/describe';
import type { CapturedEvent } from '../../src/shared/protocol';
import { useMessages, words } from '../../src/shared/i18n';
import { normaliseServer, Settings } from '../../src/background/settings';
import { MemoryStore } from '../helpers';

group('normaliseServer (CAP-25)', () => {
  it.each([
    ['nabu.example.com', 'https://nabu.example.com'],
    ['https://nabu.example.com/guides/123?x=1', 'https://nabu.example.com'],
    ['  HTTPS://Nabu.Example.com:8443/ ', 'https://nabu.example.com:8443'],
    ['http://localhost:5000', 'http://localhost:5000'],
    ['http://127.0.0.1:8080', 'http://127.0.0.1:8080'],
  ])('turns %s into %s', (input, expected) => {
    expect(normaliseServer(input)).toBe(expected);
  });

  it.each(['http://nabu.example.com', 'ftp://nabu.example.com', 'https://user:pass@nabu.example.com', 'not a url at all'])('refuses %s', (input) => {
    expect(() => normaliseServer(input)).toThrow();
  });
});

group('Settings (CAP-25)', () => {
  it('adds, chooses and removes servers, with a workspace for each', async () => {
    const settings = new Settings(new MemoryStore());
    expect(await settings.activeServer()).toBeUndefined();
    await settings.addServer('https://a.example');
    await settings.addServer('https://b.example');
    expect(await settings.servers()).toEqual(['https://a.example', 'https://b.example']);
    expect(await settings.activeServer()).toBe('https://b.example');

    await settings.useServer('https://a.example');
    await settings.setWorkspace('https://a.example', 'w1');
    expect(await settings.workspace('https://a.example')).toBe('w1');
    await settings.useServer('https://unknown.example');
    expect(await settings.activeServer()).toBe('https://a.example');

    await settings.removeServer('https://a.example');
    expect(await settings.servers()).toEqual(['https://b.example']);
    expect(await settings.activeServer()).toBe('https://b.example');
    expect(await settings.workspace('https://a.example')).toBeUndefined();
  });

  it('sends only host names from the side panel unless the person chose the page’s address (GUI-01, ADR 0076)', async () => {
    const store = new MemoryStore();
    const settings = new Settings(store);
    expect(await settings.sidePanelAddress()).toBe('host');
    await settings.setSidePanelAddress('page');
    expect(await settings.sidePanelAddress()).toBe('page');
    await store.set({ sidePanelAddress: 'everything' });
    expect(await settings.sidePanelAddress()).toBe('host');
  });
});

group('describeAction', () => {
  const base = { timestamp: 't', devicePixelRatio: 1 };
  /** What the popup shows for a step: the wording the service worker sent, in the browser's language. */
  const said = (event: CapturedEvent): string => words(describeAction(event)!);

  it('summarises steps for the popup without typed values', () => {
    expect(said({ ...base, type: 'click', target: { tag: 'button', label: 'Save' } })).toBe('Click “Save”');
    expect(said({ ...base, type: 'input', value: 'Coffee', target: { tag: 'input', label: 'Merchant' } })).toBe('Type in “Merchant”');
    expect(said({ ...base, type: 'input', masked: true, target: { tag: 'input' } })).toBe('Enter password in a field');
    expect(said({ ...base, type: 'select', option: 'Travel' })).toBe('Select “Travel”');
    expect(said({ ...base, type: 'check', checked: false, target: { tag: 'input', label: 'Billable' } })).toBe('Uncheck “Billable”');
    expect(said({ ...base, type: 'navigate', url: 'https://app.example.com/x' })).toBe('Go to app.example.com');
    expect(said({ ...base, type: 'keyPress', keys: { key: 'PageDown', ctrl: true, alt: true, shift: false, meta: false }, platform: 'mac' })).toBe('Press Ctrl+Option+Page Down');
    expect(said({ ...base, type: 'switchTab' })).toBe('Switch to another tab');
    expect(describeAction(undefined)).toBeUndefined();
  });

  it('names the step with a message the popup puts into words (L10N-01)', () => {
    // The popup asks the browser for the message in its own language; here a stand-in language marks each one.
    useMessages((key, substitutions) => `⟦${key}:${[substitutions ?? []].flat().join('|')}⟧`);
    expect(describeAction({ ...base, type: 'click', target: { tag: 'button', label: 'Save' } })).toEqual({ key: 'lastClickOn', substitutions: ['Save'] });
    expect(said({ ...base, type: 'click', target: { tag: 'button', label: 'Save' } })).toBe('⟦lastClickOn:Save⟧');
    expect(said({ ...base, type: 'keyPress', keys: { key: 'S', ctrl: true, alt: false, shift: false, meta: false } })).toBe('⟦lastPress:⟦keyCtrl:⟧+S⟧');
  });
});
