import '../shared/browser';
import { EXTENSION_SOURCE, PAGE_SOURCE, type BridgeResultMessage, type ExtensionToPage, type Message, type Reply } from '../shared/protocol';

/**
 * EDT-10 (ADR 0076): the bridge between the pages of the person's Nabu server and the extension. It runs only in the
 * top page of the servers the extension knows (the service worker registers it for them alone), in the extension's
 * own isolated world, so the page cannot reach the extension's APIs; it passes on two questions and their answers:
 *
 * - `hello`: whether the extension is here and signed in to this server (also said once when the page loads);
 * - `capture`: "Capture for step N" was clicked. Only a message from the page's own window and origin, sent while the
 *   page has a click's user activation, goes on; the service worker then lets the person choose a tab in a window of
 *   the extension's own, and sends the screenshot back here, to be handed to the page.
 */
declare global {
  var __nabuBridge: boolean | undefined;
}

/** A request id as the editor makes them. */
const REQUEST_ID = /^[A-Za-z0-9-]{1,64}$/;

export function startBridge(window: Window, runtime: Pick<typeof chrome.runtime, 'sendMessage' | 'onMessage'>): void {
  const origin = window.location.origin;
  const post = (message: ExtensionToPage): void => window.postMessage(message, origin);

  async function announce(): Promise<void> {
    const reply = await (runtime.sendMessage({ kind: 'nabu/bridge-hello' } satisfies Message) as Promise<Reply<{ signedIn: boolean }> | undefined>).catch(() => undefined);
    post({ source: EXTENSION_SOURCE, type: 'ready', signedIn: reply?.ok === true && reply.value.signedIn === true });
  }

  async function capture(requestId: string, workspaceId: string, step: number): Promise<void> {
    const reply = await (runtime.sendMessage({ kind: 'nabu/bridge-capture', requestId, workspaceId, step } satisfies Message) as Promise<Reply<unknown> | undefined>).catch(() => undefined);
    if (!reply?.ok) {
      post({ source: EXTENSION_SOURCE, type: 'capture-failed', requestId, reason: 'refused', ...(reply && !reply.ok ? { message: reply.error } : {}) });
    }
  }

  window.addEventListener('message', (event: MessageEvent) => {
    const data = event.data as { source?: unknown; type?: unknown; requestId?: unknown; workspaceId?: unknown; step?: unknown } | null;
    if (event.source !== window || event.origin !== origin || !data || typeof data !== 'object' || data.source !== PAGE_SOURCE) {
      return;
    }

    if (data.type === 'hello') {
      void announce();
      return;
    }

    if (data.type !== 'capture' || typeof data.requestId !== 'string' || !REQUEST_ID.test(data.requestId)) {
      return;
    }

    // An explicit click: the button was pressed a moment ago (browsers without the API rely on the chooser alone).
    const activation = (window.navigator as Navigator & { userActivation?: { isActive: boolean } }).userActivation;
    if (activation && !activation.isActive) {
      post({ source: EXTENSION_SOURCE, type: 'capture-failed', requestId: data.requestId, reason: 'refused' });
      return;
    }

    void capture(data.requestId, String(data.workspaceId ?? ''), Number(data.step));
  });

  runtime.onMessage.addListener((message: BridgeResultMessage) => {
    if (message?.kind !== 'nabu/bridge-result' || !REQUEST_ID.test(message.requestId)) {
      return false;
    }

    post(typeof message.image === 'string'
      ? { source: EXTENSION_SOURCE, type: 'captured', requestId: message.requestId, image: message.image }
      : { source: EXTENSION_SOURCE, type: 'capture-failed', requestId: message.requestId, reason: message.failed ?? 'cancelled', ...(message.message ? { message: message.message } : {}) });
    return false;
  });

  void announce();
}

if (typeof chrome !== 'undefined' && chrome.runtime?.id && !globalThis.__nabuBridge) {
  globalThis.__nabuBridge = true;
  startBridge(window, chrome.runtime);
}
