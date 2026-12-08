import type { CssRect, TargetInfo } from '../shared/protocol';

/** Elements a person means when they click on something inside them (an icon inside a button, say). */
const INTERACTIVE = [
  'a[href]', 'button', 'input', 'select', 'textarea', 'label', 'summary', 'option',
  '[role="button"]', '[role="link"]', '[role="tab"]', '[role="menuitem"]', '[role="menuitemcheckbox"]',
  '[role="menuitemradio"]', '[role="checkbox"]', '[role="radio"]', '[role="option"]', '[role="switch"]',
  '[role="combobox"]', '[role="treeitem"]', '[contenteditable=""]', '[contenteditable="true"]',
].join(',');

const TEXT_INPUT_TYPES = new Set(['', 'text', 'email', 'search', 'tel', 'url', 'number', 'password', 'date', 'datetime-local', 'month', 'time', 'week']);
const SENSITIVE_AUTOCOMPLETE = new Set(['current-password', 'new-password', 'one-time-code']);

/** Names that say a field holds a secret even when its type does not (a "show password" toggle, a PIN). */
const SECRET_NAME = /pass(word|wd|phrase|code)|pwd|secret|(^|[^a-z])(pin|otp|cvv|cvc)([^a-z]|$)/i;

export const MAX_LABEL = 80;
export const MAX_TEXT = 200;

/** Joins the selectors of an element in a shadow root (or a frame), outermost first (CAP-14, CAP-15, ADR 0046). */
export const SELECTOR_JOIN = ' >>> ';

/**
 * The element a click is about: the nearest interactive ancestor, or a checkbox for its label. CAP-15: the search goes
 * on from a shadow root to its host, so an icon in a web component inside a link is about the link.
 */
export function resolveTarget(element: Element): Element {
  const interactive = closestComposed(element, INTERACTIVE) ?? element;
  if (interactive instanceof HTMLLabelElement) {
    const control = labelledControl(interactive);
    if (control instanceof HTMLInputElement && (control.type === 'checkbox' || control.type === 'radio')) {
      return control;
    }
  }

  return interactive;
}

/** CAP-15: `element.closest(selector)`, going on from each open shadow root to its host. */
export function closestComposed(element: Element, selector: string): Element | null {
  let node: Element | null = element;
  while (node) {
    const found: Element | null = node.closest(selector);
    if (found) {
      return found;
    }

    const root = node.getRootNode();
    node = root instanceof ShadowRoot ? root.host : null;
  }

  return null;
}

/** The document or shadow root an element is in, where ids and labels are looked up. */
function rootOf(element: Element): Document | ShadowRoot {
  const root = element.getRootNode();
  return root instanceof ShadowRoot ? root : element.ownerDocument;
}

/** Text fields: typing in them is recorded as one step when it is committed (CAP-04). */
export function isTextField(element: Element): element is HTMLInputElement | HTMLTextAreaElement | HTMLElement {
  if (element instanceof HTMLTextAreaElement) {
    return true;
  }

  if (element instanceof HTMLInputElement) {
    return TEXT_INPUT_TYPES.has((element.getAttribute('type') ?? '').toLowerCase());
  }

  return element instanceof HTMLElement && element.isContentEditable;
}

/**
 * PRV-01 and CAP-05: fields whose value must never be read. Password inputs, inputs whose autocomplete is
 * current-password, new-password or one-time-code, inputs that were ever of type password (a "show password"
 * toggle turns them into text fields) and inputs whose name says they hold a secret.
 */
export function isSensitiveField(element: Element, everPassword?: WeakSet<Element>): boolean {
  if (!(element instanceof HTMLInputElement) && !(element instanceof HTMLTextAreaElement)) {
    return false;
  }

  if ((element.getAttribute('type') ?? '').toLowerCase() === 'password' || everPassword?.has(element)) {
    return true;
  }

  const tokens = (element.getAttribute('autocomplete') ?? '').toLowerCase().split(/\s+/);
  if (tokens.some((token) => SENSITIVE_AUTOCOMPLETE.has(token))) {
    return true;
  }

  return [element.getAttribute('name'), element.id].some((name) => name !== null && name !== '' && SECRET_NAME.test(name));
}

/** True for a one-time-code field, so the step says "Enter the one-time code". */
export function isOneTimeCode(element: Element): boolean {
  return (element.getAttribute('autocomplete') ?? '').toLowerCase().split(/\s+/).includes('one-time-code');
}

/** CAP-03: tag, role, accessible name, text, selector and bounding box. Never a field's value. */
export function describe(element: Element): TargetInfo {
  const tag = element.tagName.toLowerCase();
  const info: TargetInfo = { tag, boundingBox: boundingBox(element) };
  const role = element.getAttribute('role')?.trim().split(/\s+/)[0]?.toLowerCase();
  if (role) {
    info.role = role;
  }

  const label = accessibleName(element);
  if (label) {
    info.label = label;
  }

  if (!isFormField(element)) {
    const text = clean(visibleText(element), MAX_TEXT);
    if (text) {
      info.text = text;
    }
  }

  const selector = cssSelector(element);
  if (selector) {
    info.selector = selector;
  }

  if (element instanceof HTMLInputElement) {
    info.inputType = (element.getAttribute('type') ?? 'text').toLowerCase();
  }

  const autocomplete = element.getAttribute('autocomplete');
  if (autocomplete) {
    info.autocomplete = autocomplete.slice(0, 100);
  }

  return info;
}

/**
 * The accessible name, simplified: aria-labelledby, aria-label, the field's label, the element's own text (at most
 * 80 characters), an image's alt text, title, then placeholder. Values typed into fields are never used.
 */
export function accessibleName(element: Element): string | undefined {
  // CAP-15: ids and labels are looked up where the element is, in its shadow root if it has one.
  const root = rootOf(element);
  const labelledBy = element.getAttribute('aria-labelledby');
  if (labelledBy) {
    const text = labelledBy.split(/\s+/).map((id) => (id ? root.getElementById(id)?.textContent ?? '' : '')).join(' ');
    const name = clean(text, MAX_LABEL);
    if (name) {
      return name;
    }
  }

  const candidates: (string | null | undefined)[] = [element.getAttribute('aria-label')];
  if (isFormField(element)) {
    candidates.push(...labelsOf(element).map(labelText));
  } else {
    candidates.push(visibleText(element));
  }

  if (element instanceof HTMLInputElement && ['submit', 'button', 'reset'].includes(element.type)) {
    candidates.push(element.getAttribute('value'));
  }

  candidates.push(
    element instanceof HTMLImageElement ? element.alt : element.querySelector('img[alt]')?.getAttribute('alt'),
    element.getAttribute('title'),
    element.getAttribute('placeholder'),
  );

  for (const candidate of candidates) {
    const name = clean(candidate, MAX_LABEL);
    if (name) {
      return name;
    }
  }

  return undefined;
}

/**
 * A selector that finds the element again: a stable id, a test id, a name, else a short structural path anchored
 * at the nearest ancestor with a stable id. CAP-15: an element in a shadow root gets its host's selector, then
 * {@link SELECTOR_JOIN}, then its selector inside the shadow root (as the deep combinator of Puppeteer and Chrome's
 * recorder reads).
 */
export function cssSelector(element: Element): string | undefined {
  const root = rootOf(element);
  const inRoot = selectorIn(element, root);
  if (inRoot === undefined || !(root instanceof ShadowRoot)) {
    return inRoot;
  }

  const host = cssSelector(root.host);
  const joined = host === undefined ? undefined : `${host}${SELECTOR_JOIN}${inRoot}`;
  return joined !== undefined && joined.length <= 1000 ? joined : undefined;
}

/** The element's selector within its document or shadow root. */
function selectorIn(element: Element, root: Document | ShadowRoot): string | undefined {
  const document = element.ownerDocument;
  const tag = element.tagName.toLowerCase();
  const unique = (selector: string): boolean => {
    try {
      return root.querySelectorAll(selector).length === 1;
    } catch {
      return false;
    }
  };

  if (element.id && isStableId(element.id) && unique(`#${escapeCss(element.id)}`)) {
    return `#${escapeCss(element.id)}`;
  }

  for (const attribute of ['data-testid', 'data-test', 'data-qa', 'data-cy', 'name']) {
    const value = element.getAttribute(attribute);
    if (value) {
      const selector = `${tag}[${attribute}="${escapeAttribute(value)}"]`;
      if (unique(selector)) {
        return selector;
      }
    }
  }

  const parts: string[] = [];
  let node: Element | null = element;
  while (node && node !== document.documentElement && parts.length < 6) {
    if (node !== element && node.id && isStableId(node.id) && unique(`#${escapeCss(node.id)}`)) {
      parts.unshift(`#${escapeCss(node.id)}`);
      break;
    }

    const name = node.tagName.toLowerCase();
    const parent: Element | null = node.parentElement;
    const sameTag = parent ? Array.from(parent.children).filter((child) => child.tagName === node!.tagName) : [];
    parts.unshift(sameTag.length > 1 ? `${name}:nth-of-type(${sameTag.indexOf(node) + 1})` : name);
    node = parent;
  }

  const selector = parts.join(' > ');
  return selector.length <= 1000 ? selector : undefined;
}

export function boundingBox(element: Element): CssRect {
  const rect = element.getBoundingClientRect();
  const round = (value: number): number => Math.round(value * 10) / 10;
  return { x: round(rect.left), y: round(rect.top), width: round(rect.width), height: round(rect.height) };
}

/** Whitespace collapsed, at most <paramref name="max"/> characters, and only if it says something. */
export function clean(text: string | null | undefined, max: number): string | undefined {
  if (!text) {
    return undefined;
  }

  const collapsed = text.replace(/\s+/g, ' ').trim();
  if (!/[\p{L}\p{N}]/u.test(collapsed)) {
    return undefined;
  }

  return collapsed.length <= max ? collapsed : `${collapsed.slice(0, max - 1).trimEnd()}…`;
}

function isFormField(element: Element): boolean {
  return element instanceof HTMLInputElement || element instanceof HTMLTextAreaElement || element instanceof HTMLSelectElement;
}

function labelsOf(element: Element): HTMLLabelElement[] {
  const labels: HTMLLabelElement[] = [];
  if (element.id) {
    for (const label of Array.from(rootOf(element).querySelectorAll('label[for]'))) {
      if (label.getAttribute('for') === element.id) {
        labels.push(label as HTMLLabelElement);
      }
    }
  }

  const wrapping = element.closest('label');
  if (wrapping && !labels.includes(wrapping)) {
    labels.push(wrapping);
  }

  return labels;
}

function labelledControl(label: HTMLLabelElement): Element | null {
  const forId = label.getAttribute('for');
  if (forId) {
    return rootOf(label).getElementById(forId);
  }

  return label.querySelector('input, select, textarea');
}

/** A label's own words, leaving out any field or list inside it (whose options are not its name). */
function labelText(label: HTMLLabelElement): string {
  const copy = label.cloneNode(true) as HTMLLabelElement;
  copy.querySelectorAll('input, select, textarea, option').forEach((child) => child.remove());
  return copy.textContent ?? '';
}

function visibleText(element: Element): string {
  const html = element as HTMLElement;
  return (typeof html.innerText === 'string' && html.innerText !== '' ? html.innerText : element.textContent) ?? '';
}

/** Generated ids (React's ":r1:", "ember123", long numbers or hashes) change between page loads. */
function isStableId(id: string): boolean {
  return !/^:|\d{4,}|^[a-f0-9]{8,}$|^ember\d|^ext-gen|^ui-id-/i.test(id) && id.length <= 100;
}

function escapeCss(value: string): string {
  if (typeof CSS !== 'undefined' && typeof CSS.escape === 'function') {
    return CSS.escape(value);
  }

  return value.replace(/[^a-zA-Z0-9_-]/g, (c) => `\\${c}`).replace(/^(\d)/, '\\3$1 ');
}

function escapeAttribute(value: string): string {
  return value.replace(/\\/g, '\\\\').replace(/"/g, '\\"');
}
