import { afterEach, beforeEach, expect, it, describe as group } from 'vitest';
import { ContentRecorder } from '../../src/content/recorder';
import type { CapturedMessage } from '../../src/shared/protocol';

let sent: CapturedMessage[];
let recorder: ContentRecorder;
let clock: number;

function start(trustedOnly = false): void {
  recorder = new ContentRecorder(window, (message) => sent.push(message), () => clock, trustedOnly);
  recorder.attach();
}

function $(selector: string): HTMLElement {
  const element = document.querySelector<HTMLElement>(selector);
  if (!element) {
    throw new Error(`No element matches ${selector}`);
  }

  return element;
}

function pointerClick(element: Element, detail = 1): void {
  element.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true, button: 0 }));
  element.dispatchEvent(new MouseEvent('click', { bubbles: true, detail }));
}

function focus(element: Element): void {
  element.dispatchEvent(new FocusEvent('focusin', { bubbles: true }));
}

function blur(element: Element): void {
  element.dispatchEvent(new FocusEvent('focusout', { bubbles: true }));
}

/** Types into a field the way the browser reports it: the value changes and input events fire. */
function type(element: HTMLInputElement | HTMLTextAreaElement, text: string): void {
  element.value = text;
  element.dispatchEvent(new Event('input', { bubbles: true }));
}

function types(): string[] {
  return sent.map((m) => m.event.type);
}

beforeEach(() => {
  sent = [];
  clock = Date.parse('2026-12-06T10:00:00Z');
  document.body.innerHTML = '';
  document.title = 'Expenses';
});

afterEach(() => recorder?.detach());

group('clicks (CAP-02, CAP-03)', () => {
  it('reports a click once, with a screenshot and the target', () => {
    document.body.innerHTML = '<button id="save">Save</button>';
    start();
    pointerClick($('#save'));
    expect(sent).toHaveLength(1);
    expect(sent[0]!.screenshot).toBe(true);
    expect(sent[0]!.event).toMatchObject({ type: 'click', title: 'Expenses', target: { tag: 'button', label: 'Save', selector: '#save' } });
    expect(sent[0]!.event.viewport).toEqual({ width: window.innerWidth, height: window.innerHeight });
    expect(sent[0]!.event.devicePixelRatio).toBeGreaterThan(0);
  });

  it('reports a keyboard activation (click without pointerdown)', () => {
    document.body.innerHTML = '<button id="save">Save</button>';
    start();
    $('#save').dispatchEvent(new MouseEvent('click', { bubbles: true, detail: 0 }));
    expect(types()).toEqual(['click']);
  });

  it('reports a double-click without a screenshot', () => {
    document.body.innerHTML = '<span id="cell">A1</span>';
    start();
    $('#cell').dispatchEvent(new MouseEvent('dblclick', { bubbles: true }));
    expect(sent[0]).toMatchObject({ screenshot: false, event: { type: 'doubleClick' } });
  });

  it('ignores clicks a page script dispatched (untrusted events)', () => {
    document.body.innerHTML = '<button id="save">Save</button>';
    start(true);
    pointerClick($('#save'));
    expect(sent).toHaveLength(0);
  });

  it('stops listening when detached', () => {
    document.body.innerHTML = '<button id="save">Save</button>';
    start();
    recorder.detach();
    pointerClick($('#save'));
    expect(sent).toHaveLength(0);
  });
});

group('typing (CAP-04)', () => {
  it('reports committed text once, when the field loses focus', () => {
    document.body.innerHTML = '<label for="m">Merchant</label><input id="m">';
    start();
    const field = $('#m') as HTMLInputElement;
    focus(field);
    type(field, 'Coff');
    type(field, 'Coffee shop');
    expect(sent).toHaveLength(0);
    blur(field);
    field.dispatchEvent(new Event('change', { bubbles: true }));
    expect(sent).toHaveLength(1);
    expect(sent[0]).toMatchObject({ screenshot: true, event: { type: 'input', value: 'Coffee shop', target: { label: 'Merchant' } } });
  });

  it('reports the typing before the click that ends it, so steps stay in order', () => {
    document.body.innerHTML = '<input id="m"><button id="save">Save</button>';
    start();
    const field = $('#m') as HTMLInputElement;
    focus(field);
    type(field, 'Coffee');
    pointerClick($('#save'));
    blur(field);
    expect(types()).toEqual(['input', 'click']);
  });

  it('reports the typing when Enter submits', () => {
    document.body.innerHTML = '<input id="q">';
    start();
    const field = $('#q') as HTMLInputElement;
    focus(field);
    type(field, 'invoices');
    field.dispatchEvent(new KeyboardEvent('keydown', { bubbles: true, key: 'Enter' }));
    blur(field);
    expect(sent.map((m) => m.event.value)).toEqual(['invoices']);
  });

  it('does not report a field that was focused but not changed', () => {
    document.body.innerHTML = '<input id="m" value="Coffee">';
    start();
    const field = $('#m');
    focus(field);
    blur(field);
    expect(sent).toHaveLength(0);
  });

  it('caps the reported value at 1000 characters', () => {
    document.body.innerHTML = '<textarea id="t"></textarea>';
    start();
    const field = $('#t') as HTMLTextAreaElement;
    focus(field);
    type(field, 'x'.repeat(5000));
    blur(field);
    expect(sent[0]!.event.value).toHaveLength(1000);
  });
});

group('passwords are never read (PRV-01, CAP-05)', () => {
  const SECRET = 'Sentinel-Pa55word!';

  /** Makes reading the field's value fail the test: the recorder must never look at it. */
  function guard(field: HTMLInputElement): { reads: number } {
    const counter = { reads: 0 };
    // The DOM's own setter reads the old value; only reads from outside a write count.
    let writing = false;
    const prototype = Object.getPrototypeOf(field) as object;
    const descriptor = Object.getOwnPropertyDescriptor(prototype, 'value')
      ?? Object.getOwnPropertyDescriptor(Object.getPrototypeOf(prototype) as object, 'value')!;
    Object.defineProperty(field, 'value', {
      configurable: true,
      get() {
        if (!writing) {
          counter.reads++;
        }

        return descriptor.get!.call(field) as string;
      },
      set(value: string) {
        writing = true;
        try {
          descriptor.set!.call(field, value);
        } finally {
          writing = false;
        }
      },
    });
    return counter;
  }

  it.each([
    ['a password field', '<input id="f" type="password" name="pw">'],
    ['a current-password field', '<input id="f" autocomplete="current-password">'],
    ['a new-password field', '<input id="f" autocomplete="new-password">'],
    ['a one-time-code field', '<input id="f" autocomplete="one-time-code" inputmode="numeric">'],
    ['a field named like a secret', '<input id="f" name="pin">'],
  ])('records the step for %s but never its value', (_, markup) => {
    document.body.innerHTML = `${markup}<button id="next">Next</button>`;
    start();
    const field = $('#f') as HTMLInputElement;
    const counter = guard(field);
    focus(field);
    type(field, SECRET);
    field.dispatchEvent(new KeyboardEvent('keydown', { bubbles: true, key: 'Enter' }));
    field.dispatchEvent(new Event('change', { bubbles: true }));
    pointerClick($('#next'));
    blur(field);

    // Only the test itself wrote the value; the recorder read it zero times.
    expect(counter.reads).toBe(0);
    expect(types()).toEqual(['input', 'click']);
    expect(sent[0]!.event.masked).toBe(true);
    expect(sent[0]!.event.value).toBeUndefined();
    expect(JSON.stringify(sent)).not.toContain(SECRET);
  });

  it('keeps masking after a "show password" toggle turns the field into a text field', () => {
    document.body.innerHTML = '<input id="f" type="password">';
    start();
    const field = $('#f') as HTMLInputElement;
    const counter = guard(field);
    focus(field);
    field.type = 'text';
    type(field, SECRET);
    blur(field);
    expect(counter.reads).toBe(0);
    expect(sent[0]!.event).toMatchObject({ type: 'input', masked: true, target: { inputType: 'password' } });
    expect(JSON.stringify(sent)).not.toContain(SECRET);
  });

  it('does not read a password field that already had focus when recording started', () => {
    document.body.innerHTML = '<input id="f" type="password">';
    const field = $('#f') as HTMLInputElement;
    field.focus();
    const counter = guard(field);
    start();
    type(field, SECRET);
    blur(field);
    expect(counter.reads).toBe(0);
    expect(JSON.stringify(sent)).not.toContain(SECRET);
  });

  it('marks one-time-code steps so the guide can say so', () => {
    document.body.innerHTML = '<input id="f" name="code" autocomplete="one-time-code">';
    start();
    const field = $('#f') as HTMLInputElement;
    focus(field);
    type(field, '123456');
    blur(field);
    expect(sent[0]!.event.target?.autocomplete).toContain('one-time-code');
    expect(JSON.stringify(sent)).not.toContain('123456');
  });
});

group('selects and checkboxes (CAP-04)', () => {
  it('reports the chosen option by its label', () => {
    document.body.innerHTML = '<label for="c">Category</label><select id="c"><option value="1">Meals</option><option value="2">Travel</option></select>';
    start();
    const select = $('#c') as HTMLSelectElement;
    select.selectedIndex = 1;
    select.dispatchEvent(new Event('change', { bubbles: true }));
    expect(sent[0]!.event).toMatchObject({ type: 'select', option: 'Travel', target: { label: 'Category' } });
  });

  it('reports a checkbox with its new state', () => {
    document.body.innerHTML = '<input type="checkbox" id="a"><label for="a">Billable</label>';
    start();
    const box = $('#a') as HTMLInputElement;
    box.checked = true;
    box.dispatchEvent(new Event('change', { bubbles: true }));
    expect(sent[0]!.event).toMatchObject({ type: 'check', checked: true, target: { label: 'Billable' } });
  });
});

group('keyboard shortcuts (CAP-26)', () => {
  /**
   * Presses a key on an element the way Chrome reports it (keydown, in the capture phase). AltGr is a modifier of its
   * own there; happy-dom reports it whenever Alt is held.
   */
  function press(element: Element, init: KeyboardEventInit & { altGraph?: boolean }): void {
    const event = new KeyboardEvent('keydown', { bubbles: true, ...init });
    Object.defineProperty(event, 'getModifierState', { value: (name: string) => (name === 'AltGraph' ? init.altGraph === true : false) });
    element.dispatchEvent(event);
  }

  function keys(): unknown[] {
    return sent.filter((m) => m.event.type === 'keyPress').map((m) => m.event.keys);
  }

  it('records a shortcut pressed on the page, with a screenshot and no element', () => {
    start();
    press(document.body, { key: 's', code: 'KeyS', ctrlKey: true });
    expect(sent).toHaveLength(1);
    expect(sent[0]).toMatchObject({ screenshot: true, event: { type: 'keyPress', keys: { key: 'S', ctrl: true, alt: false, shift: false, meta: false }, target: { tag: 'body' }, title: 'Expenses' } });
  });

  it('records a shortcut in a field after the typing it follows', () => {
    document.body.innerHTML = '<label for="m">Message</label><textarea id="m"></textarea>';
    start();
    const field = $('#m') as HTMLTextAreaElement;
    focus(field);
    type(field, 'See you at nine');
    press(field, { key: 'Enter', code: 'Enter', ctrlKey: true });
    expect(types()).toEqual(['input', 'keyPress']);
    expect(sent[1]!.event).toMatchObject({ keys: { key: 'Enter', ctrl: true }, target: { tag: 'textarea', label: 'Message' } });
  });

  it('records Enter, Escape and Tab outside text fields, but not Enter on what it clicks', () => {
    document.body.innerHTML = '<div id="grid" tabindex="0" role="grid">Rows</div><button id="save">Save</button><a id="link" href="/x">Link</a>';
    start();
    press($('#grid'), { key: 'Enter', code: 'Enter' });
    press($('#grid'), { key: 'Escape', code: 'Escape' });
    press($('#grid'), { key: 'Tab', code: 'Tab', shiftKey: true });
    press($('#save'), { key: 'Enter', code: 'Enter' });
    press($('#link'), { key: 'Enter', code: 'Enter' });
    press($('#save'), { key: 'Escape', code: 'Escape' });
    expect(keys()).toEqual([
      { key: 'Enter', ctrl: false, alt: false, shift: false, meta: false },
      { key: 'Escape', ctrl: false, alt: false, shift: false, meta: false },
      { key: 'Tab', ctrl: false, alt: false, shift: true, meta: false },
      { key: 'Escape', ctrl: false, alt: false, shift: false, meta: false },
    ]);
  });

  it('records no typing: keys without a modifier, Shift on its own, Enter, Escape and Tab in a text field', () => {
    document.body.innerHTML = '<input id="q"><div contenteditable="true" id="doc">Text</div>';
    start();
    for (const element of [$('#q'), $('#doc'), document.body]) {
      press(element, { key: 'a', code: 'KeyA' });
      press(element, { key: 'A', code: 'KeyA', shiftKey: true });
      press(element, { key: 'ArrowDown', code: 'ArrowDown' });
    }

    for (const element of [$('#q'), $('#doc')]) {
      press(element, { key: 'Enter', code: 'Enter' });
      press(element, { key: 'Escape', code: 'Escape' });
      press(element, { key: 'Tab', code: 'Tab' });
    }

    expect(keys()).toEqual([]);
  });

  it('records Enter that submits a form from a text field, after the typing, instead of the click it makes on the default button', () => {
    document.body.innerHTML = '<form id="f"><label for="q">Search</label><input id="q"><button id="go">Go</button></form>';
    start();
    const field = $('#q') as HTMLInputElement;
    focus(field);
    type(field, 'invoices');
    press(field, { key: 'Enter', code: 'Enter' });
    // What the browser does next: a click on the form's default button (detail 0), then the form's submit event.
    $('#go').dispatchEvent(new MouseEvent('click', { bubbles: true, detail: 0 }));
    $('#f').dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }));
    expect(types()).toEqual(['input', 'keyPress']);
    expect(sent[1]).toMatchObject({
      screenshot: true,
      event: { type: 'keyPress', submits: true, keys: { key: 'Enter', ctrl: false, alt: false, shift: false, meta: false }, target: { tag: 'input', label: 'Search' } },
    });
  });

  it('records Enter that submits a form without a button, on its submit event', () => {
    document.body.innerHTML = '<form id="f"><input id="q" aria-label="Order number"></form>';
    start();
    const field = $('#q') as HTMLInputElement;
    focus(field);
    type(field, '1234');
    press(field, { key: 'Enter', code: 'Enter' });
    clock += 20;
    $('#f').dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }));
    expect(types()).toEqual(['input', 'keyPress']);
    expect(sent[1]!.event).toMatchObject({ submits: true, keys: { key: 'Enter' }, target: { label: 'Order number' } });
  });

  it('records no Enter that submits nothing, or a password field, a text area or a late submit', () => {
    document.body.innerHTML = '<form id="f"><input id="q"><input id="p" type="password"><textarea id="t"></textarea></form><input id="loose">';
    start();
    press($('#loose'), { key: 'Enter', code: 'Enter' });
    press($('#q'), { key: 'Enter', code: 'Enter' });
    clock += 1000;
    $('#f').dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }));
    press($('#p'), { key: 'Enter', code: 'Enter' });
    $('#f').dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }));
    press($('#t'), { key: 'Enter', code: 'Enter' });
    $('#f').dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }));
    expect(keys()).toEqual([]);
  });

  it('still records a button pressed with Enter as a click, and a click that submits as a click', () => {
    document.body.innerHTML = '<form id="f"><input id="q"><button id="go">Go</button></form>';
    start();
    press($('#q'), { key: 'Enter', code: 'Enter' });
    press($('#go'), { key: 'Enter', code: 'Enter' });
    $('#go').dispatchEvent(new MouseEvent('click', { bubbles: true, detail: 0 }));
    $('#f').dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }));
    clock += 2000;
    pointerClick($('#go'));
    $('#f').dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }));
    expect(types().filter((type) => type !== 'input')).toEqual(['click', 'click']);
  });

  it('leaves out editing shortcuts in a text field, and Alt on its own there (Option types characters on a Mac)', () => {
    document.body.innerHTML = '<input id="q">';
    start();
    for (const [key, code] of [['c', 'KeyC'], ['v', 'KeyV'], ['x', 'KeyX'], ['a', 'KeyA'], ['z', 'KeyZ'], ['ArrowLeft', 'ArrowLeft'], ['Backspace', 'Backspace']] as const) {
      press($('#q'), { key, code, ctrlKey: true });
      press($('#q'), { key, code, metaKey: true });
    }

    press($('#q'), { key: 'ß', code: 'KeyS', altKey: true });
    expect(keys()).toEqual([]);

    // The same keys on the page are shortcuts.
    press(document.body, { key: 'c', code: 'KeyC', ctrlKey: true });
    press(document.body, { key: 'ß', code: 'KeyS', altKey: true });
    expect(keys()).toEqual([
      { key: 'C', ctrl: true, alt: false, shift: false, meta: false },
      { key: 'S', ctrl: false, alt: true, shift: false, meta: false },
    ]);
  });

  it('names letters as the keyboard layout does, else by their position', () => {
    start();
    press(document.body, { key: 'q', code: 'KeyA', ctrlKey: true });
    press(document.body, { key: 'с', code: 'KeyC', ctrlKey: true });
    press(document.body, { key: '1', code: 'Digit1', altKey: true });
    press(document.body, { key: '/', code: 'Slash', ctrlKey: true });
    press(document.body, { key: 'F5', code: 'F5', ctrlKey: true });
    press(document.body, { key: 'Unidentified', code: 'IntlRo', ctrlKey: true });
    expect(keys().map((k) => (k as { key: string }).key)).toEqual(['Q', 'C', '1', '/', 'F5']);
  });

  it('ignores AltGr, held keys, keys while composing text, modifiers on their own and keys a page script sent', () => {
    start();
    press(document.body, { key: '@', code: 'KeyQ', ctrlKey: true, altKey: true, altGraph: true });
    press(document.body, { key: 's', code: 'KeyS', ctrlKey: true, repeat: true });
    press(document.body, { key: 's', code: 'KeyS', ctrlKey: true, isComposing: true });
    press(document.body, { key: 'Control', code: 'ControlLeft', ctrlKey: true });
    expect(keys()).toEqual([]);

    recorder.detach();
    start(true);
    press(document.body, { key: 's', code: 'KeyS', ctrlKey: true });
    expect(keys()).toEqual([]);
  });

  it('records nothing pressed in a password field, and never reads it (PRV-01)', () => {
    document.body.innerHTML = '<input id="pw" type="password" name="password"><input id="pin" name="pin">';
    start();
    for (const id of ['#pw', '#pin']) {
      const field = $(id) as HTMLInputElement;
      focus(field);
      field.value = 'Sentinel-Pa55word!';
      let reads = 0;
      const descriptor = Object.getOwnPropertyDescriptor(Object.getPrototypeOf(field) as object, 'value')
        ?? Object.getOwnPropertyDescriptor(Object.getPrototypeOf(Object.getPrototypeOf(field) as object) as object, 'value')!;
      Object.defineProperty(field, 'value', { configurable: true, get: () => { reads++; return descriptor.get!.call(field) as string; } });
      press(field, { key: 'v', code: 'KeyV', ctrlKey: true });
      press(field, { key: 'π', code: 'KeyP', altKey: true });
      press(field, { key: 's', code: 'KeyS', ctrlKey: true });
      press(field, { key: 'Enter', code: 'Enter', ctrlKey: true });
      expect(reads).toBe(0);
    }

    expect(keys()).toEqual([]);
    expect(JSON.stringify(sent)).not.toContain('Sentinel');
  });

  it('says which system the keys were pressed on, which names some of them differently', () => {
    start();
    press(document.body, { key: 's', code: 'KeyS', metaKey: true });
    expect(['mac', 'windows', 'linux', 'chromeos', undefined]).toContain(sent[0]!.event.platform);
  });
});

group('Nabu\'s own overlay (CAP-13)', () => {
  it('never records clicks or keys on it, and hides it before a screenshot is asked for', () => {
    document.body.innerHTML = '<button id="save">Save</button>';
    const host = document.createElement('nabu-recorder-overlay');
    document.documentElement.append(host);
    let concealed = 0;
    recorder = new ContentRecorder(window, (message) => sent.push(message), () => clock, false, {
      owns: (target) => target === host,
      beforeScreenshot: () => void concealed++,
    });
    recorder.attach();

    pointerClick(host);
    host.dispatchEvent(new KeyboardEvent('keydown', { bubbles: true, key: 's', code: 'KeyS', ctrlKey: true }));
    expect(sent).toHaveLength(0);
    expect(concealed).toBe(0);

    pointerClick($('#save'));
    expect(types()).toEqual(['click']);
    expect(concealed).toBe(1);
    host.remove();
  });
});

group('frames the recorder cannot get into (CAP-14, ADR 0076)', () => {
  function frame(id: string, title: string, src: string): HTMLIFrameElement {
    const element = document.createElement('iframe');
    element.id = id;
    element.title = title;
    element.srcdoc = '<p></p>';
    Object.defineProperty(element, 'src', { value: src });
    document.body.append(element);
    return element;
  }

  function startWithFrames(frameIdOf: (element: Element) => number | undefined): void {
    recorder = new ContentRecorder(window, (message) => sent.push(message), () => clock, false, { owns: () => false, beforeScreenshot: () => undefined, frameIdOf });
    recorder.attach();
  }

  it('reports the focus going into a frame as a click on the frame element, for the service worker to check', () => {
    const pay = frame('pay', 'Payment form', 'https://pay.example/form');
    startWithFrames((element) => (element === pay ? 7 : undefined));
    pay.focus();
    window.dispatchEvent(new FocusEvent('blur'));
    expect(sent).toHaveLength(1);
    expect(sent[0]).toMatchObject({
      screenshot: true,
      event: { type: 'click', target: { tag: 'iframe', label: 'Payment form' }, enteredFrame: { frameId: 7, url: 'https://pay.example/form' } },
    });
  });

  it('reports the typing first, and nothing for Tab into a frame, the window losing focus elsewhere, or an element losing it', () => {
    document.body.innerHTML = '<input id="q">';
    const pay = frame('pay', 'Payment form', 'https://pay.example/form');
    startWithFrames(() => undefined);
    const field = $('#q') as HTMLInputElement;
    field.focus();
    focus(field);
    type(field, 'Coffee');
    window.dispatchEvent(new FocusEvent('blur'));
    field.dispatchEvent(new FocusEvent('blur'));
    expect(types()).toEqual([]);

    pay.focus();
    window.dispatchEvent(new FocusEvent('blur'));
    expect(types()).toEqual(['input', 'click']);
    expect(sent[1]!.event.enteredFrame).toEqual({ url: 'https://pay.example/form' });

    field.focus();
    field.dispatchEvent(new KeyboardEvent('keydown', { bubbles: true, key: 'Tab', code: 'Tab' }));
    pay.focus();
    window.dispatchEvent(new FocusEvent('blur'));
    expect(types()).toEqual(['input', 'click']);
  });
});
