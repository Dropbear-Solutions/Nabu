import '../shared/browser';
import { localise, t } from '../shared/i18n';
import { element, getStatus, send, show } from '../shared/messaging';
import type { GuideList, Status } from '../shared/protocol';
import { applyColourMode } from '../shared/theme';
import { guideItems, listStatus } from './view';

/**
 * GUI-01 and GUI-02 (ADR 0049): the side panel (Chrome and Edge) or sidebar (Firefox). It lists the workspace's guides
 * for the site in the tab in front, most relevant first, and follows the person from tab to tab; and it searches the
 * library. Guides open in a new tab. Everything goes through the background, which holds the sign-in.
 */

localise(document);

let origin: string | undefined;
let shownUrl: string | undefined;
let siteRequest = 0;
let searchRequest = 0;
let refreshTimer: ReturnType<typeof setTimeout> | undefined;

function showError(text: string | undefined): void {
  const box = element('message');
  box.textContent = text ?? '';
  box.classList.toggle('d-none', !text);
}

function render(status: Status): boolean {
  if (status.server?.colourMode) {
    applyColourMode(status.server.colourMode);
  }

  const ready = status.server?.signedIn === true && status.server.workspaceId !== undefined && !status.server.problem;
  origin = ready ? status.server!.origin : undefined;
  show('signed-out', !ready);
  show('content', ready);
  return ready;
}

/** GUI-01: the guides for the site of the tab in front of this window. */
async function showSite(force = false): Promise<void> {
  if (!origin) {
    return;
  }

  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true }).catch(() => []);
  const url = tab?.url ?? '';
  if (!force && url === shownUrl) {
    return;
  }

  shownUrl = url;
  const request = ++siteRequest;
  element('site-status').textContent = t('loading');
  try {
    const list = await send<GuideList>({ kind: 'nabu/guides-for-site', url });
    if (request !== siteRequest) {
      return;
    }

    element('site-heading').textContent = list.site ? t('forSiteHeading', list.site) : t('forThisSiteHeading');
    element('site-status').textContent = listStatus(list, 'site');
    element('site-guides').replaceChildren(...guideItems(document, list.guides, origin, 'site'));
    showError(undefined);
  } catch (error) {
    if (request === siteRequest) {
      element('site-status').textContent = '';
      element('site-guides').replaceChildren();
      showError((error as Error).message);
    }
  }
}

/** GUI-02: the library's search. */
async function search(query: string): Promise<void> {
  if (!origin) {
    return;
  }

  const request = ++searchRequest;
  show('results-section', true);
  element('results-status').textContent = t('loading');
  try {
    const list = await send<GuideList>({ kind: 'nabu/search-guides', query });
    if (request !== searchRequest) {
      return;
    }

    element('results-status').textContent = listStatus(list, 'search');
    element('results').replaceChildren(...guideItems(document, list.guides, origin, 'results'));
    showError(undefined);
  } catch (error) {
    if (request === searchRequest) {
      element('results-status').textContent = '';
      showError((error as Error).message);
    }
  }
}

function clearSearch(): void {
  searchRequest += 1;
  element<HTMLInputElement>('search').value = '';
  element('results').replaceChildren();
  show('results-section', false);
  element('search').focus();
}

/** Another tab, or another page in this one: the site list follows, a moment later (pages change in bursts). */
function followTabs(): void {
  if (refreshTimer !== undefined) {
    clearTimeout(refreshTimer);
  }

  refreshTimer = setTimeout(() => void showSite(), 300);
}

element<HTMLFormElement>('search-form').addEventListener('submit', (event) => {
  event.preventDefault();
  const query = element<HTMLInputElement>('search').value.trim();
  if (query) {
    void search(query);
  } else {
    clearSearch();
  }
});

element('search').addEventListener('keydown', (event) => {
  if ((event as KeyboardEvent).key === 'Escape' && element<HTMLInputElement>('search').value) {
    event.preventDefault();
    clearSearch();
  }
});

element('clear-search').addEventListener('click', clearSearch);
element('open-settings').addEventListener('click', () => void chrome.runtime.openOptionsPage());

chrome.tabs.onActivated.addListener(followTabs);
chrome.tabs.onUpdated.addListener((_tabId, change, tab) => {
  if (tab.active && (change.url !== undefined || change.status === 'complete')) {
    followTabs();
  }
});
chrome.windows.onFocusChanged.addListener(followTabs);

void (async () => {
  try {
    if (render(await getStatus())) {
      await showSite(true);
    }
  } catch (error) {
    showError((error as Error).message);
  }
})();
