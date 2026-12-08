# 53. OpenTelemetry

- Status: Accepted
- Date: 2026-12-07
- Requirement: DEP-10
- Builds on: ADR 0011 (signed media addresses), ADR 0014 (background jobs), ADR 0016 (share links); gap report
  milestone M12

## Context

DEP-10 asks for observability that operators can plug into what they already run. Nabu logs to the console, which
every container platform collects. Traces and metrics need a standard way out, and three rules constrain it:

- Nothing may leave the server unless the operator asks (no telemetry by default, DEP-12 air-gapped installs).
- Secrets travel in some paths: share-link tokens (`/s/{token}`), invitation codes, signed media addresses. A trace
  backend must never receive them.
- Content and people's details stay out of telemetry, as they stay out of logs.

## Decision

- **OpenTelemetry with the OTLP exporter**, off unless `OpenTelemetry:Enabled` is true. The endpoint, protocol and
  headers come from the standard `OTEL_*` variables, so any collector works (OpenTelemetry Collector, Grafana Alloy,
  Jaeger, Seq, a cloud agent). No vendor exporter is bundled.
- **Traces:** ASP.NET Core requests (not `/health`), outgoing HTTP, SQL Server calls without their text, and a span
  per background job attempt with its type, attempt and outcome, from Nabu's own `ActivitySource` (`Nabu`).
- **Metrics:** ASP.NET Core, HTTP client and .NET runtime instruments, and Nabu's own meter: jobs finished (by type
  and outcome) and their duration, OCR duration, and guides generated.
- **Logs:** the same log records, exported with their structured values when telemetry is on.
- **No secrets in paths.** A processor replaces every request span's path with its route template (`/s/{token}`)
  before export, and drops query strings and full URLs; SQL statements are not recorded.

## Consequences

- An operator turns it on with two variables and sees requests, jobs and SQL in their own tools; with it off, the
  packages cost nothing but their size.
- Route templates make traces group naturally by endpoint, at the cost of not seeing which guide a slow request was
  for; logs (on the server) still say.
- New instruments go on Nabu's meter with low-cardinality tags only (types and outcomes, never IDs or names).

## Alternatives considered

- **Prometheus scraping.** Needs a port opened on the web container, which publishes none by design; OTLP pushes out
  instead, and a collector can still expose Prometheus.
- **Application Insights SDK.** Ties the product to one vendor and sends data to Microsoft by default.
- **Recording SQL text with parameters removed.** Useful for tuning, but statement text can still carry literal
  values; the database's own tools (Query Store) are the better place for that.
