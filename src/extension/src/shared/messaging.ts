import type { CommandMessage, Reply, Status } from './protocol';

/** Sends a command to the service worker from the popup or options page. */
export async function send<T = undefined>(message: CommandMessage): Promise<T> {
  const reply = (await chrome.runtime.sendMessage(message)) as Reply<T> | undefined;
  if (!reply) {
    throw new Error('The extension did not answer. Reload it and try again.');
  }

  if (!reply.ok) {
    throw new Error(reply.error);
  }

  return reply.value;
}

export const getStatus = (): Promise<Status> => send<Status>({ kind: 'nabu/status' });

// The host access asked for once, before the first recording (CAP-25). It must be <all_urls>: Chrome only lets
// captureVisibleTab use host access in that form (the http://*/* and https://*/* patterns are refused), and the
// recording follows the process from site to site, where a click's activeTab grant would not.
export const ALL_SITES = ['<all_urls>'];

export function element<T extends HTMLElement = HTMLElement>(id: string): T {
  const found = document.getElementById(id);
  if (!found) {
    throw new Error(`Missing element #${id}`);
  }

  return found as T;
}

export function show(id: string, visible: boolean): void {
  element(id).classList.toggle('d-none', !visible);
}
