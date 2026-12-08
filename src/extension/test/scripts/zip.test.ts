// @vitest-environment node
import { mkdirSync, mkdtempSync, readFileSync, rmSync, utimesSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, describe as group, expect, it } from 'vitest';
import { zipDirectory } from '../../scripts/zip.mjs';

/**
 * CAP-19 (ADR 0048): the packages are reproducible. The same files give the same zip bytes, whenever and in whatever
 * order they were written: entries are sorted by name and carry a fixed date.
 */
const folders: string[] = [];

function folder(files: [string, string][], time: Date): string {
  const root = mkdtempSync(join(tmpdir(), 'nabu-zip-'));
  folders.push(root);
  for (const [name, content] of files) {
    mkdirSync(join(root, name, '..'), { recursive: true });
    writeFileSync(join(root, name), content);
    utimesSync(join(root, name), time, time);
  }

  return root;
}

afterEach(() => {
  for (const root of folders.splice(0)) {
    rmSync(root, { recursive: true, force: true });
  }
});

group('zipDirectory (CAP-19)', () => {
  it('gives the same bytes for the same files, whatever their times and the order they were written in', () => {
    const files: [string, string][] = [['manifest.json', '{"name":"Nabu"}\n'], ['popup/popup.html', '<!doctype html>'.repeat(50)], ['background.js', 'export {};\n']];
    const a = folder(files, new Date('2026-12-07T10:00:00Z'));
    const b = folder([...files].reverse(), new Date('2030-01-01T00:00:00Z'));
    zipDirectory(a, join(a, '..', `${a.split(/[\\/]/).at(-1)}.zip`));
    zipDirectory(b, join(b, '..', `${b.split(/[\\/]/).at(-1)}.zip`));
    const first = readFileSync(join(a, '..', `${a.split(/[\\/]/).at(-1)}.zip`));
    const second = readFileSync(join(b, '..', `${b.split(/[\\/]/).at(-1)}.zip`));
    rmSync(join(a, '..', `${a.split(/[\\/]/).at(-1)}.zip`));
    rmSync(join(b, '..', `${b.split(/[\\/]/).at(-1)}.zip`));
    expect(first.equals(second)).toBe(true);

    // Entries in name order, each dated 1 January 2026.
    const names: string[] = [];
    for (let offset = 0; first.readUInt32LE(offset) === 0x04034b50;) {
      const nameLength = first.readUInt16LE(offset + 26);
      expect(first.readUInt16LE(offset + 12)).toBe(((2026 - 1980) << 9) | (1 << 5) | 1);
      names.push(first.toString('utf8', offset + 30, offset + 30 + nameLength));
      offset += 30 + nameLength + first.readUInt32LE(offset + 18);
    }

    expect(names).toEqual(['background.js', 'manifest.json', 'popup/popup.html']);
  });
});
