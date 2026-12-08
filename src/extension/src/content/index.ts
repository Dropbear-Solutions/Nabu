import '../shared/browser';
import type { ConcealReply, ContentConfig, MeasureReply, Message } from '../shared/protocol';
import { measure } from './measure';
import { Overlay } from './overlay';
import { ContentRecorder } from './recorder';

/**
 * Injected into recorded tabs only while recording (never declared in the manifest). Plain DOM code, no libraries, so
 * it adds nothing to the page. It reports what the person does, and shows the countdown and the recording indicator
 * (CAP-13), which it hides whenever the service worker is about to take a screenshot.
 *
 * CAP-14: it runs in every frame of the tab that shows a page Nabu may record; only the top frame shows the
 * countdown and the indicator. PRV-04 and PRV-05: before a screenshot, every frame says what in it must be blurred,
 * and where the frames it embeds are.
 */
declare global {
  // eslint-disable-next-line no-var
  var __nabuRecorder: ContentRecorder | undefined;
  /** ADR 0047: set by the service worker before this script runs, and again when the rules change while recording. */
  // eslint-disable-next-line no-var
  var __nabuConfig: ContentConfig | undefined;
}

if (!globalThis.__nabuRecorder) {
  const post = (message: Message): void => {
    try {
      void chrome.runtime.sendMessage(message).catch(() => undefined);
    } catch {
      // The extension was reloaded or removed: stop listening.
      stop();
    }
  };

  const top = window === window.top;
  const overlay = top ? new Overlay(window, (action) => post({ kind: 'nabu/overlay-action', action })) : undefined;
  const recorder = new ContentRecorder(window, post, () => Date.now(), true, {
    owns: (target) => overlay?.owns(target) ?? false,
    beforeScreenshot: () => overlay?.concealBriefly(),
  }, () => globalThis.__nabuConfig ?? { selectors: [] });

  // CAP-14: which frame a frame element shows. Firefox's content scripts have runtime.getFrameId; Chrome's do not, so
  // each frame the recorder runs in says its id to its parent when it is injected (see injectInto), and the frame
  // element whose window sent it is that frame.
  const runtime = chrome.runtime as typeof chrome.runtime & { getFrameId?: (target: Element) => number };
  const announced = new WeakMap<object, number>();
  const onAnnouncement = (event: MessageEvent): void => {
    const id = (event.data as { __nabuFrame?: unknown } | null)?.__nabuFrame;
    if (typeof id === 'number' && Number.isInteger(id) && id > 0 && event.source && typeof event.source === 'object') {
      announced.set(event.source, id);
      // Pages expect their own messages only.
      event.stopImmediatePropagation();
    }
  };
  const frameIdOf = (element: Element): number | undefined => {
    try {
      const id = runtime.getFrameId?.(element);
      if (typeof id === 'number' && id >= 0) {
        return id;
      }
    } catch {
      // A frame that has not loaded yet has no id.
    }

    const view = (element as HTMLIFrameElement).contentWindow;
    return view ? announced.get(view) : undefined;
  };

  const listener = (message: Message, _sender: chrome.runtime.MessageSender, sendResponse: (reply: ConcealReply | MeasureReply) => void): boolean => {
    switch (message.kind) {
      case 'nabu/detach':
        stop();
        return false;
      case 'nabu/indicator':
        overlay?.show(message);
        return false;
      case 'nabu/conceal':
        if (!overlay) {
          return false;
        }

        void overlay.conceal().then(() => sendResponse({ concealed: true }));
        return true;
      case 'nabu/reveal':
        overlay?.reveal();
        return false;
      case 'nabu/measure':
        sendResponse(measure(window, message, { frameIdOf, isSecret: (element) => recorder.isSecret(element) }));
        return false;
      default:
        return false;
    }
  };

  function stop(): void {
    recorder.detach();
    overlay?.remove();
    chrome.runtime.onMessage.removeListener(listener);
    window.removeEventListener('message', onAnnouncement, { capture: true });
    globalThis.__nabuRecorder = undefined;
  }

  recorder.attach();
  globalThis.__nabuRecorder = recorder;
  chrome.runtime.onMessage.addListener(listener);
  window.addEventListener('message', onAnnouncement, { capture: true });
}
