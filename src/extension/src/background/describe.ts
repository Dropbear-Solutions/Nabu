import type { CapturedEvent, KeyCombination } from '../shared/protocol';

/** A short summary of the last captured step for the popup. Never shows typed values. */
export function describeAction(event: CapturedEvent | undefined): string | undefined {
  if (!event) {
    return undefined;
  }

  const label = event.target?.label ?? event.target?.text;
  const quoted = label ? ` “${label.length > 40 ? `${label.slice(0, 39)}…` : label}”` : '';
  switch (event.type) {
    case 'click':
      return `Click${quoted}`;
    case 'doubleClick':
      return `Double-click${quoted}`;
    case 'input':
      return event.masked ? `Enter password in${quoted || ' a field'}` : `Type in${quoted || ' a field'}`;
    case 'select':
      return event.option ? `Select “${event.option}”` : `Choose from${quoted}`;
    case 'check':
      return `${event.checked ? 'Check' : 'Uncheck'}${quoted}`;
    case 'navigate':
      return `Go to ${pageName(event) ?? 'a page'}`;
    case 'keyPress':
      return event.keys ? `Press ${keyName(event.keys, event.platform)}${event.submits ? ' to submit' : ''}` : 'Press a key';
    case 'switchTab':
      return `Switch to ${pageName(event) ?? 'another tab'}`;
    case 'screenshot':
      return `Screenshot of ${pageName(event) ?? 'the page'}`;
  }
}

/** CAP-26: a key combination as people write it, as the server does: "Ctrl+S"; on a Mac "Cmd+S" and "Option+Left". */
export function keyName(keys: KeyCombination, platform: string | undefined): string {
  const mac = platform === 'mac';
  const names: Record<string, string> = { Escape: 'Esc', ArrowUp: 'Up', ArrowDown: 'Down', ArrowLeft: 'Left', ArrowRight: 'Right', PageUp: 'Page Up', PageDown: 'Page Down' };
  return [
    keys.ctrl ? 'Ctrl' : undefined,
    keys.alt ? (mac ? 'Option' : 'Alt') : undefined,
    keys.shift ? 'Shift' : undefined,
    keys.meta ? (mac ? 'Cmd' : platform === 'windows' ? 'Win' : 'Meta') : undefined,
    names[keys.key] ?? keys.key,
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
