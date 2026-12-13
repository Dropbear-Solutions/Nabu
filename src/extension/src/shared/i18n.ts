/**
 * The extension's text in the browser's language (ADR 0049): the WebExtension i18n of Chrome, Edge and Firefox, with
 * the messages in public/_locales/{language}/messages.json and English as the default. In the extension's pages, an
 * element whose `data-i18n` attribute names a message gets it as its text, and one whose `data-i18n-placeholder`,
 * `data-i18n-aria-label` or `data-i18n-title` does gets it as that attribute.
 *
 * L10N-01: text the background makes for a page (an error, the last step, why an upload failed) crosses as a
 * {@link Wording}, the message's key and substitutions, and the page puts it into words with {@link words}.
 */

type GetMessage = (key: string, substitutions?: string | string[]) => string;

let lookup: GetMessage | undefined;

/** For tests: where messages come from (the browser's chrome.i18n.getMessage otherwise). */
export function useMessages(getMessage: GetMessage | undefined): void {
  lookup = getMessage;
}

/** The message for `key` with its placeholders filled in; empty when there is no such message. */
function find(key: string, substitutions: string[]): string {
  const getMessage = lookup ?? (typeof chrome !== 'undefined' ? chrome.i18n?.getMessage?.bind(chrome.i18n) : undefined);
  return getMessage?.(key, substitutions) || '';
}

/** The message for `key` with its placeholders filled in; the key itself when there is no such message. */
export function t(key: string, ...substitutions: (string | number)[]): string {
  return find(key, substitutions.map(String)) || key;
}

/**
 * Words for a person that the background hands to a page or keeps with a recording: one of the extension's messages,
 * named by its key with its substitutions, put into words where it is shown; or a string, words that came from
 * elsewhere (the server's own answer, the browser's own error), shown as they are.
 */
export type Wording = string | { key: string; substitutions?: string[] };

/** The wording of one of the extension's messages, to be put into words where it is shown (see {@link words}). */
export function msg(key: string, ...substitutions: (string | number)[]): Wording {
  return substitutions.length > 0 ? { key, substitutions: substitutions.map(String) } : { key };
}

/**
 * Puts a wording into words in the browser's language (a message the language lacks is in English, the default
 * locale). `fallback`, the words the background put it in, stands in for a message this page does not know.
 */
export function words(wording: Wording, fallback?: string): string {
  if (typeof wording === 'string') {
    return wording;
  }

  return find(wording.key, wording.substitutions ?? []) || fallback || wording.key;
}

/**
 * An error a person reads (L10N-01): its wording crosses to the page that shows it (see shared/messaging.ts), which
 * puts it into words there. Its message is the same words where it was thrown, for logs and tests.
 */
export class LocalisedError extends Error {
  constructor(readonly wording: Wording) {
    super(words(wording));
  }
}

/** Fills in every element of `root` that names a message, and the page's language. */
export function localise(root: Document | Element): void {
  const elements = root.querySelectorAll<HTMLElement>('[data-i18n], [data-i18n-placeholder], [data-i18n-aria-label], [data-i18n-title]');
  for (const element of Array.from(elements)) {
    const text = element.dataset['i18n'];
    if (text) {
      element.textContent = t(text);
    }

    for (const attribute of ['placeholder', 'aria-label', 'title']) {
      const key = element.getAttribute(`data-i18n-${attribute}`);
      if (key) {
        element.setAttribute(attribute, t(key));
      }
    }
  }

  if (root instanceof Document) {
    const language = t('@@ui_locale');
    if (language !== '@@ui_locale') {
      root.documentElement.lang = language.replace('_', '-');
    }
  }
}
