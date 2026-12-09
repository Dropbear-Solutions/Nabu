import '../shared/browser';
import { localise, t } from '../shared/i18n';
import { ALL_SITES, element, send, show } from '../shared/messaging';
import type { CaptureChoices } from '../shared/protocol';
import { applyColourMode } from '../shared/theme';
import { describeRequest, renderChoices } from './view';

/**
 * EDT-10 (ADR 0076): the window in which the person chooses the tab whose screenshot replaces a step's, after
 * "Capture for step N" in the guide editor. Nothing is captured until they choose here: no web page can reach this
 * window. Closing it, Cancel or Esc gives the editor nothing.
 */
localise(document);
applyColourMode();

const token = location.hash.slice(1);
let choices: CaptureChoices | undefined;
let busy = false;

function showError(text: string | undefined): void {
  const box = element('message');
  box.textContent = text ?? '';
  show('message', text !== undefined);
}

function chosenTab(): number | undefined {
  const input = document.querySelector<HTMLInputElement>('input[name="tab"]:checked');
  return input ? Number(input.value) : undefined;
}

async function load(): Promise<void> {
  if (busy) {
    return;
  }

  try {
    const keep = chosenTab();
    choices = await send<CaptureChoices>({ kind: 'nabu/capture-choices', token });
    const text = describeRequest(choices);
    element('heading').textContent = text.heading;
    element('intro').textContent = text.intro;
    document.title = text.heading;
    renderChoices(document, element('tabs'), choices, keep);
    const none = !choices.tabs.some((tab) => tab.allowed);
    show('no-tabs', choices.tabs.length === 0);
    element<HTMLButtonElement>('capture').disabled = none;
  } catch (error) {
    showError((error as Error).message);
    element<HTMLButtonElement>('capture').disabled = true;
  }
}

element<HTMLFormElement>('choose-form').addEventListener('submit', (event) => {
  event.preventDefault();
  const tabId = chosenTab();
  if (busy) {
    return;
  }

  if (tabId === undefined) {
    showError(t('captureChooseTab'));
    return;
  }

  // Asked once, as for the first recording (CAP-25): a screenshot needs access to the page in the tab.
  const access = chrome.permissions.request({ origins: ALL_SITES });
  void (async () => {
    if (!(await access.catch(() => false))) {
      showError(t('needsSiteAccess'));
      return;
    }

    busy = true;
    showError(undefined);
    show('working', true);
    element<HTMLButtonElement>('capture').disabled = true;
    try {
      // The service worker closes this window once the editor has the screenshot.
      await send({ kind: 'nabu/capture-choose', token, tabId });
    } catch (error) {
      busy = false;
      show('working', false);
      element<HTMLButtonElement>('capture').disabled = false;
      showError((error as Error).message);
      window.focus();
    }
  })();
});

function cancel(): void {
  void send({ kind: 'nabu/capture-cancel', token }).catch(() => undefined).finally(() => window.close());
}

element('cancel').addEventListener('click', cancel);
document.addEventListener('keydown', (event) => {
  if (event.key === 'Escape' && !busy) {
    cancel();
  }
});

// Tabs opened or closed meanwhile: the list follows when the window gets the focus again.
window.addEventListener('focus', () => void load());
void load().then(() => document.querySelector<HTMLInputElement>('input[name="tab"]:checked')?.focus());
