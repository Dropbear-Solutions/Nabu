import { t } from '../shared/i18n';
import type { CaptureChoices } from '../shared/protocol';

/**
 * EDT-10 (ADR 0076): how the chooser shows the person's tabs. Each tab is a radio button named by its title and
 * described by its site; a tab of a site Nabu never records is shown, disabled, with the reason. Arrow keys move
 * between the tabs, as in any group of radio buttons; the first tab that may be captured is chosen to start with.
 */
export function renderChoices(document: Document, list: HTMLElement, choices: CaptureChoices, chosen?: number): void {
  const items = choices.tabs.map((tab, index) => {
    const label = document.createElement('label');
    label.className = `list-group-item d-flex gap-2 align-items-start${tab.allowed ? '' : ' text-body-secondary'}`;

    const input = document.createElement('input');
    input.className = 'form-check-input flex-shrink-0 mt-1';
    input.type = 'radio';
    input.name = 'tab';
    input.value = String(tab.id);
    input.disabled = !tab.allowed;
    input.id = `tab-${index}`;
    const details = document.createElement('small');
    details.id = `tab-${index}-site`;
    details.className = 'd-block text-body-secondary';
    details.textContent = tab.allowed ? tab.host : t('captureBlockedSite', tab.host);
    input.setAttribute('aria-describedby', details.id);

    const text = document.createElement('span');
    text.className = 'min-w-0';
    const title = document.createElement('span');
    title.className = 'tab-title d-block';
    title.textContent = tab.title;
    text.append(title, details);
    label.append(input, text);
    return { label, input, tab };
  });

  list.replaceChildren(...items.map((item) => item.label));
  const keep = items.find((item) => item.tab.allowed && item.tab.id === chosen) ?? items.find((item) => item.tab.allowed);
  if (keep) {
    keep.input.checked = true;
  }
}

/** The heading and the sentence above the tabs. */
export function describeRequest(choices: CaptureChoices): { heading: string; intro: string } {
  return {
    heading: t('captureHeading', choices.step),
    intro: t('captureIntro', choices.step, choices.server),
  };
}
