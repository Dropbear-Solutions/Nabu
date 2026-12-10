import { LocalisedError, msg, t, words } from './i18n';
import type { CommandMessage, Reply, Status } from './protocol';

/**
 * Sends a command to the service worker from the popup, the options page or the side panel. A failure throws an error
 * in the browser's language (L10N-01): the page puts the error's wording into words itself, and falls back to the
 * words the background used (an error of the browser's own comes as those words only).
 */
export async function send<T = undefined>(message: CommandMessage): Promise<T> {
  const reply = (await chrome.runtime.sendMessage(message)) as Reply<T> | undefined;
  if (!reply) {
    throw new Error(t('errorNoAnswer'));
  }

  if (!reply.ok) {
    throw new Error(reply.wording === undefined ? reply.error : words(reply.wording, reply.error));
  }

  return reply.value;
}

/**
 * The service worker's answer to a command that failed. L10N-01: an error of the extension's own (RecorderError,
 * SignInError, ApiError and the others) sends its wording, which the page puts into words (see {@link send}); an error
 * of the browser's own sends its words as they are.
 */
export function failure(error: unknown): Reply<never> {
  if (error instanceof LocalisedError) {
    return { ok: false, error: error.message, wording: error.wording };
  }

  if (error instanceof Error && error.message) {
    return { ok: false, error: error.message };
  }

  const wording = msg('errorSomethingWentWrong');
  return { ok: false, error: words(wording), wording };
}

export const getStatus = (): Promise<Status> => send<Status>({ kind: 'nabu/status' });

// The host access asked for once, before the first recording (CAP-25). It must be <all_urls>: Chrome only lets
// captureVisibleTab use host access in that form (the http://*/* and https://*/* patterns are refused), and the
// recording follows the process from site to site, where a click's activeTab grant would not.
export const ALL_SITES = ['<all_urls>'];

export function element<T extends HTMLElement = HTMLElement>(id: string): T {
  const found = document.getElementById(id);
  if (!found) {
    // A mistake in the page's code, never shown to a person.
    throw new Error(`Missing element #${id}`);
  }

  return found as T;
}

export function show(id: string, visible: boolean): void {
  element(id).classList.toggle('d-none', !visible);
}
