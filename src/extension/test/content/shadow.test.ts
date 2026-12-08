import { afterEach, beforeEach, describe as group, expect, it } from 'vitest';
import { ContentRecorder, eventOrigin, hiddenBySelector } from '../../src/content/recorder';
import { accessibleName, closestComposed, cssSelector, resolveTarget } from '../../src/content/target';
import { MASK } from '../../src/shared/detectors';
import type { CapturedMessage, ContentConfig } from '../../src/shared/protocol';

/**
 * CAP-15 (ADR 0046): web components. Events inside open shadow roots are about the element they happened on, with a
 * label and a selector that reach into the shadow root; inside a closed shadow root, the host is recorded. PRV-05: an
 * element a selector rule names keeps its text out of the step.
 */
let sent: CapturedMessage[];
let recorder: ContentRecorder;
let config: ContentConfig;

function start(): void {
  recorder = new ContentRecorder(window, (message) => sent.push(message), () => Date.parse('2026-12-07T10:00:00Z'), false, undefined, () => config);
  recorder.attach();
}

/** A custom element with an open (or closed) shadow root holding `inner`. */
function component(id: string, inner: string, mode: ShadowRootMode = 'open'): ShadowRoot {
  const host = document.createElement('expense-form');
  host.id = id;
  document.body.append(host);
  const root = host.attachShadow({ mode });
  root.innerHTML = inner;
  return root;
}

function inside(root: ShadowRoot, selector: string): HTMLElement {
  const found = root.querySelector<HTMLElement>(selector);
  if (!found) {
    throw new Error(`No element matches ${selector}`);
  }

  return found;
}

function click(element: Element): void {
  element.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true, composed: true, button: 0 }));
  element.dispatchEvent(new MouseEvent('click', { bubbles: true, composed: true, detail: 1 }));
}

beforeEach(() => {
  sent = [];
  config = { selectors: [] };
  document.body.innerHTML = '';
});

afterEach(() => recorder?.detach());

group('targets in open shadow roots (CAP-15)', () => {
  it('records the element clicked inside the shadow root, not its host', () => {
    const root = component('form', '<div class="row"><button id="save" type="button"><span>Save claim</span></button></div>');
    start();
    click(inside(root, 'span'));
    expect(sent).toHaveLength(1);
    expect(sent[0]!.event.target).toMatchObject({ tag: 'button', label: 'Save claim', selector: '#form >>> #save' });
  });

  it('finds the label of a field in the same shadow root', () => {
    const root = component('form', '<label for="amount">Amount</label><input id="amount">');
    const input = inside(root, '#amount');
    expect(accessibleName(input)).toBe('Amount');
    expect(cssSelector(input)).toBe('#form >>> #amount');
  });

  it('goes from a shadow root to its host to find what was clicked', () => {
    document.body.innerHTML = '<a href="/claims" id="claims"></a>';
    const host = document.createElement('claim-icon');
    document.getElementById('claims')!.append(host);
    const root = host.attachShadow({ mode: 'open' });
    root.innerHTML = '<svg><circle r="4"></circle></svg>';
    expect(resolveTarget(root.querySelector('circle')!)).toBe(document.getElementById('claims'));
    expect(closestComposed(root.querySelector('circle')!, 'a[href]')).toBe(document.getElementById('claims'));
  });

  it('reaches into nested shadow roots', () => {
    const outer = component('outer', '<inner-field id="field"></inner-field>');
    const inner = outer.querySelector('#field')!.attachShadow({ mode: 'open' });
    inner.innerHTML = '<input id="code" aria-label="Cost centre">';
    expect(cssSelector(inner.querySelector('#code')!)).toBe('#outer >>> #field >>> #code');
  });

  it('records committed typing and a list chosen inside a shadow root, where change events stay', () => {
    const root = component('form', '<input id="merchant"><select id="category"><option>Meals</option><option>Travel</option></select>');
    start();
    const merchant = inside(root, '#merchant') as HTMLInputElement;
    merchant.dispatchEvent(new FocusEvent('focusin', { bubbles: true, composed: true }));
    merchant.value = 'Coffee shop';
    merchant.dispatchEvent(new Event('input', { bubbles: true, composed: true }));
    merchant.dispatchEvent(new FocusEvent('focusout', { bubbles: true, composed: true }));

    const category = inside(root, '#category') as HTMLSelectElement;
    category.dispatchEvent(new FocusEvent('focusin', { bubbles: true, composed: true }));
    category.selectedIndex = 1;
    // change is not composed: only a listener on the shadow root hears it.
    category.dispatchEvent(new Event('change', { bubbles: true }));

    expect(sent.map((m) => m.event.type)).toEqual(['input', 'select']);
    expect(sent[0]!.event).toMatchObject({ value: 'Coffee shop', target: { selector: '#form >>> #merchant' } });
    expect(sent[1]!.event).toMatchObject({ option: 'Travel', target: { selector: '#form >>> #category' } });
  });

  it('stops listening to the shadow roots when it detaches', () => {
    const root = component('form', '<select id="category"><option>Meals</option><option>Travel</option></select>');
    start();
    const category = inside(root, '#category') as HTMLSelectElement;
    category.dispatchEvent(new FocusEvent('focusin', { bubbles: true, composed: true }));
    recorder.detach();
    category.selectedIndex = 1;
    category.dispatchEvent(new Event('change', { bubbles: true }));
    expect(sent).toEqual([]);
  });
});

group('closed shadow roots (CAP-15)', () => {
  it('records the host, which is all a page can see of a closed shadow root', () => {
    const root = component('payment', '<button>Pay now</button>', 'closed');
    start();
    click(root.querySelector('button')!);
    expect(sent).toHaveLength(1);
    expect(sent[0]!.event.target).toMatchObject({ tag: 'expense-form', selector: '#payment' });
  });

  it('takes the element an event started on from its composed path', () => {
    const root = component('form', '<button id="go">Go</button>');
    let origin: Element | undefined;
    document.addEventListener('click', (event) => (origin = eventOrigin(event)), { once: true });
    inside(root, '#go').dispatchEvent(new MouseEvent('click', { bubbles: true, composed: true }));
    expect(origin?.id).toBe('go');
  });
});

group('selector rules (PRV-05)', () => {
  it('leaves the text of an element a rule names out of the step, and never reads a field in it', () => {
    document.body.innerHTML = '<div class="account"><span id="number">NL91 ABNA 0417 1643 00</span><label for="iban">IBAN</label><input id="iban"></div><button id="next">Next</button>';
    config = { selectors: ['.account'] };
    start();
    click(document.getElementById('number')!);
    const field = document.getElementById('iban') as HTMLInputElement;
    field.dispatchEvent(new FocusEvent('focusin', { bubbles: true }));
    field.value = 'NL91ABNA0417164300';
    field.dispatchEvent(new Event('input', { bubbles: true }));
    field.dispatchEvent(new FocusEvent('focusout', { bubbles: true }));
    click(document.getElementById('next')!);

    expect(sent.map((m) => m.event.type)).toEqual(['click', 'input', 'click']);
    expect(sent[0]!.event.target).not.toHaveProperty('label');
    expect(sent[0]!.event.target).not.toHaveProperty('text');
    expect(sent[1]!.event.value).toBe(MASK);
    expect(sent[1]!.event.target).not.toHaveProperty('label');
    expect(JSON.stringify(sent)).not.toContain('NL91');
    expect(sent[2]!.event.target).toMatchObject({ label: 'Next' });
  });

  it('matches elements in shadow roots, and ignores a selector the browser does not understand', () => {
    const root = component('form', '<span class="secret">4111 1111 1111 1111</span>');
    expect(hiddenBySelector(inside(root, '.secret'), ['.secret'])).toBe(true);
    expect(hiddenBySelector(inside(root, '.secret'), ['#form'])).toBe(true);
    expect(hiddenBySelector(inside(root, '.secret'), ['::nonsense(', '.other'])).toBe(false);
  });
});
