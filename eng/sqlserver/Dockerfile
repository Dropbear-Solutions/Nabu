# syntax=docker/dockerfile:1
# SQL Server 2025 with Full-Text Search (LIB-02).
# Microsoft's mssql/server image does not include the mssql-server-fts package, so this image adds it.
# The integration, end-to-end and performance tests (Testcontainers), CI and local development build it; Nabu does not
# redistribute SQL Server binaries. A production install uses your own SQL Server (deploy/.env, SQL_CONNECTION_STRING).
#
# Building behind a TLS-inspecting proxy? Pass its CA certificate as a build secret:
#   docker build --secret id=extra_ca,src=/path/to/proxy-ca.crt eng/sqlserver
FROM mcr.microsoft.com/mssql/server:2025-latest

USER root
# Ubuntu's mirrors fail a build now and then, for instance part-way through a sync ("File has unexpected size ... Mirror
# sync in progress?"), and it clears within minutes: apt retries each download, and apt_update tries again after a wait.
RUN --mount=type=secret,id=extra_ca,required=false \
    set -eux; \
    echo 'Acquire::Retries "5";' > /etc/apt/apt.conf.d/80-nabu-retries; \
    apt_update() { for wait in 15 30 60 0; do apt-get update && return 0; [ "$wait" -gt 0 ] || return 1; sleep "$wait"; done; }; \
    if [ -s /run/secrets/extra_ca ]; then \
        cp /run/secrets/extra_ca /usr/local/share/ca-certificates/extra-ca.crt && update-ca-certificates; \
    fi; \
    apt_update; \
    apt-get install -y --no-install-recommends curl ca-certificates gnupg; \
    curl -fsSL https://packages.microsoft.com/keys/microsoft.asc | gpg --batch --yes --dearmor -o /usr/share/keyrings/microsoft-prod.gpg; \
    . /etc/os-release; \
    echo "deb [arch=amd64 signed-by=/usr/share/keyrings/microsoft-prod.gpg] https://packages.microsoft.com/ubuntu/${VERSION_ID}/mssql-server-2025 ${VERSION_CODENAME} main" \
        > /etc/apt/sources.list.d/mssql-server-2025.list; \
    apt_update; \
    apt-get install -y --no-install-recommends mssql-server-fts; \
    apt-get purge -y --auto-remove gnupg; \
    rm -f /usr/local/share/ca-certificates/extra-ca.crt; update-ca-certificates --fresh >/dev/null; \
    rm -rf /var/lib/apt/lists/* /etc/apt/apt.conf.d/80-nabu-retries

# DEP-09 (ADR 0051): the backup volume, shared with Nabu's tools container: both write there, as different users.
RUN mkdir -p /backups && chmod 1777 /backups

USER mssql
