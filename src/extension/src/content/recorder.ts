import { MASK } from '../shared/detectors';
import type { CapturedEvent, CapturedMessage, ContentConfig, KeyCombination, RecordedEventType } from '../shared/protocol';
import { closestComposed, describe, isOneTimeCode, isSensitiveField, isTextField, resolveTarget } from './target';

export type Send = (message: CapturedMessage) => void;

/** What the recorder needs from the page's overlay (CAP-13). */
export interface OverlayHooks {
  /** Whether an event happened on Nabu's own overlay, which is never recorded. */
  owns(target: EventTarget | null): boolean;
  /** A screenshot is about to be asked for: hide the overlay now, to save a moment before it is taken. */
  beforeScreenshot(): void;
  /** CAP-14: the frame id of a frame element, when it is known (see the content script's entry point). */
  frameIdOf?(element: Element): number | undefined;
}

const NO_OVERLAY: OverlayHooks = { owns: () => false, beforeScreenshot: () => undefined };

/** No selector rules: what the recorder uses until the service worker says otherwise. */
const NO_CONFIG: ContentConfig = { selectors: [] };

/**
 * Events that do not leave a shadow root (CAP-15): listened to on each open shadow root the person works in, as the
 * listeners on the window never hear them.
 */
const SHADOW_EVENTS = ['change', 'submit'];

/**
 * CAP-15: the element an event really happened on. Listeners on the window see an event from inside a shadow root as
 * if it happened on its host; the event's composed path starts at the element inside open shadow roots, and at the
 * host of a closed one, which is then what is recorded.
 */
export function eventOrigin(event: Event): Element | undefined {
  const path = typeof event.composedPath === 'function' ? event.composedPath() : [];
  // Browsers leave a closed shadow root out of the path seen from outside it; should one be there, its host stands in.
  const closed = path.findLastIndex((node) => node instanceof ShadowRoot && node.mode === 'closed');
  const first = closed >= 0 ? path[closed + 1] : path[0];
  const node = (first ?? event.target) as Node | null;
  if (node instanceof Element) {
    return node;
  }

  return node instanceof Node ? node.parentElement ?? undefined : undefined;
}

/** PRV-05 (ADR 0047): whether an element is, or is inside, an element a workspace's selector rule names. */
export function hiddenBySelector(element: Element, selectors: readonly string[]): boolean {
  return selectors.some((selector) => {
    try {
      return closestComposed(element, selector) !== null;
    } catch {
      // A selector this browser does not understand names nothing here.
      return false;
    }
  });
}

/** A click arriving this long after a pointerdown on the same element is the same click, not a keyboard one. */
const POINTER_CLICK_WINDOW_MS = 1500;
const MAX_VALUE = 1000;

/** CAP-26: keys that are only modifiers, or that type nothing a step could describe. */
const MODIFIER_KEYS = new Set(['Control', 'Shift', 'Alt', 'Meta', 'AltGraph', 'CapsLock', 'Fn', 'FnLock', 'Hyper', 'Super', 'Symbol', 'SymbolLock', 'OS', 'NumLock', 'ScrollLock', 'Dead', 'Process', 'Unidentified']);
const NAMED_KEYS = new Set(['Enter', 'Escape', 'Tab', 'Backspace', 'Delete', 'Insert', 'Home', 'End', 'PageUp', 'PageDown', 'ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight', 'F1', 'F2', 'F3', 'F4', 'F5', 'F6', 'F7', 'F8', 'F9', 'F10', 'F11', 'F12']);
const PUNCTUATION: Record<string, string> = { Comma: ',', Period: '.', Slash: '/', Semicolon: ';', Quote: "'", BracketLeft: '[', BracketRight: ']', Backslash: '\\', Minus: '-', Equal: '=', Backquote: '`' };

/** CAP-26: shortcuts that are part of editing text in a field (copy, paste, undo, moving by word), not steps. */
const EDITING_KEYS = new Set(['A', 'C', 'V', 'X', 'Y', 'Z', 'ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight', 'Home', 'End', 'PageUp', 'PageDown', 'Backspace', 'Delete']);

/**
 * CAP-26: how long after Enter in a text field the form's submission (or the click on its default button that the
 * browser makes for it) still counts as caused by it. Chrome and Firefox submit on the key press after the keydown.
 */
const ENTER_SUBMIT_WINDOW_MS = 500;

/** CAP-14: the focus going into a frame this soon after Tab was moved there by the keyboard, not by a click. */
const KEYBOARD_FOCUS_MS = 300;

/** Elements that Enter activates: the click it causes is the step. */
const ACTIVATED_BY_ENTER = 'a[href], button, summary, input[type="submit"], input[type="button"], input[type="reset"], input[type="image"], input[type="checkbox"], input[type="radio"], [role="button"], [role="link"], [role="menuitem"], [role="tab"], [role="option"]';

interface FieldState {
  /** The value when the field got focus; never read for sensitive fields. */
  initial?: string;
  dirty: boolean;
}

/**
 * CAP-02 to CAP-05, CAP-10 and CAP-26: listens in the capture phase and reports clicks, committed text input, select
 * and checkbox changes, and keyboard shortcuts. Typing is reported once, when the field loses focus or the next click
 * happens, so the order of steps matches what the person did (a click elsewhere fires before the field's change
 * event). The values of password and one-time-code fields are never read, and no key pressed in one is recorded
 * (PRV-01). Events on Nabu's own overlay (CAP-13) are never recorded.
 *
 * CAP-15: events inside open shadow roots are about the element they happened on (see {@link eventOrigin}), and the
 * shadow roots the person works in are listened to as well. PRV-05: an element a workspace's selector rule names keeps
 * its text out of the step, typed values included.
 */
export class ContentRecorder {
  private readonly fields = new WeakMap<Element, FieldState>();
  private readonly lastReported = new WeakMap<Element, string>();
  private readonly everPassword = new WeakSet<Element>();
  private readonly shadowRoots = new Set<ShadowRoot>();
  private lastPointer: { element: Element; time: number } | undefined;
  /** CAP-26: Enter pressed in a single-line text field of a form, which may be about to submit it. */
  private pendingEnter: { form: HTMLFormElement; time: number; event: CapturedEvent } | undefined;
  private focused: Element | undefined;
  /** CAP-14: when Tab was last pressed in this frame. */
  private lastTabAt = Number.NEGATIVE_INFINITY;
  private readonly listeners: [string, (event: Event) => void][];

  /**
   * @param trustedOnly ignore events a page script dispatched itself (only tests turn this off).
   * @param config the settings from the service worker, read at each event (ADR 0047).
   */
  constructor(
    private readonly window: Window,
    private readonly send: Send,
    private readonly now: () => number = () => Date.now(),
    private readonly trustedOnly = true,
    private readonly overlay: OverlayHooks = NO_OVERLAY,
    private readonly config: () => ContentConfig = () => NO_CONFIG,
  ) {
    this.listeners = [
      ['pointerdown', (e) => this.onPointerDown(e as PointerEvent)],
      ['click', (e) => this.onClick(e as MouseEvent)],
      ['dblclick', (e) => this.onDoubleClick(e as MouseEvent)],
      ['focusin', (e) => this.onFocusIn(e)],
      ['input', (e) => this.onInput(e)],
      ['change', (e) => this.onChange(e)],
      ['keydown', (e) => this.onKeyDown(e as KeyboardEvent)],
      ['submit', (e) => this.onSubmit(e)],
      ['focusout', (e) => this.onFocusOut(e)],
      ['blur', (e) => this.onBlur(e)],
    ];
  }

  attach(): void {
    for (const [type, listener] of this.listeners) {
      this.window.addEventListener(type, listener, { capture: true, passive: true });
    }

    // A field that already had focus when recording started, also inside open shadow roots (CAP-15).
    let active = this.window.document.activeElement;
    while (active?.shadowRoot?.activeElement) {
      this.observe(active.shadowRoot);
      active = active.shadowRoot.activeElement;
    }

    if (active && isTextField(active)) {
      this.track(active);
    }
  }

  detach(): void {
    for (const [type, listener] of this.listeners) {
      this.window.removeEventListener(type, listener, { capture: true });
    }

    for (const root of this.shadowRoots) {
      for (const [type, listener] of this.listeners.filter(([name]) => SHADOW_EVENTS.includes(name))) {
        root.removeEventListener(type, listener, { capture: true });
      }
    }

    this.shadowRoots.clear();
  }

  /**
   * CAP-15: the element an event happened on (inside open shadow roots), and the shadow roots it passed through, which
   * are listened to from now on for the events that do not leave them. Undefined for events on Nabu's own overlay.
   */
  private origin(event: Event): Element | undefined {
    if (this.overlay.owns(event.target)) {
      return undefined;
    }

    if (typeof event.composedPath === 'function') {
      for (const node of event.composedPath()) {
        if (node instanceof ShadowRoot && node.mode === 'open') {
          this.observe(node);
        }
      }
    }

    return eventOrigin(event);
  }

  private observe(root: ShadowRoot): void {
    if (this.shadowRoots.has(root)) {
      return;
    }

    this.shadowRoots.add(root);
    for (const [type, listener] of this.listeners.filter(([name]) => SHADOW_EVENTS.includes(name))) {
      root.addEventListener(type, listener, { capture: true, passive: true });
    }
  }

  private onPointerDown(event: PointerEvent): void {
    const origin = this.trusted(event) && event.button === 0 ? this.origin(event) : undefined;
    if (!origin) {
      return;
    }

    const target = resolveTarget(origin);
    this.pendingEnter = undefined;
    if (this.focused && this.focused !== target) {
      this.flush(this.focused);
    }

    this.lastPointer = { element: target, time: this.now() };
    this.report('click', target, true);
  }

  /** Keyboard activation (Enter or Space on a button) fires click without pointerdown. */
  private onClick(event: MouseEvent): void {
    const origin = this.trusted(event) ? this.origin(event) : undefined;
    if (!origin) {
      return;
    }

    const target = resolveTarget(origin);
    const pointer = this.lastPointer;
    if (pointer && this.now() - pointer.time <= POINTER_CLICK_WINDOW_MS && (pointer.element === target || pointer.element.contains(target) || target.contains(pointer.element))) {
      return;
    }

    // CAP-26: Enter in a field of a form clicks the form's default button for it; pressing Enter is the step.
    if (event.detail === 0 && this.submitsByEnter(formOf(origin) ?? formOf(target))) {
      return;
    }

    if (event.detail === 0 && this.focused && this.focused !== target) {
      this.flush(this.focused);
    }

    this.report('click', target, true);
  }

  private onDoubleClick(event: MouseEvent): void {
    const origin = this.trusted(event) ? this.origin(event) : undefined;
    if (origin) {
      this.report('doubleClick', resolveTarget(origin), false);
    }
  }

  private onFocusIn(event: Event): void {
    const origin = this.origin(event);
    if (origin && isTextField(origin)) {
      this.track(origin);
    }
  }

  private onInput(event: Event): void {
    const target = eventOrigin(event);
    if (target && isTextField(target)) {
      const state = this.fields.get(target) ?? this.track(target);
      state.dirty = true;
    }
  }

  private onChange(event: Event): void {
    const target = this.trusted(event) ? eventOrigin(event) : undefined;
    if (!target) {
      return;
    }

    if (target instanceof HTMLSelectElement) {
      this.reportSelect(target);
    } else if (target instanceof HTMLInputElement && (target.type === 'checkbox' || target.type === 'radio')) {
      this.reportEvent({ ...this.base('check', target), checked: target.checked }, true);
    } else if (isTextField(target)) {
      this.flush(target);
    }
  }

  /**
   * Enter submits a form, often before the field's change event: report the typing first. CAP-26: a key combination
   * is a step of its own, with a screenshot of the page before it reacts.
   */
  private onKeyDown(event: KeyboardEvent): void {
    if (event.key === 'Tab') {
      this.lastTabAt = this.now();
    }

    const target = this.origin(event);
    if (!target) {
      return;
    }

    this.pendingEnter = undefined;
    if (event.key === 'Enter' && isTextField(target) && !(target instanceof HTMLTextAreaElement)) {
      this.flush(target);
    }

    if (!this.trusted(event) || event.repeat || event.isComposing) {
      return;
    }

    this.expectSubmit(event, target);

    const keys = this.shortcut(event, target);
    if (!keys) {
      return;
    }

    // The typing before a shortcut (Ctrl+Enter to send, say) is its own step, first.
    if (this.focused && this.focused !== target) {
      this.flush(this.focused);
    } else if (isTextField(target)) {
      this.flush(target);
    }

    // A key pressed on the page itself is about no element (and the page's whole text is no label).
    const onPage = target === this.window.document.body || target === this.window.document.documentElement;
    const base = onPage ? { ...this.page('keyPress'), target: { tag: 'body' } } : this.base('keyPress', target);
    const system = platform(this.window);
    this.reportEvent({ ...base, keys, ...(system ? { platform: system } : {}) }, true);
  }

  /**
   * CAP-26: the key combination to record, if this key press is one: a key with Ctrl, Meta or Alt (Shift alone is
   * typing), or Enter, Escape or Tab outside a text field. Never in a password field (PRV-01), never AltGr (which types
   * characters on many keyboards), and in a text field never Alt on its own (Option types characters on a Mac) or an
   * editing shortcut such as copy, paste or undo.
   */
  private shortcut(event: KeyboardEvent, target: Element): KeyCombination | undefined {
    if (MODIFIER_KEYS.has(event.key) || event.getModifierState?.('AltGraph') || isSensitiveField(target, this.everPassword)) {
      return undefined;
    }

    const key = keyName(event);
    if (!key) {
      return undefined;
    }

    const keys: KeyCombination = { key, ctrl: event.ctrlKey, alt: event.altKey, shift: event.shiftKey, meta: event.metaKey };
    const text = isTextField(target);
    if (keys.ctrl || keys.meta) {
      return text && EDITING_KEYS.has(key) ? undefined : keys;
    }

    if (keys.alt) {
      return text ? undefined : keys;
    }

    if (text || !['Enter', 'Escape', 'Tab'].includes(key)) {
      return undefined;
    }

    // Enter on a button or link clicks it, and the click is the step.
    return key === 'Enter' && closestComposed(target, ACTIVATED_BY_ENTER) ? undefined : keys;
  }

  /**
   * CAP-26: Enter on its own in a single-line field of a form (never a password field, PRV-01) may submit the form. It
   * is a step only if it does: when the form's submit event follows, or the click the browser makes on the form's
   * default button for it. A page that handles Enter itself and submits nothing gets no step, and the typing before
   * it is its own step, as always. Nothing typed is ever recorded key by key.
   */
  private expectSubmit(event: KeyboardEvent, target: Element): void {
    if (event.key !== 'Enter' || event.ctrlKey || event.altKey || event.metaKey || event.shiftKey || event.getModifierState?.('AltGraph')) {
      return;
    }

    const form = target instanceof HTMLInputElement && isTextField(target) ? target.form : null;
    if (!form || isSensitiveField(target, this.everPassword)) {
      return;
    }

    const keys: KeyCombination = { key: 'Enter', ctrl: false, alt: false, shift: false, meta: false };
    const system = platform(this.window);
    this.pendingEnter = { form, time: this.now(), event: { ...this.base('keyPress', target), keys, submits: true, ...(system ? { platform: system } : {}) } };
  }

  /** CAP-26: whether Enter, pressed a moment ago in a field of this form, submits it now; if so it is reported, once. */
  private submitsByEnter(form: HTMLFormElement | null): boolean {
    const pending = this.pendingEnter;
    if (!pending || !form || pending.form !== form || this.now() - pending.time > ENTER_SUBMIT_WINDOW_MS) {
      return false;
    }

    this.pendingEnter = undefined;
    this.reportEvent(pending.event, true);
    return true;
  }

  private onSubmit(event: Event): void {
    const form = event.target;
    if (form instanceof HTMLFormElement) {
      this.submitsByEnter(form);
    }
  }

  /**
   * CAP-14 (ADR 0076): this window lost the focus to one of its frames. A click in a frame is never seen by the page
   * around it; if the recorder runs in that frame, the frame reports the click itself. If it cannot (another site's
   * frame the browser does not let Nabu into), the click is still a step: a click on the frame element, which the
   * service worker keeps, noted, only after checking that no recorder answers in that frame. Focus moved there with Tab
   * is not a click.
   */
  private onBlur(event: Event): void {
    // The window's own blur, not an element's (which this capturing listener hears too).
    if (event.target instanceof Node || !this.trusted(event) || this.now() - this.lastTabAt <= KEYBOARD_FOCUS_MS) {
      return;
    }

    let active = this.window.document.activeElement;
    while (active?.shadowRoot?.activeElement) {
      active = active.shadowRoot.activeElement;
    }

    if (!active || (active.localName !== 'iframe' && active.localName !== 'frame') || this.overlay.owns(active)) {
      return;
    }

    if (this.focused) {
      this.flush(this.focused);
    }

    const frameId = this.overlay.frameIdOf?.(active);
    const url = (active as HTMLIFrameElement).src;
    this.reportEvent({ ...this.base('click', active), enteredFrame: { ...(frameId !== undefined ? { frameId } : {}), ...(url ? { url } : {}) } }, true);
  }

  private onFocusOut(event: Event): void {
    const target = this.origin(event);
    if (target && isTextField(target)) {
      this.flush(target);
      if (this.focused === target) {
        this.focused = undefined;
      }
    }
  }

  private trusted(event: Event): boolean {
    return event.isTrusted || !this.trustedOnly;
  }

  /** PRV-01: whether a field holds a secret, as far as this recorder knows (a "show password" field among them). */
  isSecret(element: Element): boolean {
    return isSensitiveField(element, this.everPassword);
  }

  /** PRV-05: whether a workspace's selector rule names the element or one around it. */
  private hidden(element: Element): boolean {
    return hiddenBySelector(element, this.config().selectors);
  }

  private track(element: Element): FieldState {
    if (element instanceof HTMLInputElement && element.type === 'password') {
      this.everPassword.add(element);
    }

    const state: FieldState = { dirty: false };
    if (!isSensitiveField(element, this.everPassword) && !this.hidden(element)) {
      state.initial = readValue(element);
    }

    this.fields.set(element, state);
    this.focused = element;
    return state;
  }

  /**
   * Reports a field's committed text once per value. A sensitive field's value is never read; neither is that of a field
   * a selector rule hides, which is reported as masked text (PRV-05).
   */
  private flush(element: Element): void {
    const state = this.fields.get(element);
    if (isSensitiveField(element, this.everPassword)) {
      if (state?.dirty && this.lastReported.get(element) !== '\u0000masked') {
        state.dirty = false;
        this.lastReported.set(element, '\u0000masked');
        this.reportEvent({ ...this.base('input', element), masked: true }, true);
      }

      return;
    }

    if (this.hidden(element)) {
      if (state?.dirty) {
        state.dirty = false;
        this.reportEvent({ ...this.base('input', element), value: MASK }, true);
      }

      return;
    }

    const value = readValue(element);
    const changed = state ? state.dirty || value !== state.initial : true;
    if (!changed || this.lastReported.get(element) === value) {
      return;
    }

    if (state) {
      state.dirty = false;
      state.initial = value;
    }

    this.lastReported.set(element, value);
    this.reportEvent({ ...this.base('input', element), value: value.slice(0, MAX_VALUE) }, true);
  }

  private reportSelect(select: HTMLSelectElement): void {
    const option = select.selectedOptions[0] ?? select.options[select.selectedIndex];
    const text = option && !this.hidden(select) ? (option.label || option.textContent || '').replace(/\s+/g, ' ').trim() : '';
    this.reportEvent({ ...this.base('select', select), ...(text ? { option: text.slice(0, 200) } : {}) }, true);
  }

  private report(type: RecordedEventType, element: Element, screenshot: boolean): void {
    this.reportEvent(this.base(type, element), screenshot);
  }

  private reportEvent(event: CapturedEvent, screenshot: boolean): void {
    if (screenshot) {
      this.overlay.beforeScreenshot();
    }

    this.send({ kind: 'nabu/captured', event, screenshot });
  }

  private base(type: RecordedEventType, element: Element): CapturedEvent {
    const target = describe(element);
    if (this.hidden(element)) {
      // PRV-05: a selector rule hides what the element says; its role and place on the page are kept.
      delete target.label;
      delete target.text;
    }

    if (type === 'input' && element instanceof HTMLInputElement && this.everPassword.has(element)) {
      target.inputType = 'password';
    }

    if (type === 'input' && isOneTimeCode(element) && !target.autocomplete?.includes('one-time-code')) {
      target.autocomplete = 'one-time-code';
    }

    return { ...this.page(type), target };
  }

  /** What every event says about the page it happened on. */
  private page(type: RecordedEventType): CapturedEvent {
    return {
      type,
      timestamp: new Date(this.now()).toISOString(),
      url: this.window.location.href,
      title: this.window.document.title,
      viewport: { width: this.window.innerWidth, height: this.window.innerHeight },
      devicePixelRatio: this.window.devicePixelRatio || 1,
    };
  }
}

/**
 * CAP-26: the key, as the server takes it: a letter (as the keyboard layout names it, else the key's position) or digit
 * in upper case, a punctuation key, or a named key. Undefined for anything else.
 */
export function keyName(event: KeyboardEvent): string | undefined {
  const { key, code } = event;
  if (/^Key[A-Z]$/.test(code)) {
    // Option and a letter types another character on a Mac, and other alphabets have other letters: then the
    // position on the keyboard says which shortcut it is, as it does for the browser.
    return /^[a-z]$/i.test(key) ? key.toUpperCase() : code.slice(3);
  }

  if (/^(Digit|Numpad)[0-9]$/.test(code)) {
    return code.at(-1);
  }

  if (NAMED_KEYS.has(key)) {
    return key;
  }

  return PUNCTUATION[code];
}

/** The operating system, which names some keys differently (Cmd and Option on a Mac). */
function platform(window: Window): string | undefined {
  const navigator = window.navigator as Navigator & { userAgentData?: { platform?: string } };
  const name = navigator.userAgentData?.platform || navigator.platform || '';
  if (/mac/i.test(name)) {
    return 'mac';
  }

  if (/win/i.test(name)) {
    return 'windows';
  }

  if (/cros|chrome os/i.test(name)) {
    return 'chromeos';
  }

  return /linux/i.test(name) ? 'linux' : undefined;
}

/** The form an element belongs to (a button or field), if any. */
function formOf(element: Element): HTMLFormElement | null {
  if (element instanceof HTMLButtonElement || element instanceof HTMLInputElement) {
    return element.form;
  }

  return element.closest('form');
}

function readValue(element: Element): string {
  if (element instanceof HTMLInputElement || element instanceof HTMLTextAreaElement) {
    return element.value;
  }

  return (element as HTMLElement).innerText ?? element.textContent ?? '';
}
