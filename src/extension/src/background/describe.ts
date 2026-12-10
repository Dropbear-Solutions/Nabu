import { msg, t, type Wording } from '../shared/i18n';
import type { CapturedEvent, KeyCombination } from '../shared/protocol';

/**
 * A short summary of the last captured step for the popup. Never shows typed values. L10N-01: one message per sentence,
 * with and without the element's name, which the popup puts into words.
 */
export function describeAction(event: CapturedEvent | undefined): Wording | undefined {
  if (!event) {
    return undefined;
  }

  const label = event.target?.label ?? event.target?.text;
  const name = label ? (label.length > 40 ? `${label.slice(0, 39)}…` : label) : undefined;
  const page = pageName(event);
  switch (event.type) {
    case 'click':
      return name ? msg('lastClickOn', name) : msg('lastClick');
    case 'doubleClick':
      return name ? msg('lastDoubleClickOn', name) : msg('lastDoubleClick');
    case 'input':
      if (event.masked) {
        return name ? msg('lastPasswordIn', name) : msg('lastPasswordInField');
      }

      return name ? msg('lastTypeIn', name) : msg('lastTypeInField');
    case 'select':
      if (event.option) {
        return msg('lastSelect', event.option);
      }

      return name ? msg('lastChooseFromIn', name) : msg('lastChooseFrom');
    case 'check':
      if (event.checked) {
        return name ? msg('lastCheckOn', name) : msg('lastCheck');
      }

      return name ? msg('lastUncheckOn', name) : msg('lastUncheck');
    case 'navigate':
      return page ? msg('lastGoTo', page) : msg('lastGoToPage');
    case 'keyPress':
      if (!event.keys) {
        return msg('lastPressKey');
      }

      return event.submits ? msg('lastPressToSubmit', keyName(event.keys, event.platform)) : msg('lastPress', keyName(event.keys, event.platform));
    case 'switchTab':
      return page ? msg('lastSwitchTo', page) : msg('lastSwitchToTab');
    case 'screenshot':
      return page ? msg('lastScreenshotOf', page) : msg('lastScreenshotOfPage');
  }
}

/**
 * The names of keys that are words, in the browser's language (L10N-01, as the server's step text does): the
 * modifiers and the named keys. Letters, digits, punctuation and F1 to F12 are written as they are.
 */
const KEY_NAMES: Record<string, () => string> = {
  Escape: () => t('keyEsc'),
  ArrowUp: () => t('keyUp'),
  ArrowDown: () => t('keyDown'),
  ArrowLeft: () => t('keyLeft'),
  ArrowRight: () => t('keyRight'),
  PageUp: () => t('keyPageUp'),
  PageDown: () => t('keyPageDown'),
  Enter: () => t('keyEnter'),
  Tab: () => t('keyTab'),
  Backspace: () => t('keyBackspace'),
  Delete: () => t('keyDelete'),
  Insert: () => t('keyInsert'),
  Home: () => t('keyHome'),
  End: () => t('keyEnd'),
};

/** CAP-26: a key combination as people write it, as the server does: "Ctrl+S"; on a Mac "Cmd+S" and "Option+Left". */
export function keyName(keys: KeyCombination, platform: string | undefined): string {
  const mac = platform === 'mac';
  return [
    keys.ctrl ? t('keyCtrl') : undefined,
    keys.alt ? (mac ? t('keyOption') : t('keyAlt')) : undefined,
    keys.shift ? t('keyShift') : undefined,
    keys.meta ? (mac ? t('keyCmd') : platform === 'windows' ? t('keyWin') : t('keyMeta')) : undefined,
    KEY_NAMES[keys.key]?.() ?? keys.key,
  ].filter((part) => part !== undefined).join('+');
}

function pageName(event: CapturedEvent): string | undefined {
  const title = event.title?.trim();
  if (title) {
    return title.length > 40 ? `${title.slice(0, 39)}…` : title;
  }

  try {
    return new URL(event.url ?? '').host || undefined;
  } catch {
    return undefined;
  }
}
