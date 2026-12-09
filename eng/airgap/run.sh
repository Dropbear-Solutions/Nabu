#!/usr/bin/env bash
# DEP-12 (ADR 0054): installs Nabu with its own Compose file on Docker networks that have no route outside Docker, then
# goes through day one with eng/airgap/scenario.py: the first account, an API token, a recorded guide whose screenshot
# is read on the server (OCR), a PDF export and an invitation by email to the local mail server.
#
# Building and pulling the images needs the internet, as on any install (an air-gapped server receives them as files:
# docker save, then docker load). Nothing after that does. Usage: eng/airgap/run.sh
# Behind a TLS-inspecting proxy, set NABU_BUILD_CA to the proxy's CA certificate for the image build (deploy/Dockerfile).
set -euo pipefail

cd "$(dirname "$0")/../../deploy"
export COMPOSE_PROJECT_NAME=nabu-airgap

# Throwaway passwords, made here: nothing secret is committed (the CI secrets check).
env_file="$(mktemp)"
cat > "$env_file" <<EOF
MSSQL_ACCEPT_EULA=Y
MSSQL_PID=Express
MSSQL_SA_PASSWORD=Ag1-$(openssl rand -hex 12)
NABU_DB_PASSWORD=Nb2-$(openssl rand -hex 12)
PublicBaseUrl=https://nabu.airgap.test
Proxy__Mode=nginx
Authentication__Microsoft__Enabled=false
Email__Provider=Smtp
Email__FromAddress=nabu@airgap.test
Email__Smtp__Host=mailpit
Email__Smtp__Port=1025
Email__Smtp__Security=None
NABU_IMAGE=nabu-airgap
NABU_VERSION=test
EOF

compose() { docker compose --env-file "$env_file" -f docker-compose.yml -f docker-compose.airgap.yml "$@"; }
cleanup() {
  status=$?
  if [ "$status" -ne 0 ]; then
    echo "--- web server log ---"
    compose logs --no-color web 2>/dev/null | tail -n 200 || true
  fi
  compose --profile airgap down --volumes --remove-orphans >/dev/null 2>&1 || true
  rm -f "$env_file"
  exit "$status"
}
trap cleanup EXIT

echo "==> Building and pulling the images (the only step with the internet)"
compose build sqlserver
if [ -n "${NABU_BUILD_CA:-}" ]; then
  docker build --secret "id=extra_ca,src=$NABU_BUILD_CA" -f Dockerfile -t nabu-airgap:test ..
else
  compose build web
fi
# Images already here (loaded from a file, as on an air-gapped server) are used as they are.
for image in axllent/mailpit:latest python:3.13-alpine; do
  docker image inspect "$image" >/dev/null 2>&1 || docker pull "$image"
done

echo "==> Starting Nabu on networks with no route outside Docker"
compose up -d sqlserver provision web mailpit

echo "==> Checking that nothing on Nabu's network reaches the internet"
if compose --profile airgap run --rm --no-deps airgap-test python3 -c "import socket; socket.create_connection(('1.1.1.1', 443), 5)" >/dev/null 2>&1; then
  echo "FAILED: the network reaches the internet, so this test would prove nothing." >&2
  exit 1
fi

echo "==> Waiting for the one-time setup code in the web server's log"
code=""
for _ in $(seq 1 100); do
  code="$(compose logs --no-color web 2>/dev/null | grep -o 'one-time setup code: [0-9A-Z-]*' | tail -n 1 | awk '{print $4}')" || true
  [ -n "$code" ] && break
  sleep 3
done
if [ -z "$code" ]; then
  echo "FAILED: the web server never logged a setup code." >&2
  exit 1
fi

NABU_SETUP_CODE="$code" compose --profile airgap run --rm --no-deps airgap-test
