#!/usr/bin/env bash
# DEP-12 (ADR 0054), v1.0 acceptance 15: runs the whole end-to-end suite (tests/Nabu.E2ETests: the web app, the
# extension in Chromium, the extension in Firefox, accessibility, exports) on a Docker network with internal: true,
# so nothing in it has a route outside Docker. The test runner image (eng/airgap/e2e.Dockerfile) holds the built tests,
# the browsers and Tesseract; SQL Server runs next to it (eng/airgap/docker-compose.e2e.yml).
#
# Building the images needs the internet; nothing after that does. Usage: eng/airgap/run-e2e.sh [xUnit runner options]
# for example eng/airgap/run-e2e.sh -class Nabu.E2ETests.AccessibilityTests to run some of the suite (-? lists them).
# The TRX report is written to TestResults/airgap-e2e (or NABU_E2E_RESULTS).
# Behind a TLS-inspecting proxy, set NABU_BUILD_CA to the proxy's CA certificate; where containers reach the internet
# only through the host's network, set NABU_BUILD_NETWORK=host. Set NABU_E2E_SKIP_BUILD=1 to use images already built.
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../.." && pwd)"
export COMPOSE_PROJECT_NAME=nabu-airgap-e2e
export NABU_E2E_RESULTS="${NABU_E2E_RESULTS:-$root/TestResults/airgap-e2e}"
mkdir -p "$NABU_E2E_RESULTS"

# A throwaway password, made here: nothing secret is committed (the CI secrets check).
MSSQL_SA_PASSWORD="E2e-$(openssl rand -hex 12)-Aa1"
export MSSQL_SA_PASSWORD

compose() { docker compose -f "$here/docker-compose.e2e.yml" "$@"; }
cleanup() {
  status=$?
  if [ "$status" -ne 0 ]; then
    echo "--- SQL Server log (last lines) ---"
    compose logs --no-color sqlserver 2>/dev/null | tail -n 40 || true
  fi
  compose down --volumes --remove-orphans >/dev/null 2>&1 || true
  exit "$status"
}
trap cleanup EXIT

if [ "${NABU_E2E_SKIP_BUILD:-}" != "1" ]; then
  echo "==> Building SQL Server and the test runner (the only step with the internet)"
  build=(docker build)
  [ -n "${NABU_BUILD_NETWORK:-}" ] && build+=(--network "$NABU_BUILD_NETWORK")
  [ -n "${NABU_BUILD_CA:-}" ] && build+=(--secret "id=extra_ca,src=$NABU_BUILD_CA")
  "${build[@]}" -t nabu-sqlserver-fts:2025 "$root/deploy/sqlserver"
  "${build[@]}" -f "$root/eng/airgap/e2e.Dockerfile" -t "${NABU_E2E_IMAGE:-nabu-e2e:test}" "$root"
fi

echo "==> Starting SQL Server on a network with no route outside Docker"
compose up -d --wait sqlserver

echo "==> Checking that nothing on the test network reaches the internet"
if compose run --rm --no-deps --entrypoint bash e2e -c 'timeout 10 bash -c "exec 3<>/dev/tcp/1.1.1.1/443"' >/dev/null 2>&1; then
  echo "FAILED: the network reaches the internet, so this run would prove nothing." >&2
  exit 1
fi
if compose run --rm --no-deps --entrypoint bash e2e -c 'timeout 10 curl -s -o /dev/null https://www.microsoft.com' >/dev/null 2>&1; then
  echo "FAILED: the test runner reached www.microsoft.com." >&2
  exit 1
fi

echo "==> Running the end-to-end suite with no route to the internet"
compose run --rm --no-deps e2e "$@"
