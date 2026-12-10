import { afterEach, beforeEach, describe as group, expect, it } from 'vitest';
import { Overlay, type OverlayAction } from '../../src/content/overlay';
import { useMessages } from '../../src/shared/i18n';

let actions: OverlayAction[];
let overlay: Overlay;

function host(): HTMLElement | null {
  return document.querySelector('nabu-recorder-overlay');
}

/** The closed shadow root, which the page cannot reach: only a test looks inside. */
function root(): ShadowRoot {
  return (overlay as unknown as { root: ShadowRoot }).root;
}

function text(): string {
  return root().textContent ?? '';
}

function click(selector: string): void {
  root().querySelector<HTMLElement>(selector)!.dispatchEvent(new MouseEvent('click', { bubbles: true }));
}

beforeEach(() => {
  actions = [];
  document.body.innerHTML = '<main>Page</main>';
  overlay = new Overlay(window, (action) => actions.push(action), false);
});

afterEach(() => overlay.remove());

group('the recording indicator and countdown (CAP-13)', () => {
  it('live in a closed shadow root the page cannot reach or restyle', () => {
    overlay.show({ kind: 'nabu/indicator', phase: 'recording', steps: 3 });
    const element = host()!;
    expect(element.parentElement).toBe(document.documentElement);
    expect(element.shadowRoot).toBeNull();
    expect(element.getAttribute('style')).toContain('display: block !important');
    expect(element.getAttribute('style')).toContain('z-index: 2147483647 !important');
    expect(document.body.textContent).toBe('Page');
    expect(overlay.owns(element)).toBe(true);
    expect(overlay.owns(document.body)).toBe(false);
  });

  it('counts down and is cancelled with Esc, which the page does not see', () => {
    const seen: string[] = [];
    document.addEventListener('keydown', (event) => seen.push(event.key), { capture: true });
    overlay.show({ kind: 'nabu/indicator', phase: 'countdown', seconds: 3 });
    expect(text()).toContain('3');
    expect(text()).toContain('Esc');

    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    expect(actions).toEqual(['cancel-countdown']);
    expect(host()).toBeNull();
    expect(seen).toEqual([]);

    // Once it is gone, Esc is the page's again.
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    expect(actions).toEqual(['cancel-countdown']);
  });

  it('shows the steps so far with Pause and Stop, then Resume when paused', () => {
    overlay.show({ kind: 'nabu/indicator', phase: 'recording', steps: 1 });
    expect(text()).toContain('Recording');
    expect(text()).toContain('1 step');
    click('button.toggle');
    click('button.stop');
    expect(actions).toEqual(['pause', 'stop']);

    overlay.show({ kind: 'nabu/indicator', phase: 'paused', steps: 4 });
    expect(text()).toContain('Paused');
    expect(text()).toContain('4 steps');
    click('button.toggle');
    expect(actions).toEqual(['pause', 'stop', 'resume']);
  });

  it('ignores clicks a page script made', () => {
    overlay = new Overlay(window, (action) => actions.push(action), true);
    overlay.show({ kind: 'nabu/indicator', phase: 'recording', steps: 1 });
    click('button.stop');
    expect(actions).toEqual([]);
  });

  it('comes back when the page removes it', async () => {
    overlay.show({ kind: 'nabu/indicator', phase: 'recording', steps: 1 });
    host()!.remove();
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(host()).not.toBeNull();
  });

  it('is hidden for every screenshot and shows again when the last one is taken', async () => {
    overlay.show({ kind: 'nabu/indicator', phase: 'recording', steps: 1 });
    const first = overlay.conceal();
    const second = overlay.conceal();
    expect(host()!.style.getPropertyValue('display')).toBe('none');
    await Promise.all([first, second]);

    // An update while hidden stays hidden.
    overlay.show({ kind: 'nabu/indicator', phase: 'recording', steps: 2 });
    overlay.reveal();
    expect(host()!.style.getPropertyValue('display')).toBe('none');
    overlay.reveal();
    expect(host()!.style.getPropertyValue('display')).toBe('block');
  });

  it('answers at once when there is nothing to hide', async () => {
    await overlay.conceal();
    overlay.reveal();
    overlay.show({ kind: 'nabu/indicator', phase: 'countdown', seconds: 3 });
    expect(host()!.style.getPropertyValue('display')).toBe('block');
  });

  it('leaves the page when recording stops', () => {
    overlay.show({ kind: 'nabu/indicator', phase: 'recording', steps: 1 });
    overlay.show({ kind: 'nabu/indicator', phase: 'none' });
    expect(host()).toBeNull();
  });
  it('speaks the browser’s language (L10N-01)', () => {
    // A stand-in language that marks every message: no text of the overlay is left in English.
    useMessages((key, substitutions) => `⟦${key}${[substitutions ?? []].flat().map((s) => ` ${s}`).join('')}⟧`);
    overlay.show({ kind: 'nabu/indicator', phase: 'countdown', seconds: 3 });
    expect(root().querySelector('.count')!.textContent).toBe('3⟦overlayCountdownHint⟧');

    overlay.show({ kind: 'nabu/indicator', phase: 'paused', steps: 4 });
    const indicator = root().querySelector('.indicator')!;
    expect(indicator.getAttribute('aria-label')).toBe('⟦overlayPausedLabel⟧');
    expect(indicator.textContent).toBe('⟦statePaused⟧⟦manySteps 4⟧⟦resume⟧⟦stop⟧');
    expect(root().querySelector<HTMLElement>('button.stop')!.title).toBe('⟦stopAndUpload⟧');

    overlay.show({ kind: 'nabu/indicator', phase: 'recording', steps: 1 });
    expect(root().querySelector('.indicator')!.getAttribute('aria-label')).toBe('⟦overlayRecordingLabel⟧');
    expect(root().querySelector('.indicator')!.textContent).toBe('⟦stateRecording⟧⟦oneStep⟧⟦pause⟧⟦stop⟧');
  });
});
