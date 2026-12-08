// CAP-19 (ADR 0048): the packages are reproducible: building twice from the same sources with the same Node.js gives
// the same bytes. Builds the zips twice and compares them; prints each package's SHA-256, which a release can publish.
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { readdirSync, readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const dist = join(root, 'dist');

function buildAndHash() {
  execFileSync(process.execPath, [join(root, 'scripts', 'build.mjs'), '--zip'], { cwd: root, stdio: 'inherit' });
  return Object.fromEntries(readdirSync(dist).filter((name) => name.endsWith('.zip')).sort()
    .map((name) => [name, createHash('sha256').update(readFileSync(join(dist, name))).digest('hex')]));
}

const first = buildAndHash();
const second = buildAndHash();
const names = Object.keys(first);
if (names.length < 3 || JSON.stringify(first) !== JSON.stringify(second)) {
  console.error('The packages differ between two builds of the same sources:');
  console.error(JSON.stringify({ first, second }, null, 2));
  process.exit(1);
}

for (const name of names) {
  console.log(`${first[name]}  ${name}`);
}
