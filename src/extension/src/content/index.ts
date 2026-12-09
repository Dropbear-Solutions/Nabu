import '../shared/browser';
import type { ConcealReply, ContentConfig, FrameHelloReply, MeasureReply, Message } from '../shared/protocol';
import { measure } from './measure';
import { Overlay } from './overlay';
import { ContentRecorder } from './recorder';

/**
 * Runs only while recording (never declared in the manifest). Plain DOM code, no libraries, so it adds nothing to the
 * page. It reports what the person does, and shows the countdown and the recording indicator (CAP-13), which it hides
 * whenever the service worker is about to take a screenshot.
 *
 * CAP-14: it runs in every frame of the tab that shows a page Nabu may record; only the top frame shows the
 * countdown and the indicator. PRV-04 and PRV-05: before a screenshot, every frame says what in it must be blurred,
 * and where the frames it embeds are.
 *
 * It arrives in two ways. The service worker injects it into the frames of a recorded tab, having set its settings
 * first. And while a recording runs, the browser loads it into every frame as the frame's document starts (ADR 0076: a
 * content script registered for all frames, with match_origin_as_fallback, so a frame that loads later or shows a
 * blob:, data: or about: page is not missed); then it has no settings yet, asks the service worker whether its frame
 * is being recorded, and does nothing else if it is not.
 */
declare global {
  // eslint-disable-next-line no-var
  var __nabuRecorder: ContentRecorder | undefined;
  /** ADR 0047: set by the service worker before this script runs, and again when the rules change while recording. */
  // eslint-disable-next-line no-var
  var __nabuConfig: ContentConfig | undefined;
  /** ADR 0076: this frame's id, which it says to its parent (CAP-14). */
  // eslint-disable-next-line no-var
  var __nabuFrameId: number | undefined;
  /** ADR 0076: the question to the service worker is on its way. */
  // eslint-disable-next-line no-var
  var __nabuAsking: boolean | undefined;
}

/** CAP-14: says this frame's id to the frame around it, which then knows which frame element shows it. */
function announce(): void {
  const id = globalThis.__nabuFrameId;
  if (window.parent !== window && typeof id === 'number' && id > 0) {
    window.parent.postMessage({ __nabuFrame: id }, '*');
  }
}

function startRecorder(): void {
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

  // CAP-14: which frame a frame element shows. Firefox's content scripts have runtime.getFrameId; Chrome's do not, so
  // each frame the recorder runs in says its id to its parent when it starts (and when its parent asks), and the
  // frame element whose window sent it is that frame.
  const runtime = chrome.runtime as typeof chrome.runtime & { getFrameId?: (target: Element) => number };
  const announced = new WeakMap<object, number>();
  const onFrameMessage = (event: MessageEvent): void => {
    const data = event.data as { __nabuFrame?: unknown; __nabuWho?: unknown } | null;
    const id = data?.__nabuFrame;
    if (typeof id === 'number' && Number.isInteger(id) && id > 0 && event.source && typeof event.source === 'object') {
      announced.set(event.source, id);
      // Pages expect their own messages only.
      event.stopImmediatePropagation();
    } else if (data?.__nabuWho === true && event.source === window.parent && window.parent !== window) {
      // The frame around this one started after this one did: say who this frame is again.
      event.stopImmediatePropagation();
      announce();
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

  const recorder = new ContentRecorder(window, post, () => Date.now(), true, {
    owns: (target) => overlay?.owns(target) ?? false,
    beforeScreenshot: () => overlay?.concealBriefly(),
    frameIdOf,
  }, () => globalThis.__nabuConfig ?? { selectors: [] });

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
    window.removeEventListener('message', onFrameMessage, { capture: true });
    globalThis.__nabuRecorder = undefined;
  }

  recorder.attach();
  globalThis.__nabuRecorder = recorder;
  chrome.runtime.onMessage.addListener(listener);
  window.addEventListener('message', onFrameMessage, { capture: true });
  announce();
  // CAP-14: frames that started before this one said who they are to nobody; ask them again.
  for (const frame of Array.from(document.querySelectorAll('iframe, frame'))) {
    (frame as HTMLIFrameElement).contentWindow?.postMessage({ __nabuWho: true }, '*');
  }
}

if (!globalThis.__nabuRecorder) {
  if (globalThis.__nabuConfig) {
    startRecorder();
  } else if (!globalThis.__nabuAsking) {
    // ADR 0076: loaded by the browser as the frame's document starts. Is this frame being recorded?
    globalThis.__nabuAsking = true;
    const asked: Message = { kind: 'nabu/frame-hello' };
    Promise.resolve()
      .then(() => chrome.runtime.sendMessage(asked) as Promise<FrameHelloReply | undefined>)
      .then((reply) => {
        globalThis.__nabuAsking = false;
        if (reply?.record && !globalThis.__nabuRecorder) {
          globalThis.__nabuConfig = reply.config;
          globalThis.__nabuFrameId = reply.frameId;
          startRecorder();
        }
      }, () => {
        globalThis.__nabuAsking = false;
      });
  }
}
