# syntax=docker/dockerfile:1
# DEP-12 (ADR 0054), v1.0 acceptance 15: everything the end-to-end suite (tests/Nabu.E2ETests) needs, in one
# image, so that it can run on a Docker network with no route to the internet: the built tests (which host Nabu on
# Kestrel inside the test process), Playwright's Chromium with its system libraries, Firefox and geckodriver for the
# Firefox test (CAP-19), Tesseract (PRV-10) and the extension's test builds. SQL Server runs in its own container on
# the same network (eng/airgap/docker-compose.e2e.yml, started by eng/airgap/run-e2e.sh). Building needs the internet;
# running does not. Linux x64 only, like Microsoft Edge and Chrome.
#
#   docker build -f eng/airgap/e2e.Dockerfile -t nabu-e2e:test .
#
# Behind a TLS-inspecting proxy, add --secret id=extra_ca,src=/path/to/proxy-ca.crt (as for deploy/Dockerfile).
ARG DOTNET_VERSION=10.0

# The extension's test builds (dist/e2e for Chromium and Edge, dist/e2e-firefox), as CI builds them.
FROM node:22-bookworm-slim AS extension
WORKDIR /src/src/extension
COPY src/extension/package.json src/extension/package-lock.json ./
RUN --mount=type=secret,id=extra_ca,required=false \
    if [ -s /run/secrets/extra_ca ]; then export NODE_EXTRA_CA_CERTS=/run/secrets/extra_ca; fi \
    && npm ci --no-audit --no-fund
COPY src/extension/ ./
RUN npm run build:e2e

# The tests, built as CI builds them. Only what a test run reads is kept, under /out, in the same paths as in the
# repository (the tests find the repository by Nabu.sln, and serve Nabu's static files from src/Nabu.Web). The NuGet
# packages (several gigabytes) are removed in the same step, so that no layer keeps them.
FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
RUN --mount=type=secret,id=extra_ca,required=false \
    if [ -s /run/secrets/extra_ca ]; then \
        cp /run/secrets/extra_ca /usr/local/share/ca-certificates/extra-ca.crt && update-ca-certificates; \
    fi
WORKDIR /src
COPY global.json nuget.config Directory.Build.props Directory.Build.targets Directory.Packages.props .editorconfig Nabu.sln LICENSE THIRD-PARTY-NOTICES.md ./
COPY src/Nabu.Core/ src/Nabu.Core/
COPY src/Nabu.Infrastructure/ src/Nabu.Infrastructure/
COPY src/Nabu.Web/ src/Nabu.Web/
COPY tests/Nabu.E2ETests/ tests/Nabu.E2ETests/
# LibMan fetches the front-end libraries during the build (ADR 0007), into src/Nabu.Web/wwwroot/lib.
RUN dotnet build tests/Nabu.E2ETests/Nabu.E2ETests.csproj -c Release \
    && bin=tests/Nabu.E2ETests/bin/Release/net10.0 \
    && find "$bin/runtimes" -mindepth 1 -maxdepth 1 ! -name linux-x64 ! -name linux ! -name unix -exec rm -rf {} + \
    && mkdir -p /out/src/Nabu.Web/obj/Release/net10.0 /out/tests/Nabu.E2ETests/bin/Release \
    && cp Nabu.sln /out/ \
    && tar -C src/Nabu.Web --exclude=./bin --exclude=./obj -cf - . | tar -C /out/src/Nabu.Web -xf - \
    && cp -a src/Nabu.Web/obj/Release/net10.0/compressed /out/src/Nabu.Web/obj/Release/net10.0/ \
    && cp -a "$bin" /out/tests/Nabu.E2ETests/bin/Release/ \
    && rm -rf /root/.nuget /root/.local/share/NuGet /tmp/* /src/src /src/tests

FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION}
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    PLAYWRIGHT_BROWSERS_PATH=/opt/playwright \
    SE_AVOID_STATS=true
RUN --mount=type=secret,id=extra_ca,required=false \
    if [ -s /run/secrets/extra_ca ]; then \
        cp /run/secrets/extra_ca /usr/local/share/ca-certificates/extra-ca.crt && update-ca-certificates; \
    fi

# Tesseract reads the screenshots in the strict-mode tests (PRV-04, PRV-10). Firefox comes from Mozilla's own package
# repository (Ubuntu's "firefox" package is only a way to the snap, which does not run in a container), checked against
# Mozilla's signing key; geckodriver from Mozilla's release, checked against its hash. Playwright's driver needs
# libatomic, which the aspnet image does not have.
ARG MOZILLA_SIGNING_FINGERPRINT=35BAA0B33E9EB396F59CA838C0BA5CE6DC6315A3
ARG GECKODRIVER_VERSION=0.36.0
ARG GECKODRIVER_SHA256=0bde38707eb0a686a20c6bd50f4adcc7d60d4f73c60eb83ee9e0db8f65823e04
RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates curl gnupg libatomic1 tesseract-ocr tesseract-ocr-eng \
    && install -d -m 0755 /etc/apt/keyrings \
    && curl -fsSL https://packages.mozilla.org/apt/repo-signing-key.gpg -o /etc/apt/keyrings/packages.mozilla.org.asc \
    && gpg -n -q --import --import-options import-show /etc/apt/keyrings/packages.mozilla.org.asc | grep -q "$MOZILLA_SIGNING_FINGERPRINT" \
    && echo "deb [signed-by=/etc/apt/keyrings/packages.mozilla.org.asc] https://packages.mozilla.org/apt mozilla main" > /etc/apt/sources.list.d/mozilla.list \
    && printf 'Package: *\nPin: origin packages.mozilla.org\nPin-Priority: 1000\n' > /etc/apt/preferences.d/mozilla \
    && apt-get update \
    && apt-get install -y --no-install-recommends firefox \
    && curl -fsSL -o /tmp/geckodriver.tar.gz "https://github.com/mozilla/geckodriver/releases/download/v${GECKODRIVER_VERSION}/geckodriver-v${GECKODRIVER_VERSION}-linux64.tar.gz" \
    && echo "${GECKODRIVER_SHA256}  /tmp/geckodriver.tar.gz" | sha256sum -c - \
    && tar -xzf /tmp/geckodriver.tar.gz -C /usr/local/bin geckodriver \
    && rm -rf /var/lib/apt/lists/* /tmp/*

# Playwright's Chromium (the full browser, which loads extensions, and the headless shell Nabu prints PDFs with), with
# their system libraries and fonts, from the Playwright driver the tests were built with. The driver is copied on its
# own first, so that changing the tests does not download the browsers again.
COPY --from=build /out/tests/Nabu.E2ETests/bin/Release/net10.0/.playwright /src/tests/Nabu.E2ETests/bin/Release/net10.0/.playwright
RUN --mount=type=secret,id=extra_ca,required=false \
    if [ -s /run/secrets/extra_ca ]; then export NODE_EXTRA_CA_CERTS=/run/secrets/extra_ca; fi \
    && driver=/src/tests/Nabu.E2ETests/bin/Release/net10.0/.playwright \
    && "$driver/node/linux-x64/node" "$driver/package/cli.js" install --with-deps chromium \
    && rm -rf /var/lib/apt/lists/* /tmp/*

WORKDIR /src
COPY --from=build /out/ ./
COPY --from=extension /src/src/extension/dist/e2e src/extension/dist/e2e
COPY --from=extension /src/src/extension/dist/e2e-firefox src/extension/dist/e2e-firefox

# The suite runs in xUnit's own runner, which needs only the .NET runtime (dotnet test would need the SDK and the
# NuGet packages). Options after the image name are the runner's, for example -class Nabu.E2ETests.WebAppTests.
# NABU_TEST_SQL_SERVER (an administrator's connection string to the SQL Server container) is set by the Compose file;
# the TRX report goes to /results, which run-e2e.sh mounts from the host.
ENTRYPOINT ["dotnet", "tests/Nabu.E2ETests/bin/Release/net10.0/Nabu.E2ETests.dll", "-noColor", "-result-trx", "/results/airgap-e2e.trx"]
