/**
 * The extension's text in the browser's language (ADR 0049): the WebExtension i18n of Chrome, Edge and Firefox, with
 * the messages in public/_locales/{language}/messages.json and English as the default. In the extension's pages, an
 * element whose `data-i18n` attribute names a message gets it as its text, and one whose `data-i18n-placeholder`,
 * `data-i18n-aria-label` or `data-i18n-title` does gets it as that attribute.
 */

type GetMessage = (key: string, substitutions?: string | string[]) => string;

let lookup: GetMessage | undefined;

/** For tests: where messages come from (the browser's chrome.i18n.getMessage otherwise). */
export function useMessages(getMessage: GetMessage | undefined): void {
  lookup = getMessage;
}

/** The message for `key` with its placeholders filled in; the key itself when there is no such message. */
export function t(key: string, ...substitutions: (string | number)[]): string {
  const getMessage = lookup ?? (typeof chrome !== 'undefined' ? chrome.i18n?.getMessage?.bind(chrome.i18n) : undefined);
  const text = getMessage?.(key, substitutions.map(String));
  return text || key;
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
