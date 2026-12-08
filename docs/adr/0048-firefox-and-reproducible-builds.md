# 48. Firefox, and packages anyone can rebuild byte for byte

- Status: Accepted
- Date: 2026-12-07
- Requirement: CAP-19 (with CAP-18, the Chrome and Edge packages)
- Builds on: ADR 0013 (the browser extension), ADR 0045 (recording API v1.1)
- Related: ADR 0047 (managed configuration, which Firefox reads from `policies.json`), ADR 0049 (the side panel, which is
  Firefox's sidebar)

## Context

Nabu's extension ran in Chrome and Edge only (CAP-18). v1 adds Firefox (CAP-19). Firefox supports Manifest V3, but not
identically: it has no extension service workers (the background is an event page), no `sidePanel` API (it has
`sidebar_action`), no managed storage schema in the package, its own extension IDs and sign-in redirect addresses, and
its own add-on checks. People who install a self-hosted product's extension from a zip also need to trust that the zip
was built from the published sources.

## Decision

**One codebase, three packages.** `scripts/build.mjs` builds `dist/chrome`, `dist/edge` (the same files, so each store
gets its own upload) and `dist/firefox`, and `npm run package` zips them as
`nabu-extension-{chrome,edge,firefox}-{version}.zip`. The code is built twice, once per family of browsers, with
`import.meta.env.NABU_BROWSER` set to `chromium` or `firefox`, so code for the other family's APIs (Chrome's side panel,
Firefox's sidebar) is left out of the package rather than merely not run.

**Firefox's manifest** differs from Chrome's in these places only:

| | Chrome and Edge | Firefox |
|---|---|---|
| Background | `background.service_worker` | `background.scripts` (an event page), as an ES module |
| Side panel (ADR 0049) | `side_panel` and the `sidePanel` permission | `sidebar_action` |
| Options | `options_page` | `options_ui` opened in a tab |
| Managed settings (ADR 0047) | `storage.managed_schema` | none: Firefox reads `policies.json` |
| Identity | an ID from the store or the package key | `browser_specific_settings.gecko.id`, `nabu@benringrose.github.io` by default (`NABU_FIREFOX_ID` changes it) |
| Minimum version | `minimum_chrome_version: 116` | `strict_min_version: 142.0` |
| Data collection | — | `data_collection_permissions.required`: `browsingActivity`, `websiteActivity`, `websiteContent` |

- **Minimum version.** Firefox shows what an extension sends off the computer before it is installed
  (`data_collection_permissions`) from version 140 on computers and 142 on Android, and Mozilla now asks every new
  extension to say it. Nabu says that, while recording, page addresses, what is done in pages and screenshots of them
  go to the person's own Nabu server. With the declaration, `web-ext lint` asks for 142 or later. Firefox 128 ESR and
  140 ESR are out of support, so 142 leaves out no supported Firefox; the requirements' "Firefox 128+" becomes "142+".
- **The `browser` namespace.** Firefox offers the extension APIs as `browser`, whose calls all return promises, and keeps
  `chrome` for code written for Chrome. Nabu's code calls `chrome.*` and awaits the result; every entry point imports
  `shared/browser.ts` first, which in Firefox points `chrome` at `browser`. Nothing changes in Chrome and Edge.
- **Signing in.** `identity.launchWebAuthFlow` works the same. Firefox's redirect address is
  `https://<SHA-1 of the extension ID>.extensions.allizom.org/`, so it depends only on the ID and is the same on every
  computer: for the default ID it is `https://641f41350b3c807305bc652e76e01a79d58f7dc4.extensions.allizom.org/`. The
  options page shows it under **For your administrator**, as it does Chrome's. The server adds it to
  `Authentication:Extension:RedirectUris` like any other.
- **Frames** (ADR 0046): Firefox's content scripts have `runtime.getFrameId`, which is used where it exists.
- **Host access.** Nabu asks for `<all_urls>` at run time, as an optional permission (ADR 0013), the same way in all
  three browsers.

**Checking the Firefox package.** Mozilla's `web-ext lint` (MPL-2.0, a development tool only) runs the checks
addons.mozilla.org runs. It was run on `dist/firefox` while this was built (no errors, warnings or notices), but it is
not yet part of CI: it brings two CC0-1.0 data packages, `@mdn/browser-compat-data` and `mdn-data`, and CC0 is not an
OSI-approved licence, so adding it waits for the maintainer's decision. Once approved, `npm run lint:firefox` (through
web-ext's API, which never runs the update check of its command line, so nothing is sent anywhere) joins the
extension's CI job and the release workflow, with warnings counted as errors.

**Reproducible packages.** The same sources, the same `package-lock.json` and the same Node.js major version give the
same zip files, byte for byte:

- Vite writes the same files for the same inputs (no timestamps or absolute paths in them, and no source maps in the
  packages).
- `scripts/zip.mjs` is a small ZIP writer of Nabu's own: entries sorted by name, every entry dated 1 January 2026,
  no extra fields, deflate at level 9 with Node's own zlib (stored when that is not smaller).
- `npm run check:reproducible` builds the packages twice and fails if any byte differs. It runs in CI. Each release
  has a `SHA256SUMS` file with every package's SHA-256, so anyone can rebuild a release from its tag and compare.

**Testing in Firefox.** Playwright's Firefox cannot load extensions, so the Firefox end-to-end test uses Selenium
WebDriver (Apache-2.0) with geckodriver (MPL-2.0), for the tests only. It installs the Firefox build as a temporary
add-on with a fixed internal UUID, connects it to the server, signs in through the server's page with Firefox's
redirect address, records a page in strict mode and checks the guide, and that Tesseract reads none of the page's
sensitive values in the screenshots Firefox uploaded (ADR 0047). WebDriver cannot open an extension's page itself, so the test
uses the settings page the extension opens when it is installed. GitHub's runner image has Firefox and geckodriver; on
a developer's computer without them the test is skipped (`NABU_FIREFOX` and `NABU_GECKODRIVER` point to them). Selenium
Manager, which can send usage data, is never run: the test gives geckodriver's path.

## Consequences

- Chrome, Edge and Firefox get the same recorder, the same privacy features and the same side panel, from one build.
- A Firefox package is unsigned until it is signed. Firefox's release versions install only extensions signed by
  Mozilla; until Nabu is on addons.mozilla.org, organisations sign their own build (or use Firefox ESR, Developer Edition
  or Nightly with `xpinstall.signatures.required` off). `docs/extension.md` describes each way.
- An organisation that builds with its own `NABU_FIREFOX_ID` gets its own redirect address and its own `policies.json`
  key.
- A rebuilt package matches a release only with the same Node.js major version (whose zlib compresses the same way); the
  CI and release workflows use Node.js 22.
- Until `web-ext` is approved, a change that addons.mozilla.org would reject shows up only when the package is
  submitted or tested in Firefox (the end-to-end test installs it).
