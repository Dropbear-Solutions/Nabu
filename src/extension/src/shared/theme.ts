/**
 * BRD-06 (ADR 0030, ADR 0049): the extension's pages are light or dark like the web app: as the person chose there
 * (Light, Dark, or System to follow the device), else as the device is set. The choice is kept in the extension's own
 * storage of the page, so the next page opens in it at once; Bootstrap switches its colours on `data-bs-theme`.
 */
const KEY = 'nabu.colourMode';

type Media = (query: string) => { matches: boolean; addEventListener?: (type: 'change', listener: () => void) => void };

/** `light` or `dark` for a colour mode of the web app (System, Light, Dark) and whether the device is dark. */
export function themeFor(mode: string | undefined, deviceDark: boolean): 'light' | 'dark' {
  switch ((mode ?? '').toLowerCase()) {
    case 'light':
      return 'light';
    case 'dark':
      return 'dark';
    default:
      return deviceDark ? 'dark' : 'light';
  }
}

/** Applies the person's colour mode (or the one kept from before) to the page, and follows the device in System mode. */
export function applyColourMode(mode?: string, root: HTMLElement = document.documentElement, media: Media = (query) => window.matchMedia(query)): void {
  let chosen = mode;
  try {
    if (mode) {
      localStorage.setItem(KEY, mode);
    } else {
      chosen = localStorage.getItem(KEY) ?? undefined;
    }
  } catch {
    // No storage: follow the device.
  }

  const dark = media('(prefers-color-scheme: dark)');
  root.dataset['bsTheme'] = themeFor(chosen, dark.matches);
  if (!root.dataset['nabuWatching']) {
    root.dataset['nabuWatching'] = 'true';
    dark.addEventListener?.('change', () => applyColourMode(undefined, root, media));
  }
}

if (typeof document !== 'undefined' && typeof window !== 'undefined' && typeof window.matchMedia === 'function') {
  applyColourMode();
}
