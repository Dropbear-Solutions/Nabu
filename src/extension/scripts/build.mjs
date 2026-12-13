// Builds the extension for Chrome, Edge and Firefox from one codebase (CAP-18, CAP-19, ADR 0048).
//
//   node scripts/build.mjs          dist/chrome, dist/edge and dist/firefox
//   node scripts/build.mjs --zip    the same, plus dist/nabu-extension-{chrome,edge,firefox}-{version}.zip
//   node scripts/build.mjs --e2e    dist/e2e and dist/e2e-firefox only: a fixed key (so a known extension ID) and host
//                                   access granted at install, because a test cannot click the browser's permission
//                                   prompt.
//
// The build is reproducible: the same sources and the same Node.js give the same files and the same zip bytes (fixed
// timestamps and file order, see zip.mjs). The extension's ID in Firefox can be changed with NABU_FIREFOX_ID.
import { createHash } from 'node:crypto';
import { cpSync, existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { build } from 'vite';
import { zipDirectory } from './zip.mjs';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const repository = resolve(root, '..', '..');
const args = new Set(process.argv.slice(2));
const e2e = args.has('--e2e');
const zip = args.has('--zip');
const { version } = JSON.parse(readFileSync(join(root, 'package.json'), 'utf8'));

// The host access asked for once, from the popup, before the first recording. It must be <all_urls>: Chrome refuses
// captureVisibleTab with http://*/* and https://*/* (see src/shared/messaging.ts).
const ALL_SITES = ['<all_urls>'];
/** CAP-19: the extension's ID in Firefox, which its redirect address for signing in and its policies use. */
const FIREFOX_ID = process.env.NABU_FIREFOX_ID || 'nabu@benringrose.github.io';

const out = join(root, 'dist', e2e ? 'e2e' : 'chrome');

/**
 * Builds the extension's files for one family of browsers into `folder`: `chromium` (Chrome and Edge) or `firefox`.
 * import.meta.env.NABU_BROWSER says which, so code for the other family's APIs (Chrome's side panel, Firefox's
 * sidebar) is left out of the package rather than merely not run.
 */
async function buildFor(browser, folder) {
  rmSync(folder, { recursive: true, force: true });
  mkdirSync(folder, { recursive: true });
  const common = {
    configFile: false,
    logLevel: 'warn',
    mode: 'production',
    define: { 'import.meta.env.NABU_BROWSER': JSON.stringify(browser) },
  };
  const target = browser === 'firefox' ? 'firefox142' : 'chrome116';

  // The popup, the options page and the side panel (GUI-01).
  await build({
    ...common,
    root: join(root, 'src'),
    base: '/',
    publicDir: join(root, 'public'),
    build: {
      outDir: folder,
      emptyOutDir: false,
      target,
      modulePreload: false,
      sourcemap: false,
      rolldownOptions: {
        input: {
          popup: join(root, 'src', 'popup', 'popup.html'),
          options: join(root, 'src', 'options', 'options.html'),
          sidepanel: join(root, 'src', 'sidepanel', 'sidepanel.html'),
          // EDT-10 (ADR 0076): the window in which the person chooses the tab to capture for a step.
          capture: join(root, 'src', 'capture', 'capture.html'),
        },
      },
    },
  });

  // The background (an ES module) and the content script (a classic script: executeScript cannot load modules).
  for (const [entry, format, fileName] of [
    ['src/background/index.ts', 'es', 'background.js'],
    ['src/content/index.ts', 'iife', 'content.js'],
    // EDT-10 (ADR 0076): the bridge between the Nabu server's own pages and the extension.
    ['src/bridge/index.ts', 'iife', 'bridge.js'],
  ]) {
    await build({
      ...common,
      root,
      publicDir: false,
      build: {
        outDir: folder,
        emptyOutDir: false,
        target,
        sourcemap: false,
        minify: true,
        lib: { entry: join(root, entry), formats: [format], name: 'NabuContent', fileName: () => fileName },
      },
    });
  }
}

/** ADM-08 (ADR 0047): what an organisation can set through browser policy (chrome.storage.managed). */
const managedSchema = {
  type: 'object',
  properties: {
    serverUrl: {
      title: 'Nabu server',
      description: 'The address of the Nabu server, for example https://nabu.example.com. People cannot add or choose another one, unless lockServerUrl is false.',
      type: 'string',
    },
    lockServerUrl: {
      title: 'Lock the Nabu server',
      description: 'False: the server is only suggested, and people can add and choose other servers. True or not set: the server is the only one.',
      type: 'boolean',
    },
    strictMode: {
      title: 'Strict mode',
      description: 'True: every recording is in strict mode, which blurs sensitive data on the computer before upload. False or not set: the workspace and the person decide.',
      type: 'boolean',
    },
    blockedSites: {
      title: 'Sites never recorded',
      description: 'Hosts such as intranet.example, or *.bank.example for it and every host under it, added to the workspace’s and the person’s own.',
      type: 'array',
      items: { type: 'string' },
    },
    allowedSites: {
      title: 'Sites recorded',
      description: 'When set, recording happens only on these hosts, whatever the workspace and the person allow.',
      type: 'array',
      items: { type: 'string' },
    },
    selectorRules: {
      title: 'CSS selectors always blurred',
      description: 'Elements matching these CSS selectors are blurred in every screenshot and their text left out of steps, added to the workspace’s own rules.',
      type: 'array',
      items: { type: 'string' },
    },
  },
};

/** What every browser's manifest has. */
function baseManifest() {
  return {
    manifest_version: 3,
    name: '__MSG_extensionName__',
    short_name: 'Nabu',
    description: '__MSG_extensionDescription__',
    default_locale: 'en',
    version,
    icons: { 16: 'icons/icon-16.png', 32: 'icons/icon-32.png', 48: 'icons/icon-48.png', 128: 'icons/icon-128.png' },
    action: {
      default_title: 'Nabu',
      default_popup: 'popup/popup.html',
      default_icon: { 16: 'icons/icon-16.png', 32: 'icons/icon-32.png' },
    },
    // CAP-01: the least the recorder needs. Host access is optional and asked for at run time (CAP-25). CAP-09: alarms
    // wake the background to retry uploads, and unlimitedStorage keeps recordings waiting to upload from running into
    // the storage quota (neither shows a permission prompt). CAP-14: webNavigation lists a tab's frames and says when
    // one loads, so the recorder runs in them; in Chrome and Edge its warning is the one tabs already gives ("Read your
    // browsing history").
    permissions: ['activeTab', 'scripting', 'storage', 'unlimitedStorage', 'identity', 'tabs', 'alarms', 'webNavigation'],
    optional_host_permissions: ALL_SITES,
    // CAP-12 and CAP-17: changeable at chrome://extensions/shortcuts. Chrome allows four suggested keys and no Backspace.
    commands: {
      'toggle-recording': { suggested_key: { default: 'Alt+Shift+R' }, description: '__MSG_commandToggle__' },
      'take-screenshot': { suggested_key: { default: 'Alt+Shift+S' }, description: '__MSG_commandScreenshot__' },
      'delete-last-step': { suggested_key: { default: 'Alt+Shift+Z' }, description: '__MSG_commandDeleteLast__' },
    },
    content_security_policy: { extension_pages: "script-src 'self'; object-src 'none'; base-uri 'none'" },
  };
}

/** Chrome and Edge: a service worker, the side panel (GUI-01) and the managed schema (ADM-08). */
function chromiumManifest() {
  const manifest = baseManifest();
  return {
    ...manifest,
    minimum_chrome_version: '116',
    options_page: 'options/options.html',
    background: { service_worker: 'background.js', type: 'module' },
    permissions: [...manifest.permissions, 'sidePanel'],
    side_panel: { default_path: 'sidepanel/sidepanel.html' },
    storage: { managed_schema: 'managed_schema.json' },
  };
}

/**
 * CAP-19 (ADR 0048): Firefox runs Manifest V3 with a background page (background.scripts, not a service worker), shows
 * the side panel as its sidebar (sidebar_action), opens the options in a tab (options_ui) and reads managed settings
 * from its own policies.json rather than a schema in the package.
 */
function firefoxManifest() {
  return {
    ...baseManifest(),
    browser_specific_settings: {
      gecko: {
        id: FIREFOX_ID,
        // 142: the first Firefox that shows the data the extension sends before it is installed (140 on computers,
        // 142 on Android); Firefox 128 and 140 ESR are out of support (ADR 0048).
        strict_min_version: '142.0',
        // What Firefox tells people the extension sends off their computer, before they install it: while recording,
        // the pages' addresses, what is done in them and screenshots of them go to the person's own Nabu server.
        data_collection_permissions: { required: ['browsingActivity', 'websiteActivity', 'websiteContent'] },
      },
    },
    options_ui: { page: 'options/options.html', open_in_tab: true },
    background: { scripts: ['background.js'], type: 'module' },
    sidebar_action: {
      default_title: 'Nabu',
      default_panel: 'sidepanel/sidepanel.html',
      default_icon: { 16: 'icons/icon-16.png', 32: 'icons/icon-32.png' },
      open_at_install: false,
    },
  };
}

function writePackage(folder, manifest) {
  writeFileSync(join(folder, 'manifest.json'), JSON.stringify(manifest, null, 2) + '\n');
  if (manifest.storage?.managed_schema) {
    writeFileSync(join(folder, 'managed_schema.json'), JSON.stringify(managedSchema, null, 2) + '\n');
  } else {
    rmSync(join(folder, 'managed_schema.json'), { force: true });
  }

  for (const file of ['LICENSE', 'THIRD-PARTY-NOTICES.md']) {
    const source = join(repository, file);
    if (existsSync(source)) {
      cpSync(source, join(folder, file));
    }
  }
}

const outputs = [];
await buildFor('chromium', out);
if (e2e) {
  const key = readFileSync(join(root, 'scripts', 'e2e-public-key.txt'), 'utf8').trim();
  writePackage(out, { ...chromiumManifest(), key, host_permissions: ALL_SITES });
  writeFileSync(join(out, 'extension-id.txt'), extensionId(key) + '\n');
  outputs.push(out);

  // CAP-19: the Firefox build for the end-to-end tests, with host access granted at install too.
  const firefox = join(root, 'dist', 'e2e-firefox');
  await buildFor('firefox', firefox);
  writePackage(firefox, { ...firefoxManifest(), host_permissions: ALL_SITES });
  writeFileSync(join(firefox, 'extension-id.txt'), FIREFOX_ID + '\n');
  outputs.push(firefox);
} else {
  writePackage(out, chromiumManifest());
  outputs.push(out);

  // Edge runs the same Manifest V3 package; it is built as its own folder so each store gets its own upload.
  const edge = join(root, 'dist', 'edge');
  rmSync(edge, { recursive: true, force: true });
  cpSync(out, edge, { recursive: true });
  outputs.push(edge);

  // CAP-19: Firefox gets its own build of the same code, and its own manifest.
  const firefox = join(root, 'dist', 'firefox');
  await buildFor('firefox', firefox);
  writePackage(firefox, firefoxManifest());
  outputs.push(firefox);
}

if (zip && !e2e) {
  for (const folder of [...outputs]) {
    const name = folder.split(/[\\/]/).at(-1);
    const file = join(root, 'dist', `nabu-extension-${name}-${version}.zip`);
    zipDirectory(folder, file);
    outputs.push(file);
  }
}

for (const output of outputs) {
  console.log(`Built ${output}`);
}

/** Chrome's ID for an unpacked extension with a "key": the first 32 hex digits of SHA-256(key), as a to p. */
function extensionId(base64Key) {
  const digest = createHash('sha256').update(Buffer.from(base64Key, 'base64')).digest('hex').slice(0, 32);
  return [...digest].map((c) => String.fromCharCode('a'.charCodeAt(0) + parseInt(c, 16))).join('');
}
