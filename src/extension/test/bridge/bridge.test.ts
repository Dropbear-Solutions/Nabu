import { afterEach, beforeEach, describe as group, expect, it, vi } from 'vitest';
import { startBridge } from '../../src/bridge/index';
import type { BridgeResultMessage, ExtensionToPage, Message } from '../../src/shared/protocol';

/**
 * EDT-10 (ADR 0076): the bridge in the Nabu server's own pages passes on only messages from the page's own window and
 * origin, sends a capture request only just after a click, and hands the service worker's answer to the page.
 */
let sent: Message[];
let posted: ExtensionToPage[];
let listener: ((message: BridgeResultMessage) => boolean) | undefined;
let answer: (message: Message) => unknown;
let active: boolean;

function fromPage(data: unknown, options: { source?: MessageEventSource | null; origin?: string } = {}): void {
  window.dispatchEvent(new MessageEvent('message', { data, source: options.source === undefined ? window : options.source, origin: options.origin ?? window.location.origin }));
}

const settle = () => new Promise((resolve) => setTimeout(resolve, 0));

beforeEach(async () => {
  sent = [];
  posted = [];
  active = true;
  answer = (message) => (message.kind === 'nabu/bridge-hello' ? { ok: true, value: { signedIn: true } } : { ok: true, value: undefined });
  vi.spyOn(window, 'postMessage').mockImplementation(((message: ExtensionToPage, origin: string) => {
    expect(origin).toBe(window.location.origin);
    posted.push(message);
  }) as typeof window.postMessage);
  Object.defineProperty(window.navigator, 'userActivation', { configurable: true, get: () => ({ isActive: active }) });
  startBridge(window, {
    sendMessage: (async (message: Message) => (sent.push(message), answer(message))) as never,
    onMessage: { addListener: (callback: never) => (listener = callback) } as never,
  });
  await settle();
});

afterEach(() => vi.restoreAllMocks());

group('the bridge (EDT-10)', () => {
  it('says once the page loads, and when asked, that the extension is here and whether it is signed in', async () => {
    expect(posted).toEqual([{ source: 'nabu-extension', type: 'ready', signedIn: true }]);
    answer = () => ({ ok: true, value: { signedIn: false } });
    fromPage({ source: 'nabu-page', type: 'hello' });
    await settle();
    expect(posted.at(-1)).toEqual({ source: 'nabu-extension', type: 'ready', signedIn: false });
  });

  it('passes a capture request on just after a click', async () => {
    fromPage({ source: 'nabu-page', type: 'capture', requestId: 'r-1', workspaceId: 'w', step: 3 });
    await settle();
    expect(sent.at(-1)).toEqual({ kind: 'nabu/bridge-capture', requestId: 'r-1', workspaceId: 'w', step: 3 });
  });

  it('ignores other windows, other origins, other senders and requests without a click', async () => {
    const before = sent.length;
    fromPage({ source: 'nabu-page', type: 'capture', requestId: 'r-1', workspaceId: 'w', step: 3 }, { source: null });
    fromPage({ source: 'nabu-page', type: 'capture', requestId: 'r-1', workspaceId: 'w', step: 3 }, { origin: 'https://evil.example' });
    fromPage({ source: 'someone', type: 'capture', requestId: 'r-1', workspaceId: 'w', step: 3 });
    fromPage({ source: 'nabu-page', type: 'capture', requestId: '<b>', workspaceId: 'w', step: 3 });
    active = false;
    fromPage({ source: 'nabu-page', type: 'capture', requestId: 'r-2', workspaceId: 'w', step: 3 });
    await settle();
    expect(sent.length).toBe(before);
    expect(posted.at(-1)).toEqual({ source: 'nabu-extension', type: 'capture-failed', requestId: 'r-2', reason: 'refused' });
  });

  it('tells the page why the extension refused', async () => {
    answer = () => ({ ok: false, error: 'Finish the recording you are making first.' });
    fromPage({ source: 'nabu-page', type: 'capture', requestId: 'r-1', workspaceId: 'w', step: 3 });
    await settle();
    expect(posted.at(-1)).toEqual({ source: 'nabu-extension', type: 'capture-failed', requestId: 'r-1', reason: 'refused', message: 'Finish the recording you are making first.' });
  });

  it('hands the screenshot, or that there is none, to the page', () => {
    listener!({ kind: 'nabu/bridge-result', requestId: 'r-1', image: 'data:image/png;base64,AAAA' });
    listener!({ kind: 'nabu/bridge-result', requestId: 'r-2', failed: 'cancelled' });
    expect(posted.slice(-2)).toEqual([
      { source: 'nabu-extension', type: 'captured', requestId: 'r-1', image: 'data:image/png;base64,AAAA' },
      { source: 'nabu-extension', type: 'capture-failed', requestId: 'r-2', reason: 'cancelled' },
    ]);
  });
});
