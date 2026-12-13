# Third-party notices

Nabu is licensed under AGPL-3.0-only. It uses the components below; every licence is compatible with AGPL-3.0
(OSS-11). Update this file whenever a dependency is added or removed. The build copies this file, `LICENSE` and the
licence texts of bundled native libraries into `licenses/` next to the application, so they ship in the container image.

## Server (NuGet)

| Component | Licence | Used for |
|---|---|---|
| .NET 10 runtime, ASP.NET Core 10 | MIT | Runtime and web framework |
| Entity Framework Core 10 (+ SQL Server provider) | MIT | Data access, migrations |
| Microsoft.Data.SqlClient | MIT | SQL Server driver |
| Microsoft.AspNetCore.DataProtection.EntityFrameworkCore | MIT | Data Protection key storage |
| Microsoft.AspNetCore.OpenApi | MIT | OpenAPI document |
| Microsoft Graph .NET SDK (+ Microsoft Kiota libraries) | MIT | Sending email through Microsoft Graph |
| Azure.Identity (+ Microsoft.Identity.Client) | MIT | Client-credentials token for Graph email; the server's Azure identity for Azure Blob storage |
| Azure.Storage.Blobs 12.30.2 (+ Azure.Storage.Common, Azure.Core) | MIT | Storing files in Azure Blob storage when `Storage:Provider` is `AzureBlob` (DEP-06, ADR 0050) |
| MailKit, MimeKit | MIT | Sending email through SMTP |
| ASP.NET Core Identity (+ EF Core stores) | MIT | Local accounts, password hashing, lockout |
| Microsoft.Identity.Web (+ Microsoft.IdentityModel libraries) | MIT | "Sign in with Microsoft" (Microsoft Entra ID) |
| OpenIddict (server, validation, EF Core stores) | Apache-2.0 | OpenID Connect server for the browser extension and API |
| Net.Codecrete.QrCodeGenerator 3.2.1 (Manuel Bleichenbacher; a port of Project Nayuki's QR Code generator) | MIT | The QR code people scan to set up two-factor sign-in (SEC-03); no dependencies, runs on the server |
| SkiaSharp | MIT | Decoding, checking and re-encoding uploaded images; rendering flattened step images |
| HtmlSanitizer (Ganss.Xss) | MIT | Allow-list sanitising of rich text (SEC-14) |
| DiffPlex 1.9.0 | Apache-2.0 | Word differences between versions of a guide (EDT-12, ADR 0057) |
| Microsoft.Extensions.AI 10.11.1, Microsoft.Extensions.AI.Abstractions, Microsoft.Extensions.AI.OpenAI 10.11.1 | MIT | The one chat interface for every AI provider (AI-01, ADR 0062); called only while AI is on |
| OpenAI 2.14.0 (with System.ClientModel) | MIT | Calls to OpenAI-compatible services (OpenAI, Ollama, LM Studio, vLLM) and Azure OpenAI, only while AI is on and set up (AI-01, ADR 0062) |
| Anthropic 13.18.0 | Apache-2.0 | Anthropic's official C# library, for calls to Anthropic, only while AI is on and set up (AI-01, ADR 0062) |
| AngleSharp, AngleSharp.Css | MIT | HTML parsing for the sanitiser and plain-text extraction |
| libSkiaSharp native library (`SkiaSharp.NativeAssets.Linux.NoDependencies`; `SkiaSharp.NativeAssets.Win32` in the Windows Server package) | MIT; bundles Skia (BSD-3-Clause) and other permissively licensed libraries (BSD, MIT, Apache-2.0, libpng, FreeType FTL, zlib, ICU, Adobe DNG SDK and others) | Native image codecs; the full list and licence texts ship as `licenses/SkiaSharp-native-THIRD-PARTY-NOTICES.txt` |
| DocumentFormat.OpenXml 3.5.1 (the Open XML SDK, with DocumentFormat.OpenXml.Framework 3.5.1 and System.IO.Packaging) | MIT | Writing Word documents (EXP-04, ADR 0061) and reading the Word documents Scribe exports (EXP-10, ADR 0090); runs on the server and sends nothing anywhere |
| PdfPig 0.1.16 (UglyToad.PdfPig and its parts, in one package) | Apache-2.0 | Reading the words, positions and pictures of the PDFs Scribe exports, to import them (EXP-10, ADR 0090); pure .NET, runs on the server and sends nothing anywhere. The tests also use it to check PDF exports |
| Microsoft.Playwright (+ the Playwright driver and the Node.js runtime it bundles in `.playwright/`) | Apache-2.0 (Node.js: MIT, with its bundled components under their own licences, see `.playwright/node/LICENSE`) | Driving headless Chromium to print PDF exports (EXP-01; one browser kept running, ADR 0061) |
| Microsoft.Web.LibraryManager.Build | Apache-2.0 | Restores front-end libraries at build time (build only) |
| OpenTelemetry .NET 1.21.0 (OpenTelemetry.Extensions.Hosting, Exporter.OpenTelemetryProtocol, Instrumentation.AspNetCore, .Http, .SqlClient, .Runtime) | Apache-2.0 | Traces, metrics and logs, exported with OTLP only when `OpenTelemetry:Enabled` (DEP-10, ADR 0053) |

## Docker image (operating-system packages)

| Component | Licence | Used for |
|---|---|---|
| Tesseract OCR 5 (`tesseract-ocr`, with its English language data `tesseract-ocr-eng`), from the Debian packages | Apache-2.0 (its Leptonica image library: BSD-2-Clause) | Reading the words in screenshots on the server, so sensitive text can be found and blurred (PRV-10); run as a program, not linked |

## Front end (served from `wwwroot/lib`)

| Component | Version | Licence |
|---|---|---|
| Bootstrap | 5.3.9 | MIT |
| Bootstrap Icons | 1.13.2 | MIT |
| jQuery | 3.7.1 | MIT |
| SortableJS | 1.15.7 | MIT |
| Quill | 2.0.3 | BSD-3-Clause |
| Fabric.js | 6.9.1 | MIT |
| @microsoft/signalr | 10.0.11 | MIT |
| jsTree | 3.3.17 | MIT (the folder tree of the library, LIB-03) |
| Chart.js (with @kurkle/color, MIT, bundled in its file) | 4.6.3 | MIT (the charts of the analytics pages, ANL-01, ADR 0063, and of the workspace dashboard, ADM-01, ADR 0075) |
| Swagger UI (`swagger-ui-dist`, SmartBear Software; its bundle holds React, DOMPurify and other libraries, listed in `swagger-ui-bundle.js.LICENSE.txt` beside it) | 5.36.0 | Apache-2.0, with its NOTICE file beside it; bundled libraries MIT, BSD-3-Clause, and Apache-2.0 or MPL-2.0 (DOMPurify) (the API reference page, EXT-01, ADR 0064) |

## Fonts

| Component | Version | Licence | Used for |
|---|---|---|---|
| Inter Bold (The Inter Project Authors, Rasmus Andersson) | 4.1 | SIL Open Font License 1.1 | The text of annotation labels and badges (IMG-05, ADR 0055): `wwwroot/fonts/inter/Inter-Bold.woff2` for the editor, and embedded in Nabu.Infrastructure (TTF) for the server's renderer. The licence ships as `wwwroot/fonts/inter/OFL.txt` and `licenses/Inter-OFL.txt`. |

## Browser extension (bundled into the extension package)

| Component | Version | Licence |
|---|---|---|
| Bootstrap (CSS only, popup and settings pages) | 5.3.9 | MIT |

The extension package also contains `LICENSE` and this file.

## Windows desktop recorder (`desktop/`, shipped in the MSIX package)

The recorder is a separate solution (OSS-13, ADR 0068) and is not part of the server or its image. DevExpress is the
one component here that is not open source; see "The Windows desktop recorder" in README.md.

| Component | Licence | Used for |
|---|---|---|
| .NET 10 runtime and Windows Desktop (WPF), self-contained in the package | MIT | Runtime and windows |
| Microsoft.Windows.CsWin32 (build time only: generates the Win32 and COM declarations compiled into the recorder) | MIT | Hooks, UI Automation, capture and DPI calls (DSK-01 to DSK-04) |
| Microsoft.Windows.SDK.NET (C#/WinRT projection, WinRT.Runtime) | MIT | Windows.Graphics.Capture (DSK-03) |
| Duende.IdentityModel.OidcClient 7.1.1 (+ Duende.IdentityModel) | Apache-2.0 | OpenID Connect sign-in with PKCE through the system browser (DSK-06) |
| System.Security.Cryptography.ProtectedData | MIT | Encrypting the refresh token with DPAPI (DSK-06) |
| Microsoft.Extensions.Logging.Abstractions | MIT | Logging interfaces |
| SkiaSharp (+ `SkiaSharp.NativeAssets.Win32`) | MIT; native library bundles Skia (BSD-3-Clause) and others, as for the server | Encoding and blurring step screenshots on the computer (PRV-04) |
| DevExpress WPF v26.1 (DevExpress.Wpf.Core, Win11 themes, and the DevExpress libraries they need) | Commercial (DevExpress EULA), licensed to the maintainer; redistributed in the compiled app only, as the EULA allows | The recorder's windows and tray icon (DSK-14). Desktop only: never in the server, and not needed to build or test anything else (`desktop/Nabu.Recorder.Oss.slnf`) |

## Tests and tooling (not shipped)

| Component | Licence |
|---|---|
| xUnit.net v3 | Apache-2.0 |
| AwesomeAssertions | Apache-2.0 |
| NSubstitute | BSD-3-Clause |
| Testcontainers for .NET (with its SQL Server and Keycloak modules) | MIT |
| OpenTelemetry.Exporter.InMemory 1.21.0 | Apache-2.0 |
| Microsoft.AspNetCore.Mvc.Testing, Microsoft.NET.Test.Sdk | MIT |
| Microsoft.Extensions.TimeProvider.Testing | MIT |
| Mailpit (`axllent/mailpit` image, used as an SMTP catcher in tests) | MIT |
| Keycloak (`quay.io/keycloak/keycloak` image, an OpenID Connect provider in tests) | Apache-2.0 |
| Ollama (`ollama/ollama` image, a local AI server in the "AI with a real Ollama server" tests, WP-13) and the Qwen2.5 0.5B Instruct model (`qwen2.5:0.5b`, downloaded by that test, not redistributed) | MIT (Ollama), Apache-2.0 (the model) |
| PSScriptAnalyzer (checks the Windows install scripts in CI) | MIT |
| Testcontainers.Azurite 4.17.0, with Azurite (`mcr.microsoft.com/azure-storage/azurite` image, Azure Storage's emulator in tests) | MIT |
| dotnet-ef | MIT |
| CycloneDX for .NET 6.3.2 and @cyclonedx/cyclonedx-npm 7.0.1 (make the release SBOMs in CI, NFR-12) | Apache-2.0 |
| Chromium for the end-to-end tests (downloaded by Playwright) | BSD-3-Clause and others |
| Selenium WebDriver 4.54.0 (drives Firefox in the end-to-end tests, CAP-19; Selenium Manager is never run) | Apache-2.0 |
| geckodriver and Firefox (the end-to-end tests' Firefox: installed from Mozilla into the test runner image of `eng/airgap/run-e2e.sh`, DEP-12; not redistributed) | MPL-2.0 |
| Node.js (`node:22-bookworm-slim` image, builds the extension inside that test runner image) | MIT |
| Microsoft.AspNetCore.SignalR.Client | MIT |
| Deque.AxeCore.Playwright 4.14.0 (runs axe-core in the end-to-end tests' browser, A11Y-01; nothing leaves the test machine) | MIT |
| Deque.AxeCore.Commons 4.14.0, with the axe-core script it carries | MPL-2.0 |
| Newtonsoft.Json and System.IO.Abstractions (used by the axe packages) | MIT |
| Vite, Rolldown | MIT |
| TypeScript | Apache-2.0 |
| Vitest | MIT |
| happy-dom | MIT |
| fake-indexeddb | Apache-2.0 |
| @types/chrome | MIT |

## Container images (pulled or built by the administrator, not redistributed by Nabu)

| Image | Licence |
|---|---|
| mcr.microsoft.com/dotnet/aspnet, mcr.microsoft.com/dotnet/sdk (tag `10.0-resolute`, Ubuntu 26.04 LTS) | MIT (.NET); Ubuntu packages, OpenSSL 3.5 (Apache-2.0) among them, under their own licences |
| Chromium headless shell, installed into the Nabu image by Playwright for PDF export, with the Ubuntu libraries and fonts it needs | BSD-3-Clause and others (`/opt/playwright/chromium_headless_shell-*/*/LICENSE.headless_shell`); Ubuntu packages under their own licences |
| mcr.microsoft.com/mssql/server + mssql-server-fts (built from `eng/sqlserver` by the tests, CI and local development only; an install uses the operator's own SQL Server) | Microsoft SQL Server licence terms (accepted with `ACCEPT_EULA=Y` where the image is run) |
| cloudflare/cloudflared | Apache-2.0 |
