import { beforeEach, describe as group, expect, it } from 'vitest';
import { accessibleName, cssSelector, describe, isSensitiveField, isTextField, resolveTarget } from '../../src/content/target';

function html(markup: string): void {
  document.body.innerHTML = markup;
}

function $(selector: string): Element {
  const element = document.querySelector(selector);
  if (!element) {
    throw new Error(`No element matches ${selector}`);
  }

  return element;
}

beforeEach(() => html(''));

group('accessibleName (CAP-03)', () => {
  it('prefers aria-label', () => {
    html('<label for="e">Email</label><input id="e" aria-label="Work email" title="t" placeholder="p">');
    expect(accessibleName($('#e'))).toBe('Work email');
  });

  it('uses aria-labelledby before aria-label', () => {
    html('<span id="a">First</span><span id="b">name</span><input id="e" aria-labelledby="a b" aria-label="x">');
    expect(accessibleName($('#e'))).toBe('First name');
  });

  it('uses label[for] next', () => {
    html('<label for="e">Email address</label><input id="e" title="t" placeholder="p">');
    expect(accessibleName($('#e'))).toBe('Email address');
  });

  it('uses a wrapping label without the text of the field inside it', () => {
    html('<label>Remember me <input type="checkbox" id="c"></label>');
    expect(accessibleName($('#c'))).toBe('Remember me');
  });

  it('uses the element text, cut to 80 characters', () => {
    const text = 'Save '.repeat(30).trim();
    html(`<button id="b">${text}</button>`);
    const name = accessibleName($('#b'))!;
    expect(name.length).toBeLessThanOrEqual(80);
    expect(text.startsWith(name.replace(/…$/, ''))).toBe(true);
  });

  it('falls back to title, then placeholder', () => {
    html('<input id="a" title="Search the catalogue" placeholder="Search"><input id="b" placeholder="Find a product">');
    expect(accessibleName($('#a'))).toBe('Search the catalogue');
    expect(accessibleName($('#b'))).toBe('Find a product');
  });

  it('never uses a typed value', () => {
    html('<input id="e" type="text">');
    ($('#e') as HTMLInputElement).value = 'typed by the person';
    expect(accessibleName($('#e'))).toBeUndefined();
  });
});

group('cssSelector (CAP-03)', () => {
  it('uses a stable id', () => {
    html('<button id="save-expense">Save</button>');
    expect(cssSelector($('button'))).toBe('#save-expense');
  });

  it('skips generated ids and uses data-testid', () => {
    html('<button id=":r1:" data-testid="submit">Save</button>');
    expect(cssSelector($('button'))).toBe('button[data-testid="submit"]');
  });

  it('uses a unique name', () => {
    html('<form><input name="amount"></form>');
    expect(cssSelector($('input'))).toBe('input[name="amount"]');
  });

  it('builds a structural path anchored at a stable id', () => {
    html('<div id="toolbar"><span><button>A</button><button>B</button></span></div>');
    const selector = cssSelector(document.querySelectorAll('button')[1]!)!;
    expect(selector.startsWith('#toolbar')).toBe(true);
    expect(document.querySelector(selector)).toBe(document.querySelectorAll('button')[1]);
  });
});

group('resolveTarget', () => {
  it('climbs from an icon to its button', () => {
    html('<button id="b"><svg><path id="p"></path></svg></button>');
    expect(resolveTarget($('#p'))).toBe($('#b'));
  });

  it('turns a click on a checkbox label into the checkbox', () => {
    html('<input type="checkbox" id="c"><label for="c" id="l">Agree</label>');
    expect(resolveTarget($('#l'))).toBe($('#c'));
  });
});

group('describe (CAP-03)', () => {
  it('reports tag, role, label, text, selector, box and input type', () => {
    html('<div role="button tab" id="go" aria-label="Go">Continue</div>');
    const element = $('#go');
    element.getBoundingClientRect = () => ({ x: 10.04, y: 20.06, width: 100.44, height: 30, top: 20.06, left: 10.04, right: 110.48, bottom: 50.06, toJSON: () => ({}) });
    const info = describe(element);
    expect(info).toMatchObject({ tag: 'div', role: 'button', label: 'Go', text: 'Continue', selector: '#go' });
    expect(info.boundingBox).toEqual({ x: 10, y: 20.1, width: 100.4, height: 30 });
  });

  it('never includes the text or value of a form field', () => {
    html('<textarea id="notes">secret draft</textarea><input id="name" value="Ada">');
    expect(describe($('#notes')).text).toBeUndefined();
    expect(JSON.stringify(describe($('#name')))).not.toContain('Ada');
    expect(JSON.stringify(describe($('#notes')))).not.toContain('secret draft');
  });
});

group('isSensitiveField (PRV-01, CAP-05)', () => {
  it.each([
    '<input type="password">',
    '<input type="PASSWORD">',
    '<input autocomplete="current-password">',
    '<input autocomplete="section-login new-password">',
    '<input autocomplete="one-time-code">',
    '<input name="user_password">',
    '<input id="pin">',
    '<input name="otp-code">',
    '<input name="card_cvv">',
  ])('treats %s as sensitive', (markup) => {
    html(markup);
    expect(isSensitiveField($('input'))).toBe(true);
  });

  it.each(['<input type="text" name="email">', '<input name="shipping">', '<input name="spinner">', '<input name="opinion">'])('treats %s as ordinary', (markup) => {
    html(markup);
    expect(isSensitiveField($('input'))).toBe(false);
  });

  it('keeps treating a field that was a password field as sensitive (a "show password" toggle)', () => {
    html('<input type="password" id="p">');
    const field = $('#p') as HTMLInputElement;
    const everPassword = new WeakSet<Element>([field]);
    field.type = 'text';
    expect(isSensitiveField(field, everPassword)).toBe(true);
    expect(isSensitiveField(field)).toBe(false);
  });
});

group('isTextField', () => {
  it('accepts text-like inputs, text areas and editable regions', () => {
    html('<input id="a"><input id="b" type="email"><textarea id="c"></textarea><div id="d" contenteditable="true"></div><input id="e" type="checkbox"><button id="f">x</button>');
    expect(['#a', '#b', '#c', '#d'].map((s) => isTextField($(s)))).toEqual([true, true, true, true]);
    expect(['#e', '#f'].map((s) => isTextField($(s)))).toEqual([false, false]);
  });
});
