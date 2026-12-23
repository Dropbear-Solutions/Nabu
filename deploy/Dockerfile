# syntax=docker/dockerfile:1
# The Nabu web server. docker-compose.yml builds it from the repository root; to build it by hand:
#   docker build -f deploy/Dockerfile -t nabu .
# Building behind a TLS-inspecting proxy? Add: --secret id=extra_ca,src=/path/to/proxy-ca.crt
ARG DOTNET_VERSION=10.0
# NFR-09 (ADR 0087): Ubuntu 26.04 LTS ("resolute"), for its OpenSSL 3.5, which has post-quantum ML-KEM (FIPS 203).
ARG DOTNET_IMAGE_TAG=${DOTNET_VERSION}-resolute

FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_IMAGE_TAG} AS build
WORKDIR /src
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
RUN --mount=type=secret,id=extra_ca,required=false \
    if [ -s /run/secrets/extra_ca ]; then \
        cp /run/secrets/extra_ca /usr/local/share/ca-certificates/extra-ca.crt && update-ca-certificates; \
    fi
COPY global.json nuget.config Directory.Build.props Directory.Build.targets Directory.Packages.props .editorconfig ./
COPY src/Nabu.Core/Nabu.Core.csproj src/Nabu.Core/
COPY src/Nabu.Infrastructure/Nabu.Infrastructure.csproj src/Nabu.Infrastructure/
COPY src/Nabu.Web/Nabu.Web.csproj src/Nabu.Web/
# Publish for the image's own platform only, so the native libraries of other platforms are left out.
ARG TARGETARCH
RUN dotnet restore src/Nabu.Web/Nabu.Web.csproj -r "linux-$([ "$TARGETARCH" = arm64 ] && echo arm64 || echo x64)"
COPY src/ src/
COPY LICENSE THIRD-PARTY-NOTICES.md ./
ARG VERSION=0.5.0
RUN dotnet publish src/Nabu.Web/Nabu.Web.csproj -c Release -o /app --no-restore --self-contained false \
        -r "linux-$([ "$TARGETARCH" = arm64 ] && echo arm64 || echo x64)" -p:Version=${VERSION} -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_IMAGE_TAG} AS runtime
ARG VERSION=0.5.0
LABEL org.opencontainers.image.title="Nabu" \
      org.opencontainers.image.description="Self-hosted step-by-step guide recorder" \
      org.opencontainers.image.licenses="AGPL-3.0-only" \
      org.opencontainers.image.source="https://github.com/benringrose/Nabu" \
      org.opencontainers.image.version="${VERSION}"
ENV ASPNETCORE_HTTP_PORTS=8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    Storage__LocalDisk__RootPath=/data/blobs \
    Backup__Path=/backups
WORKDIR /app
COPY --from=build /app ./
# "nabu <command>" runs one of Nabu's operator commands with the container's own settings, for example
#   docker compose exec web nabu jobs list
# It is the same as "dotnet Nabu.Web.dll <command>", the image's entry point (docs/install.md, "Nabu's commands").
COPY --chmod=755 <<'EOF' /usr/local/bin/nabu
#!/bin/sh
set -eu
if [ "$#" -eq 0 ]; then
    echo "Usage: nabu <command> [arguments]" >&2
    echo "Commands: backup, restore <name> --yes, storage migrate [--from <store>] --to <store>, workspace export|import," >&2
    echo "user export|erase|reset-2fa|sign-out, jobs list|retry, honey-traps list|unblock|new-token|test, db provision," >&2
    echo "--migrate-only. See docs/install.md." >&2
    exit 2
fi
cd /app
exec dotnet /app/Nabu.Web.dll "$@"
EOF
# EXP-01: PDFs are printed by Chromium's headless shell. The Playwright driver published with the app installs the
# build that matches it, with the system libraries and fonts it needs. The app's user must be able to run both the
# driver (its node binary is published as rwxr--r--) and the browser. The driver's node binary needs libatomic, which
# the aspnet image does not have. Set Export__PdfEnabled=false to do without PDF export; the other exports need no browser.
ENV PLAYWRIGHT_BROWSERS_PATH=/opt/playwright
RUN --mount=type=secret,id=extra_ca,required=false \
    if [ -s /run/secrets/extra_ca ]; then export NODE_EXTRA_CA_CERTS=/run/secrets/extra_ca; fi \
    && apt-get update && apt-get install -y --no-install-recommends libatomic1 \
    && /app/.playwright/node/linux-*/node /app/.playwright/package/cli.js install --with-deps --only-shell chromium \
    && rm -rf /var/lib/apt/lists/* /tmp/* \
    && chmod -R a+rX /opt/playwright /app/.playwright
# PRV-10 (ADR 0042): screenshots are read on the server by the tesseract program (Apache-2.0) with its English data;
# add packages such as tesseract-ocr-deu for other languages (and set Redaction__Ocr__Languages=eng+deu).
RUN apt-get update \
    && apt-get install -y --no-install-recommends tesseract-ocr tesseract-ocr-eng \
    && rm -rf /var/lib/apt/lists/*
# Runs as the image's built-in non-root "app" user ($APP_UID), which owns the stored files and the backups.
RUN mkdir -p /data/blobs /backups && chown -R "$APP_UID:$APP_UID" /data /backups
USER $APP_UID
# Listens on 8080 inside the Docker network only: docker-compose.yml publishes no host port, and cloudflared is the way in.
EXPOSE 8080
VOLUME ["/data/blobs"]
HEALTHCHECK --interval=30s --timeout=10s --start-period=90s --retries=3 CMD ["dotnet", "Nabu.Web.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "Nabu.Web.dll"]
