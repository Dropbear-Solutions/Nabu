# 54. Air-gapped operation, and how it is tested

- Status: Accepted
- Date: 2026-12-07
- Requirement: DEP-12
- Builds on: ADR 0007 (no CDN: client libraries served by Nabu), ADR 0042 (OCR on the server), ADR 0052 (Windows
  Server), ADR 0053 (OpenTelemetry off unless switched on); gap report conflict C16

## Context

DEP-12 asks that Nabu install and run with no outbound internet. Most of it was true by design already: client
libraries are part of the image, there is no telemetry, OCR (Tesseract) and PDF printing (Chromium) run inside the
image, and Chromium prints with no network at all. It had never been checked on a network that really has no route
out, and a regression (a font from a CDN, a call home, a license check in a new dependency) would go unnoticed. C16
notes that Microsoft sign-in, Graph email and cloud AI need the internet by nature.

## Decision

- **What "air-gapped" means for Nabu:** after the images (Docker) or the package and Hosting Bundle (Windows) are on
  the server, no feature needs a host outside the organisation's network, except the ones that are by nature cloud
  services: "Sign in with Microsoft" and Graph email. Local accounts, any OpenID Connect provider on the network, and
  SMTP cover them. AI features (from v1.0) will offer a local provider (Ollama) for the same reason.
- **Getting the software in:** `docker save` and `docker load` for the images; the Windows install script downloads
  nothing and takes the Hosting Bundle as a file (ADR 0052).
- **The test runs the real deployment on networks with no route out.** `eng/airgap/run.sh` starts Nabu with its own
  Compose file plus `docker-compose.airgap.yml`, which makes every network `internal` and adds Mailpit in place of the
  organisation's mail server. It first proves the isolation (a connection to a public address must fail), then
  `eng/airgap/scenario.py` (Python standard library only) runs from a container on the same network, where the TLS
  proxy would be: the first account with the setup code from the log, a personal access token, a recording uploaded
  through the extension's API whose screenshot holds an email address that only OCR can find, a PDF export, and an
  invitation that must arrive at Mailpit. CI runs it on every pull request.
- **Throwaway secrets are made at run time** (`openssl rand`), so nothing secret is committed for the test.

## Consequences

- A dependency or change that needs the internet at runtime fails CI, in the features people use first.
- The test covers Docker; the Windows install is checked for downloads by its own workflow, which gives it every file.
- Sign-in through an identity provider on the internal network is covered by the Keycloak integration tests (SEC-04);
  the air-gapped test signs in with a local account.

## Alternatives considered

- **Blocking outbound traffic with iptables on the CI runner.** Also blocks the runner's own connection to GitHub, and
  depends on the runner's firewall setup; Docker's internal networks isolate exactly Nabu's containers.
- **Asserting on the absence of outbound connections in the integration tests.** The test host runs Nabu inside the
  test process, not the image, so it would miss what the image adds (fonts, Chromium, Tesseract).
