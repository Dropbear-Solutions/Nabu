import { afterEach, beforeEach, describe as group, expect, it } from 'vitest';
import { describeRequest, renderChoices } from '../../src/capture/view';
import { useMessages } from '../../src/shared/i18n';
import type { CaptureChoices } from '../../src/shared/protocol';
import { getMessage } from '../helpers';

/** EDT-10 (ADR 0076): the chooser lists the person's tabs as radio buttons; sites never recorded cannot be chosen. */
beforeEach(() => useMessages(getMessage));
afterEach(() => useMessages(undefined));

const choices: CaptureChoices = {
  server: 'nabu.example.com',
  step: 3,
  tabs: [
    { id: 7, title: 'Bank', host: 'online.bank.example', allowed: false },
    { id: 2, title: '<img src=x onerror=alert(1)>', host: 'app.example.com', allowed: true },
    { id: 9, title: 'Reports', host: 'reports.example.com', allowed: true },
  ],
};

group('the tab chooser (EDT-10)', () => {
  it('says which step of which guide the screenshot is for', () => {
    expect(describeRequest(choices)).toEqual({
      heading: 'Capture for step 3',
      intro: 'Choose the tab whose screenshot replaces step 3 of your guide on nabu.example.com. The tab comes to the front for a moment; the workspace\'s rules blur what they always blur.',
    });
  });

  it('lists each tab as a radio button with its site, the first that may be captured chosen, never as markup', () => {
    const list = document.createElement('div');
    renderChoices(document, list, choices);
    const inputs = [...list.querySelectorAll<HTMLInputElement>('input[type="radio"]')];
    expect(inputs.map((input) => [input.value, input.disabled, input.checked])).toEqual([['7', true, false], ['2', false, true], ['9', false, false]]);
    expect(list.querySelector('img')).toBeNull();
    const described = inputs.map((input) => list.querySelector(`#${input.getAttribute('aria-describedby')}`)!.textContent);
    expect(described).toEqual(['online.bank.example: Nabu never takes screenshots of this site', 'app.example.com', 'reports.example.com']);
    expect(inputs[1]!.closest('label')!.textContent).toContain('<img src=x onerror=alert(1)>');
  });

  it('keeps the tab chosen when the list is shown again', () => {
    const list = document.createElement('div');
    renderChoices(document, list, choices, 9);
    expect(list.querySelector<HTMLInputElement>('input:checked')!.value).toBe('9');
    renderChoices(document, list, choices, 7);
    expect(list.querySelector<HTMLInputElement>('input:checked')!.value).toBe('2');
  });
});
