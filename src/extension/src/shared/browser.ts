/**
 * CAP-19 (ADR 0048): Firefox offers the extension APIs as `browser`, whose functions all return promises, and keeps
 * `chrome` for code written for Chrome. Nabu's code calls `chrome.*` and awaits the result, so in Firefox `chrome` is
 * pointed at `browser`. Chrome and Edge have no `browser`, and nothing changes there. Imported first by every entry
 * point (the background script, the content script and the extension's pages).
 */
declare const browser: typeof chrome | undefined;

export function useBrowserNamespace(scope: { chrome?: typeof chrome; browser?: typeof chrome } = globalThis as never): boolean {
  const firefox = scope.browser ?? (typeof browser === 'undefined' ? undefined : browser);
  if (!firefox?.runtime?.id || scope.chrome === firefox) {
    return false;
  }

  try {
    scope.chrome = firefox;
    return scope.chrome === firefox;
  } catch {
    return false;
  }
}

useBrowserNamespace();
