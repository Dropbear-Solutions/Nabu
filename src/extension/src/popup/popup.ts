import '../shared/browser';
import { t, localise, words } from '../shared/i18n';
import { ALL_SITES, element, getStatus, send, show } from '../shared/messaging';
import type { CommandMessage, Status, UploadStatus } from '../shared/protocol';
import { applyColourMode } from '../shared/theme';

/**
 * CAP-01, CAP-12, CAP-13 and CAP-17: start (with a countdown), pause, resume, stop, take a screenshot, delete the last
 * step. CAP-09: the recordings waiting to upload, with their progress, Retry now and Discard. The keyboard shortcuts.
 * PRV-04: whether recordings are in strict mode, and who asked for it. GUI-01: opens the side panel.
 */

localise(document);

const SECTIONS = ['setup', 'idle', 'countdown', 'recording'];
let polling: ReturnType<typeof setInterval> | undefined;
let shownUploads = '';
/** The window the popup belongs to, known before any click: opening the side panel must not wait for anything. */
let windowId: number | undefined;

function showOnly(section: string): void {
  for (const id of SECTIONS) {
    show(id, id === section);
  }
}

function showError(text: string | undefined): void {
  const box = element('message');
  box.textContent = text ?? '';
  box.classList.toggle('d-none', !text);
}

function steps(count: number): string {
  return count === 1 ? t('oneStep') : t('manySteps', count);
}

function render(status: Status): void {
  renderUploads(status.uploads);
  if (status.server?.colourMode) {
    applyColourMode(status.server.colourMode);
  }

  show('open-side-panel', status.server?.signedIn === true && sidePanelAvailable());
  const recording = status.recording;
  if (recording?.phase === 'countdown') {
    showOnly('countdown');
    return;
  }

  if (recording) {
    showOnly('recording');
    const paused = recording.phase === 'paused';
    // CAP-16 (ADR 0076): paused by itself on a blocked site, it resumes when the person leaves: no Resume to press.
    const onSite = paused && recording.pausedOnSite === true;
    const state = element('state');
    state.textContent = onSite ? t('statePausedOnSite') : paused ? t('statePaused') : t('stateRecording');
    state.className = `badge me-2 ${paused ? 'text-bg-secondary' : 'text-bg-danger'}`;
    element('steps').textContent = String(recording.steps);
    element('steps-word').textContent = recording.steps === 1 ? t('stepWord') : t('stepsWord');
    element('last').textContent = onSite ? t('pausedOnSiteHelp') : recording.lastAction === undefined ? ' ' : words(recording.lastAction);
    element('last').classList.toggle('text-truncate', !onSite);
    show('pause', !paused);
    show('resume', paused && !onSite);
    element<HTMLButtonElement>('delete-last').disabled = recording.steps === 0;
    element<HTMLButtonElement>('screenshot').disabled = paused;
    return;
  }

  const server = status.server;
  if (!server || !server.signedIn || !server.workspaceId) {
    showOnly('setup');
    element('setup-text').textContent = !server
      ? t('setupConnect')
      : !server.signedIn
        ? t('setupSignIn', new URL(server.origin).host)
        : t('setupWorkspace');
    return;
  }

  showOnly('idle');
  const workspace = server.workspaces.find((w) => w.id === server.workspaceId);
  element('account').textContent = server.problem
    ? words(server.problem)
    : t('accountLine', server.user?.name ?? '', workspace?.name ?? '', new URL(server.origin).host);
  show('strict-note', server.strict !== undefined);
  element('strict-text').textContent = server.strict === 'organisation'
    ? t('strictByOrganisation')
    : server.strict === 'workspace'
      ? t('strictByWorkspace')
      : server.strict === 'unconfirmed' ? t('strictUnconfirmed') : t('strictByPerson');
}

/** CAP-09: the "Pending uploads" list. Rebuilt only when something changed, so buttons keep their focus. */
function renderUploads(uploads: UploadStatus[]): void {
  const key = JSON.stringify(uploads);
  if (key === shownUploads) {
    return;
  }

  shownUploads = key;
  show('uploads', uploads.length > 0);
  element('upload-list').replaceChildren(...uploads.map(uploadItem));
}

function uploadItem(upload: UploadStatus): HTMLLIElement {
  const item = document.createElement('li');
  item.className = 'list-group-item px-2 py-2';

  const heading = document.createElement('div');
  heading.className = 'd-flex justify-content-between gap-2';
  const title = document.createElement('strong');
  title.className = 'small text-truncate';
  title.textContent = upload.title ?? t('recordingTitle');
  const when = document.createElement('span');
  when.className = 'small text-body-secondary text-nowrap';
  when.textContent = time(Date.parse(upload.startedAt));
  heading.append(title, when);

  const details = document.createElement('div');
  details.className = 'small text-body-secondary';
  details.textContent = `${steps(upload.steps)} · ${upload.server}`;
  item.append(heading, details);

  if (upload.phase === 'uploading' || upload.phase === 'generating') {
    const done = upload.phase === 'generating' ? upload.steps : upload.uploaded + (upload.imageProgress ?? 0);
    const percent = upload.steps === 0 ? 100 : Math.round((done / upload.steps) * 100);
    const bar = document.createElement('div');
    bar.className = 'progress my-1';
    bar.setAttribute('role', 'progressbar');
    bar.setAttribute('aria-label', t('uploadProgress'));
    bar.setAttribute('aria-valuemin', '0');
    bar.setAttribute('aria-valuemax', '100');
    bar.setAttribute('aria-valuenow', String(percent));
    const fill = document.createElement('div');
    fill.className = 'progress-bar';
    fill.style.width = `${percent}%`;
    bar.append(fill);
    item.append(bar);
  }

  const state = document.createElement('div');
  state.className = `small${upload.phase === 'failed' ? ' text-danger' : ''}`;
  state.textContent = describe(upload);
  item.append(state);

  const actions = document.createElement('div');
  actions.className = 'd-flex gap-2 mt-1';
  if (upload.phase === 'queued' || upload.phase === 'failed') {
    actions.append(button(t('retryNow'), 'btn-outline-primary', () => void run({ kind: 'nabu/retry-upload', id: upload.id })));
  }

  actions.append(button(t('discard'), 'btn-outline-danger', () => {
    if (confirm(t('discardConfirm'))) {
      void run({ kind: 'nabu/discard', id: upload.id });
    }
  }));
  item.append(actions);
  return item;
}

function describe(upload: UploadStatus): string {
  switch (upload.phase) {
    case 'uploading':
      return t('uploadingStep', Math.min(upload.uploaded + 1, upload.steps), upload.steps);
    case 'generating':
      return t('creatingGuide');
    case 'failed':
      return t('notUploaded', upload.error === undefined ? t('serverRefused') : words(upload.error));
    case 'queued':
      if (upload.nextAttemptAt !== undefined) {
        return t('tryingAgainAt', upload.error === undefined ? t('uploadFailed') : words(upload.error), time(upload.nextAttemptAt));
      }

      return navigator.onLine ? t('waitingToUpload') : t('waitingForNetwork');
  }
}

function button(text: string, style: string, action: () => void): HTMLButtonElement {
  const result = document.createElement('button');
  result.type = 'button';
  result.className = `btn btn-sm ${style}`;
  result.textContent = text;
  result.addEventListener('click', action);
  return result;
}

function time(ms: number): string {
  return new Date(ms).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
}

/** CAP-12: the keyboard shortcuts as they are set at chrome://extensions/shortcuts. */
async function renderShortcuts(): Promise<void> {
  const names: Record<string, string> = {
    'toggle-recording': t('shortcutToggle'),
    'take-screenshot': t('shortcutScreenshot'),
    'delete-last-step': t('shortcutDeleteLast'),
  };
  const commands = (await chrome.commands.getAll()).filter((c) => c.name !== undefined && c.name in names);
  element('shortcut-list').replaceChildren(...commands.map((command) => {
    const item = document.createElement('li');
    item.className = 'd-flex justify-content-between gap-2';
    const label = document.createElement('span');
    label.textContent = names[command.name!]!;
    const keys = document.createElement('kbd');
    keys.className = command.shortcut ? '' : 'bg-body-secondary text-body-secondary';
    keys.textContent = command.shortcut || t('notSet');
    item.append(label, keys);
    return item;
  }));
  show('shortcuts', commands.length > 0);
  show('change-shortcuts', shortcutSettings() !== undefined);
}

/** Where the browser lets people change the shortcuts: a page in Chrome and Edge, a call in Firefox (CAP-19). */
function shortcutSettings(): (() => void) | undefined {
  const commands = chrome.commands as typeof chrome.commands & { openShortcutSettings?: () => Promise<void> };
  if (typeof commands.openShortcutSettings === 'function') {
    return () => void commands.openShortcutSettings!();
  }

  if (/Firefox\//.test(navigator.userAgent)) {
    return undefined;
  }

  const page = navigator.userAgent.includes('Edg/') ? 'edge://extensions/shortcuts' : 'chrome://extensions/shortcuts';
  return () => void chrome.tabs.create({ url: page });
}

/**
 * GUI-01 (ADR 0049): the side panel of Chrome and Edge, or Firefox's sidebar (CAP-19). Each package is built with only
 * its own browser's API in it (import.meta.env.NABU_BROWSER, see scripts/build.mjs).
 */
interface SidebarAction { open(): Promise<void> }

function sidebarAction(): SidebarAction | undefined {
  return (chrome as typeof chrome & { sidebarAction?: SidebarAction }).sidebarAction;
}

function sidePanelAvailable(): boolean {
  if (import.meta.env.NABU_BROWSER === 'firefox') {
    return sidebarAction() !== undefined;
  }

  return typeof chrome.sidePanel?.open === 'function';
}

/** Opens the side panel straight from the click, as both browsers require: nothing is awaited before. */
function openSidePanel(): void {
  let opened: Promise<void>;
  if (import.meta.env.NABU_BROWSER === 'firefox') {
    opened = sidebarAction()?.open() ?? Promise.reject(new Error(t('sidePanelUnavailable')));
  } else {
    opened = windowId !== undefined ? chrome.sidePanel.open({ windowId }) : Promise.reject(new Error(t('sidePanelUnavailable')));
  }

  opened.then(() => window.close(), (error: unknown) => showError((error as Error).message || t('sidePanelUnavailable')));
}

async function refresh(): Promise<void> {
  try {
    render(await getStatus());
  } catch (error) {
    showError((error as Error).message);
  }
}

async function run(message: CommandMessage): Promise<boolean> {
  showError(undefined);
  try {
    await send(message);
    return true;
  } catch (error) {
    showError((error as Error).message);
    return false;
  } finally {
    await refresh();
  }
}

async function start(): Promise<void> {
  showError(undefined);

  // Asked once: recording follows the process from page to page and site to site.
  const allowed = await chrome.permissions.request({ origins: ALL_SITES });
  if (!allowed) {
    showError(t('needsSiteAccess'));
    return;
  }

  // CAP-13: the page counts down 3, 2, 1; the popup closes so it can be seen.
  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  if (await run({ kind: 'nabu/start', countdown: true, ...(tab?.id === undefined ? {} : { tabId: tab.id }) })) {
    window.close();
  }
}

element('open-options').addEventListener('click', () => void chrome.runtime.openOptionsPage());
element('open-side-panel').addEventListener('click', openSidePanel);
element('setup-button').addEventListener('click', () => void chrome.runtime.openOptionsPage());
element('start').addEventListener('click', () => void start());
element('cancel-countdown').addEventListener('click', () => void run({ kind: 'nabu/cancel-countdown' }));
element('pause').addEventListener('click', () => void run({ kind: 'nabu/pause' }));
element('resume').addEventListener('click', () => void run({ kind: 'nabu/resume' }));
element('stop').addEventListener('click', () => void run({ kind: 'nabu/stop' }));
element('screenshot').addEventListener('click', () => void run({ kind: 'nabu/screenshot' }));
element('delete-last').addEventListener('click', () => void run({ kind: 'nabu/delete-last' }));
element('change-shortcuts').addEventListener('click', () => shortcutSettings()?.());

void chrome.windows.getCurrent().then((current) => {
  windowId = current.id;
}, () => undefined);
void refresh();
void renderShortcuts();
polling = setInterval(() => void refresh(), 750);
addEventListener('pagehide', () => clearInterval(polling));
