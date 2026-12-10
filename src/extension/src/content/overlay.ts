import { t } from '../shared/i18n';
import type { IndicatorMessage, OverlayActionMessage } from '../shared/protocol';

export type OverlayAction = OverlayActionMessage['action'];

/** The host element's own style: inline and !important, so no style sheet of the page can change or hide it. */
const HOST_STYLE = [
  'all: initial',
  'position: fixed',
  'inset: 0',
  'z-index: 2147483647',
  'pointer-events: none',
  'display: block',
  'contain: strict',
].map((rule) => `${rule} !important`).join('; ');

const STYLE = `
:host { all: initial; }
* { box-sizing: border-box; font-family: system-ui, -apple-system, "Segoe UI", Roboto, sans-serif; }
.backdrop { position: fixed; inset: 0; display: flex; align-items: center; justify-content: center; background: rgba(33, 37, 41, 0.35); }
.count { display: flex; flex-direction: column; align-items: center; gap: 12px; padding: 24px 32px; border-radius: 16px; background: #212529; color: #fff; box-shadow: 0 8px 24px rgba(0, 0, 0, 0.3); }
.number { font-size: 72px; font-weight: 700; line-height: 1; font-variant-numeric: tabular-nums; }
.hint { font-size: 14px; color: #dee2e6; }
.indicator { position: fixed; right: 16px; bottom: 16px; display: flex; align-items: center; gap: 8px; padding: 6px 6px 6px 12px; border-radius: 999px; background: #212529; color: #fff; font-size: 13px; line-height: 20px; box-shadow: 0 4px 12px rgba(0, 0, 0, 0.3); pointer-events: auto; user-select: none; cursor: move; touch-action: none; }
.dot { width: 10px; height: 10px; border-radius: 50%; background: #dc3545; animation: pulse 1.6s ease-in-out infinite; }
.paused .dot { background: #adb5bd; animation: none; }
.steps { color: #adb5bd; }
button { all: unset; cursor: pointer; padding: 2px 10px; border-radius: 999px; background: #495057; color: #fff; font-size: 12px; line-height: 20px; }
button:hover { background: #6c757d; }
button:focus-visible { outline: 2px solid #86b7fe; outline-offset: 1px; }
button.stop { background: #dc3545; }
button.stop:hover { background: #bb2d3b; }
@keyframes pulse { 50% { opacity: 0.35; } }
@media (prefers-reduced-motion: reduce) { .dot { animation: none; } }
`;

/**
 * CAP-13: what Nabu shows in a recorded page: a 3-2-1 countdown before recording starts (Esc cancels it) and a small
 * recording indicator with Pause or Resume and Stop, which can be dragged out of the way. Both live in a closed shadow
 * root on a host whose style is inline and !important, so the page can neither read nor restyle them; the recorder
 * ignores events on them. Before every screenshot the service worker asks for them to be hidden
 * ({@link Overlay.conceal}) and waits until a frame without them has been painted, so they never appear in one.
 *
 * L10N-01: their text is the extension's messages (chrome.i18n works in content scripts in every browser).
 */
export class Overlay {
  private host: HTMLElement | undefined;
  private root: ShadowRoot | undefined;
  private observer: MutationObserver | undefined;
  private shown: IndicatorMessage['phase'] = 'none';
  private countdownTimer: ReturnType<typeof setInterval> | undefined;
  private holds = 0;
  /** Resolves once a frame without the overlay has been painted, while it is hidden. */
  private hiddenPainted: Promise<void> | undefined;
  private readonly onKeyDown = (event: KeyboardEvent): void => {
    if (this.shown === 'countdown' && event.key === 'Escape' && (event.isTrusted || !this.trustedOnly)) {
      event.preventDefault();
      event.stopImmediatePropagation();
      this.show({ kind: 'nabu/indicator', phase: 'none' });
      this.act('cancel-countdown');
    }
  };

  /**
   * @param trustedOnly ignore events a page script dispatched itself (only tests turn this off).
   */
  constructor(
    private readonly window: Window,
    private readonly act: (action: OverlayAction) => void,
    private readonly trustedOnly = true,
  ) {}

  /** Whether an event happened on the overlay: events in a closed shadow root reach the page as its host. */
  owns(target: EventTarget | null): boolean {
    return this.host !== undefined && target === this.host;
  }

  /** Shows the countdown, the indicator, or nothing. */
  show(message: IndicatorMessage): void {
    clearInterval(this.countdownTimer);
    this.countdownTimer = undefined;
    this.window.removeEventListener('keydown', this.onKeyDown, { capture: true });
    this.shown = message.phase;
    if (message.phase === 'none') {
      this.remove();
      return;
    }

    const root = this.ensureRoot();
    if (message.phase === 'countdown') {
      this.renderCountdown(root, Math.max(1, Math.round(message.seconds ?? 3)));
      this.window.addEventListener('keydown', this.onKeyDown, { capture: true });
    } else {
      this.renderIndicator(root, message.phase, message.steps ?? 0);
    }
  }

  /**
   * Hides everything Nabu shows; resolves once a frame without it has been painted (at once when nothing is shown or
   * the page is not visible). Each call is a hold that {@link reveal} releases: it shows again when none is left.
   */
  conceal(): Promise<void> {
    this.holds += 1;
    const host = this.host;
    if (!host?.isConnected || this.window.document.visibilityState === 'hidden') {
      this.setVisible(false);
      return Promise.resolve();
    }

    if (!this.hiddenPainted) {
      this.setVisible(false);
      this.hiddenPainted = afterNextPaint(this.window);
    }

    return this.hiddenPainted;
  }

  /** Releases one {@link conceal}. */
  reveal(): void {
    this.holds = Math.max(0, this.holds - 1);
    if (this.holds === 0) {
      this.hiddenPainted = undefined;
      this.setVisible(true);
    }
  }

  /** Hides the overlay for a moment, ahead of the screenshot the service worker is about to ask for. */
  concealBriefly(ms = 1000): void {
    void this.conceal();
    setTimeout(() => this.reveal(), ms);
  }

  /** Removes everything from the page. */
  remove(): void {
    clearInterval(this.countdownTimer);
    this.countdownTimer = undefined;
    this.window.removeEventListener('keydown', this.onKeyDown, { capture: true });
    this.observer?.disconnect();
    this.observer = undefined;
    this.host?.remove();
    this.host = undefined;
    this.root = undefined;
    this.shown = 'none';
  }

  private ensureRoot(): ShadowRoot {
    const document = this.window.document;
    if (!this.host || !this.root) {
      this.host = document.createElement('nabu-recorder-overlay');
      this.host.setAttribute('style', HOST_STYLE);
      this.root = this.host.attachShadow({ mode: 'closed' });
      this.setVisible(this.holds === 0);
    }

    if (!this.host.isConnected) {
      document.documentElement.append(this.host);
    }

    // A page that rewrites its document must not lose the indicator: put it back.
    if (!this.observer) {
      this.observer = new MutationObserver(() => {
        if (this.host && !this.host.isConnected && this.shown !== 'none') {
          document.documentElement.append(this.host);
        }
      });
      this.observer.observe(document.documentElement, { childList: true });
    }

    return this.root;
  }

  private setVisible(visible: boolean): void {
    this.host?.style.setProperty('display', visible ? 'block' : 'none', 'important');
  }

  private renderCountdown(root: ShadowRoot, seconds: number): void {
    const style = this.element('style');
    style.textContent = STYLE;
    const number = this.element('span', 'number', String(seconds));
    const box = this.element('div', 'count');
    box.setAttribute('role', 'status');
    box.setAttribute('aria-live', 'assertive');
    box.append(number, this.element('span', 'hint', t('overlayCountdownHint')));
    const backdrop = this.element('div', 'backdrop');
    backdrop.append(box);
    root.replaceChildren(style, backdrop);

    let left = seconds;
    this.countdownTimer = setInterval(() => {
      left -= 1;
      if (left >= 1) {
        number.textContent = String(left);
      } else if (left <= -3) {
        // The service worker should have started recording by now; do not cover the page any longer.
        this.show({ kind: 'nabu/indicator', phase: 'none' });
      }
    }, 1000);
  }

  private renderIndicator(root: ShadowRoot, phase: 'recording' | 'paused', steps: number): void {
    const style = this.element('style');
    style.textContent = STYLE;
    const paused = phase === 'paused';
    const indicator = this.element('div', paused ? 'indicator paused' : 'indicator');
    indicator.setAttribute('role', 'status');
    indicator.setAttribute('aria-label', paused ? t('overlayPausedLabel') : t('overlayRecordingLabel'));
    const toggle = this.button(paused ? t('resume') : t('pause'), paused ? 'resume' : 'pause', 'toggle');
    const stop = this.button(t('stop'), 'stop', 'stop');
    stop.title = t('stopAndUpload');
    indicator.append(
      this.element('span', 'dot'),
      this.element('span', 'label', paused ? t('statePaused') : t('stateRecording')),
      this.element('span', 'steps', steps === 1 ? t('oneStep') : t('manySteps', steps)),
      toggle,
      stop,
    );
    const previous = root.querySelector<HTMLElement>('.indicator');
    if (previous?.style.left) {
      indicator.style.left = previous.style.left;
      indicator.style.top = previous.style.top;
      indicator.style.right = 'auto';
      indicator.style.bottom = 'auto';
    }

    this.draggable(indicator);
    root.replaceChildren(style, indicator);
  }

  private button(text: string, action: OverlayAction, name: string): HTMLButtonElement {
    const button = this.element('button', name, text) as HTMLButtonElement;
    button.type = 'button';
    button.addEventListener('click', (event) => {
      if (event.isTrusted || !this.trustedOnly) {
        this.act(action);
      }
    });
    return button;
  }

  /** The indicator can be dragged away from whatever it covers. */
  private draggable(indicator: HTMLElement): void {
    indicator.addEventListener('pointerdown', (start) => {
      if (start.button !== 0 || (start.target as Element).closest?.('button')) {
        return;
      }

      const box = indicator.getBoundingClientRect();
      const dx = start.clientX - box.left;
      const dy = start.clientY - box.top;
      indicator.setPointerCapture?.(start.pointerId);
      const move = (event: PointerEvent): void => {
        const left = Math.min(Math.max(0, event.clientX - dx), this.window.innerWidth - box.width);
        const top = Math.min(Math.max(0, event.clientY - dy), this.window.innerHeight - box.height);
        Object.assign(indicator.style, { left: `${left}px`, top: `${top}px`, right: 'auto', bottom: 'auto' });
      };
      const end = (): void => {
        indicator.removeEventListener('pointermove', move);
        indicator.removeEventListener('pointerup', end);
        indicator.removeEventListener('pointercancel', end);
      };
      indicator.addEventListener('pointermove', move);
      indicator.addEventListener('pointerup', end);
      indicator.addEventListener('pointercancel', end);
    });
  }

  private element(tag: string, className?: string, text?: string): HTMLElement {
    const element = this.window.document.createElement(tag);
    if (className) {
      element.className = className;
    }

    if (text !== undefined) {
      element.textContent = text;
    }

    return element;
  }
}

/**
 * Resolves after the next frame has been painted: the first animation frame callback runs before the frame with the
 * change is painted, the second before the one after it. Nothing waits for a hidden page, which paints nothing.
 */
function afterNextPaint(window: Window): Promise<void> {
  return new Promise((resolve) => {
    if (window.document.visibilityState === 'hidden') {
      resolve();
      return;
    }

    window.requestAnimationFrame(() => window.requestAnimationFrame(() => resolve()));
  });
}
