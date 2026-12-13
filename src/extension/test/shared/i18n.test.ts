import { readFileSync, readdirSync, statSync } from 'node:fs';
import { join } from 'node:path';
import { afterEach, describe as group, expect, it } from 'vitest';
import { localise, t, useMessages } from '../../src/shared/i18n';
import { getMessage, messages } from '../helpers';

/**
 * ADR 0049: the extension's text goes through the browser's i18n (public/_locales/en/messages.json). Every key the code
 * or a page names has an English message, and every message is used, so nothing is left untranslatable or forgotten.
 */
const root = join(__dirname, '..', '..');

function files(folder: string): string[] {
  return readdirSync(folder).flatMap((name) => {
    const path = join(folder, name);
    return statSync(path).isDirectory() ? files(path) : [path];
  });
}

afterEach(() => useMessages(undefined));

group('messages (ADR 0049)', () => {
  const sources = files(join(root, 'src')).filter((path) => /\.(ts|html)$/.test(path));
  const used = new Set<string>();
  for (const path of sources) {
    const text = readFileSync(path, 'utf8');
    for (const match of text.matchAll(/\b(?:t|msg)\('([A-Za-z0-9_]+)'/g)) {
      used.add(match[1]!);
    }

    for (const match of text.matchAll(/data-i18n(?:-[a-z-]+)?="([A-Za-z0-9_]+)"/g)) {
      used.add(match[1]!);
    }
  }

  const build = readFileSync(join(root, 'scripts', 'build.mjs'), 'utf8');
  for (const match of build.matchAll(/__MSG_([A-Za-z0-9_]+)__/g)) {
    used.add(match[1]!);
  }

  it('has an English message for every key the extension uses', () => {
    expect([...used].filter((key) => !(key in messages))).toEqual([]);
  });

  it('uses every message it has', () => {
    expect(Object.keys(messages).filter((key) => !used.has(key))).toEqual([]);
  });

  it('names placeholders the way every browser reads them', () => {
    for (const [key, entry] of Object.entries(messages)) {
      for (const name of entry.message.matchAll(/\$([A-Za-z0-9_]+)\$/g)) {
        expect(entry.placeholders?.[name[1]!.toLowerCase()], key).toBeDefined();
      }
    }
  });
});

group('t and localise', () => {
  it('fills in placeholders, and shows the key of a message that does not exist', () => {
    useMessages(getMessage);
    expect(t('connected', 'https://nabu.example.com')).toBe('Connected to https://nabu.example.com. Now sign in.');
    expect(t('accountLine', 'Ada', 'Acme', 'nabu.example.com')).toBe('Ada · Acme on nabu.example.com');
    expect(t('noSuchMessage')).toBe('noSuchMessage');
  });

  it('puts messages into a page’s text and attributes', () => {
    useMessages(getMessage);
    document.body.innerHTML = '<h1 data-i18n="sidePanelTitle">x</h1><input data-i18n-placeholder="searchPlaceholder" data-i18n-aria-label="searchLabel">';
    localise(document.body);
    expect(document.querySelector('h1')!.textContent).toBe('Nabu guides');
    expect(document.querySelector('input')!.getAttribute('placeholder')).toBe('Search guides');
    expect(document.querySelector('input')!.getAttribute('aria-label')).toBe('Search the library');
  });
});
