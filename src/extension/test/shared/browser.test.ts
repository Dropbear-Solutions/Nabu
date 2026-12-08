// @vitest-environment node
import { describe as group, expect, it } from 'vitest';
import { useBrowserNamespace } from '../../src/shared/browser';

/** CAP-19 (ADR 0048): in Firefox, `chrome` is pointed at `browser`, whose functions all return promises. */
group('useBrowserNamespace (CAP-19)', () => {
  it('uses Firefox’s browser namespace for chrome', () => {
    const firefox = { runtime: { id: 'nabu@example' } } as unknown as typeof chrome;
    const scope: { chrome?: typeof chrome; browser?: typeof chrome } = { chrome: { runtime: { id: 'nabu@example' } } as unknown as typeof chrome, browser: firefox };
    expect(useBrowserNamespace(scope)).toBe(true);
    expect(scope.chrome).toBe(firefox);
  });

  it('changes nothing in Chrome and Edge, which have no browser namespace', () => {
    const chromeApi = { runtime: { id: 'abcdefghijklmnopabcdefghijklmnop' } } as unknown as typeof chrome;
    const scope: { chrome?: typeof chrome; browser?: typeof chrome } = { chrome: chromeApi };
    expect(useBrowserNamespace(scope)).toBe(false);
    expect(scope.chrome).toBe(chromeApi);
  });
});
