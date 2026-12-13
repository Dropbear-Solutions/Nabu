# Contributing to Nabu

Thanks for helping. Nabu is a self-hostable, open-source alternative to Scribe: record a process in the browser,
get a step-by-step guide with annotated screenshots.

By taking part you agree to the [Code of Conduct](CODE_OF_CONDUCT.md). Nabu is licensed under
[AGPL-3.0](LICENSE); contributions are accepted under the same licence.

## Where to talk

Bugs and feature requests go in [GitHub Issues](https://github.com/benringrose/Nabu/issues); security problems are
reported privately ([SECURITY.md](SECURITY.md)). A forum and a chat channel (Discord or Matrix) are being set up, and
the [README](README.md#community) will link to them when they open (OSS-12).

## Find something to work on

- Every feature has an ID in [docs/Feature-Requirements.md](docs/Feature-Requirements.md) (for example `CAP-03`)
  and a priority tag (`MVP`, `v1`, `v2`, `Idea`). Reference the ID in issues, pull requests and commits.
- Architecture decisions are recorded in [docs/adr](docs/adr). Propose a new ADR for decisions that are hard to
  reverse (a new dependency, a storage format, a security boundary).

## Development setup

You need the .NET 10 SDK, Docker, and Node.js 22 (only for the browser extension). See section 28.4 of the
requirements for the full list.

```bash
# SQL Server with Full-Text Search, for local development (port 1433 on localhost only)
docker build -t nabu-sqlserver-fts:2025 eng/sqlserver
docker run -d --name nabu-sql -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD='Dev_Passw0rd!' -p 127.0.0.1:1433:1433 nabu-sqlserver-fts:2025

cd src/Nabu.Web
dotnet user-secrets set "ConnectionStrings:Admin" "Server=localhost,1433;User Id=sa;Password=Dev_Passw0rd!;TrustServerCertificate=True"
dotnet user-secrets set "ConnectionStrings:Default" "Server=localhost,1433;Database=Nabu;User Id=nabu_dev;Password=Dev_App_Passw0rd!;TrustServerCertificate=True"
dotnet user-secrets set "ConnectionStrings:Audit" "Server=localhost,1433;Database=NabuAudit;User Id=nabu_dev;Password=Dev_App_Passw0rd!;TrustServerCertificate=True"
dotnet run -- db provision   # once, and again when the audit database's schema changes (ADR 0023)
dotnet run
```

Nabu runs as its own login, never as `sa`, as in production: `db provision` creates that login, the database and the
separate audit database that the app can only append to. The server refuses to start if it could change the audit log.

Run the tests:

```bash
dotnet test --project tests/Nabu.UnitTests
NABU_TEST_SQL_IMAGE=nabu-sqlserver-fts:2025 dotnet test --project tests/Nabu.IntegrationTests \
  --filter "Category!=Upgrade&Category!=UpgradeBaseline&Category!=Performance&Category!=Ollama"   # needs Docker
```

As in CI, three kinds of integration test run on their own: the upgrades from v0.1 and v0.5 (`--filter
"Category=Upgrade"`); AI with a real Ollama server and a small model (`--filter "Category=Ollama"`, WP-13), which
downloads the `ollama/ollama` image and about 400 MB of model, kept between runs in the folder
`NABU_TEST_OLLAMA_MODELS` names; and the search at 100,000 guides (`--filter "Category=Performance"`, NFR-03), whose
database of about 2,000,000 steps needs some 20 GB of disk. Try that one with fewer guides first, for example
`NABU_PERF_GUIDES=5000`.

The browser extension lives in `src/extension` ([docs/extension.md](docs/extension.md)):

```bash
cd src/extension
npm ci
npm run typecheck && npm test   # TypeScript and the Vitest unit tests
npm run build                   # dist/chrome and dist/edge ("Load unpacked"), and dist/firefox
npm run lint:firefox            # Mozilla's web-ext checks on dist/firefox
npm run check:reproducible      # the packages are the same, byte for byte, when built twice
```

The end-to-end tests run the server on HTTPS, a SQL Server container and Playwright's Chromium with the extension
loaded. Build the test variant of the extension and install the browser once:

```bash
(cd src/extension && npm run build:e2e)
dotnet build tests/Nabu.E2ETests
pwsh tests/Nabu.E2ETests/bin/Debug/net10.0/playwright.ps1 install chromium
NABU_TEST_SQL_IMAGE=nabu-sqlserver-fts:2025 dotnet test --project tests/Nabu.E2ETests   # NABU_E2E_HEADED=1 to watch
```

The strict mode test reads the uploaded screenshots with Tesseract, so `tesseract` must be on the `PATH`
(`NABU_E2E_SCREENSHOTS=<folder>` keeps them to look at). The Firefox test needs Firefox and geckodriver: on the `PATH`,
or named by `NABU_FIREFOX` and `NABU_GECKODRIVER`; without them it is skipped (CI always runs it). Set
`NABU_E2E_CHANNEL=msedge` to run the tests in an installed Microsoft Edge instead of Playwright's Chromium (CI runs the
extension tests in Edge), and `NABU_TEST_SQL_SERVER` to an administrator's connection string to use a SQL Server that is
already running (with Full-Text Search) instead of starting a container.

CI runs the whole end-to-end suite on a Docker network with no route to the internet (DEP-12). To run it that way
yourself, with Docker and nothing else installed:

```bash
eng/airgap/run-e2e.sh                                          # the whole suite; the report is in TestResults/airgap-e2e
eng/airgap/run-e2e.sh -class Nabu.E2ETests.AccessibilityTests  # some of it (xUnit's options; -? lists them)
```

It builds a test runner image (`eng/airgap/e2e.Dockerfile`: the tests, the extension, Chromium, Firefox, geckodriver
and Tesseract) and the SQL Server image, which needs the internet, then runs them on an `internal` network after
checking that nothing on it can reach the internet. `NABU_E2E_SKIP_BUILD=1` reuses the images; behind a proxy that
inspects TLS, set `NABU_BUILD_CA` to its CA certificate (and `NABU_BUILD_NETWORK=host` if containers reach the internet
only through the host's network).

The Windows desktop recorder is a separate solution in `desktop/` ([docs/desktop-recorder.md](docs/desktop-recorder.md)):

```bash
dotnet build desktop/Nabu.Recorder.Oss.slnf                  # everything but the DevExpress app, on any OS
dotnet test --project desktop/tests/Nabu.Recorder.Core.Tests
dotnet test --project desktop/tests/Nabu.Recorder.UiTests --filter Category=Desktop   # Windows desktop only; skipped elsewhere
```

To test the recorder at 150 % and 200 % display scale, or on two monitors, see "Every scale" in
[docs/desktop-recorder.md](docs/desktop-recorder.md#every-scale).

`desktop/src/Nabu.Recorder.App` uses DevExpress WPF, a commercial component: building it needs a DevExpress licence
key. You do not need one to work on the recorder's core, its Windows layer or its tests. Never commit a DevExpress
licence key or feed address; keep DevExpress out of every project but `Nabu.Recorder.App`, and keep the server free of
anything from `desktop/`.

## Rules the build enforces

- Nullable reference types are on and **warnings are errors**. Analyzers and `.editorconfig` style rules run
  during the build (NFR-15).
- Package versions live only in `Directory.Packages.props` (central package management).
  Packages come only from nuget.org: the repository's `nuget.config` clears any other feeds your machine's NuGet
  configuration adds (a vendor feed, for example), which would otherwise fail the build with NU1507.
- No secrets in any `appsettings*.json` or `.env.example`: `eng/check-config-secrets.py` fails the build.
- Front-end libraries are served from the app (LibMan restores them into `wwwroot/lib`), never from a CDN, so
  Nabu needs nothing from the internet at runtime. No inline `<script>`: the Content Security Policy blocks it.
- The browser extension's content scripts have no runtime dependencies (no jQuery, no frameworks).
- No dependency with an unchecked advisory (NFR-12, ADR 0072): `python3 eng/dependencies.py check` asks about every
  NuGet package, the extension's npm packages and the libraries in `libman.json`, on every push and every Monday.
  When it fails, upgrade the package; if an advisory cannot affect Nabu, add it to `eng/accepted-advisories.json`
  with the reason and a date to look again, in a pull request of its own.

## Text, translations and colour modes

Nabu is translatable (L10N-01, [ADR 0029](docs/adr/0029-localisation.md)). The English text is the key:

- Razor: `@L["Save profile"]`, `aria-label="@L["Close"]"`, `@L["{0} steps", count]`; text with markup:
  `@L.Html("Signed in as <strong>{0}</strong>", name)` (arguments are encoded).
- Page models, endpoints and web services: an `IStringLocalizer<SharedResource> l` constructor parameter;
  services in `Nabu.Infrastructure` take the plain `IStringLocalizer l`. Put `.Value` when storing in `TempData`.
- `[Display(Name = "…")]` and `ErrorMessage = "…"` are translated automatically.
- Scripts: `const t = window.nabu.t;` then `t('Saved')` or `t('Step {0} of {1}', n, total)`; dates and numbers with
  `nabu.formatDateTime()` and `nabu.formatNumber()`.
- Keys are string literals. No sentence built from pieces; two keys for plurals (`"1 step"`, `"{0} steps"`);
  keys must not differ only in case. Logs, exceptions and configuration errors stay English.

After adding or changing text, rewrite the English resource files and check them:

```bash
NABU_UPDATE_RESOURCES=1 dotnet test --project tests/Nabu.UnitTests --filter ResourceFilesTests
dotnet test --project tests/Nabu.UnitTests --filter "FullyQualifiedName~Localization"
```

The Windows desktop recorder keeps its text in `desktop/src/Nabu.Recorder.Core/Properties/Strings.resx`, by name:
`Strings.StatusSignedIn` in code, `{x:Static p:Strings.Settings}` in XAML, and `Texts.Format(Strings.StatusRecording,
hotkey)` for a text with placeholders. `StringsTests` fails on text written in a window's XAML or the app's code, and
on a name nothing uses.

`PseudoLocaleTests` (integration) loads every page in a test-only pseudo-language and lists any text that did not
go through the localiser. To add a language, add `Resources/SharedResource.{culture}.resx` and
`Resources/ClientResource.{culture}.resx` with the same keys; it is offered automatically. Translators, with Crowdin
(`crowdin.yml`), Weblate or by hand, start at [docs/translating.md](docs/translating.md).

The browser extension has its own text, in `src/extension/public/_locales/en/messages.json` (the WebExtension i18n,
[ADR 0049](docs/adr/0049-the-side-panel.md)): each message has a key and a description for translators. Pages name
it with `data-i18n` attributes; scripts and the content script call `t('key', …)`; text the service worker hands to a
page (errors, the last step, why an upload failed) is `msg('key', …)`, put into words where it is shown. `npm test`
fails on a key without a message, a message nobody uses, and English written into the code where a person sees it.

Pages work in light and dark mode (BRD-06, [ADR 0030](docs/adr/0030-colour-modes.md)): use Bootstrap's colour
variables and classes (`bg-body-tertiary`, `text-body`, `var(--bs-border-color)`), not fixed colours.

## Commits and pull requests

- Use [Conventional Commits](https://www.conventionalcommits.org/) with the feature ID, for example
  `feat(capture): CAP-04 record typed values` or `test: CAP-05 password values never captured`. The changelog is
  generated from these messages.
- Write tests with the code: unit tests for pure logic, integration tests (Testcontainers) for anything touching
  SQL Server, and Playwright end-to-end tests for editor and recording flows.
- Keep pull requests focused, fill in the template, and tick the feature checkboxes in the requirements document
  when an item is finished.
- Add any new dependency, with its licence, to [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Its licence must
  be compatible with AGPL-3.0 (OSS-11).

## Releases

Nabu follows [Semantic Versioning](https://semver.org/) (OSS-06): a fix is a patch release, a new feature a minor
release, and anything that breaks an existing install, API client or extension a major one (before 1.0, a minor
one). Releases are tags named `vMAJOR.MINOR.PATCH` on `main`.

1. Set the new version in `Directory.Build.props` (`VersionPrefix`), `src/extension/package.json` (`version`) and
   `deploy/Dockerfile` (both `ARG VERSION`). `python3 eng/changelog.py --check-version 0.2.0` checks them.
2. Update the changelog from the commits since the last release, read it, and edit it if a line needs it:
   `python3 eng/changelog.py --version 0.2.0 --update CHANGELOG.md`
3. Merge that to `main`, then tag and push: `git tag v0.2.0` and `git push origin v0.2.0`.

The tag starts two workflows. **Release** checks the version numbers, builds the Chrome, Edge and Firefox packages
(lints Firefox's and prints each package's SHA-256), stops if a dependency has an unchecked advisory, and creates the
GitHub release with the same notes and CycloneDX SBOMs of the server, the extension and the web libraries. When the
DevExpress licence and the signing certificate are set (docs/ci-secrets.md), it then attaches the signed desktop
recorder, `Nabu.Recorder_<version>.0_x64.msix` and `Nabu.Recorder.appinstaller`, with its install script
`Install-NabuRecorder.ps1` and its CycloneDX SBOM. **Docker image** publishes `ghcr.io/benringrose/nabu` as `0.2.0`,
`0.2` and `latest`, then attaches the image's CycloneDX SBOM to the release (it waits for **Release** to create it).

