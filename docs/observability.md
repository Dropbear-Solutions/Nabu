# Observability: logs, metrics and traces

Nabu writes its logs to the console, as every container does. It can also send traces, metrics and logs with
OpenTelemetry (OTLP) to a collector you run: Grafana Alloy, the OpenTelemetry Collector, Jaeger, Seq, or a cloud
service's agent (DEP-10, ADR 0053). Nothing is sent anywhere until you switch it on.

## Switching it on

In `deploy/web.env` (or the environment of your server):

```bash
Telemetry__Enabled=true
Telemetry__OtlpEndpoint=http://otel-collector:4317
```

- `Telemetry__OtlpEndpoint` names the collector. Left empty, the standard `OTEL_EXPORTER_OTLP_ENDPOINT` variable does,
  and without either the endpoint is `http://localhost:4317` (gRPC). The other standard `OTEL_*` variables (protocol,
  headers, timeouts) are read as the OpenTelemetry specification describes.
- `Telemetry__ServiceName` (default `nabu`) tells several Nabu servers apart.
- Servers set up before v1 may use `OpenTelemetry__Enabled` and `OpenTelemetry__ServiceName`, the old names. They still
  work, and win while they are set; Nabu warns at start-up until you move them.
- The collector must be reachable from the web container: put it on the same Docker network, or give its address.
  Nabu's containers publish no ports, so the collector receives and Nabu only sends.

## Prometheus

Nabu has no page for Prometheus to read (ADR 0053), but a collector can stand in between. `docker-compose.yml` makes an
internal network for this, `nabu-monitoring`, with no route in or out. Connect your monitoring containers to it:

- **Metrics:** run an OpenTelemetry Collector on the network with an OTLP receiver and the `prometheus` exporter, let
  Prometheus read that, and point `Telemetry__OtlpEndpoint` at the collector.
- **Health:** `http://nabu-web:8080/health/live` answers while Nabu runs, and `http://nabu-web:8080/health/ready` answers
  503 when it cannot reach its databases or its files.
- **The tunnel:** `http://nabu-cloudflared:2000/metrics` has cloudflared's own metrics.
  `cloudflared_tunnel_ha_connections` is normally 4, and 0 when nobody can reach Nabu.

Connect nothing else to this network: Nabu trusts the visitor's address that it is told from there (DEP-18).

## What is sent

| Kind | What |
|---|---|
| Traces | Every request (not `/health`), outgoing HTTP calls (Microsoft Graph, identity providers, AI, Cloudflare), SQL Server calls, and each attempt of each background job (`job guide.generate`, with its type, attempt and outcome). |
| Metrics | ASP.NET Core and HTTP client metrics, the .NET runtime (GC, thread pool), and Nabu's own: `nabu.jobs.finished` (by type and outcome; `failed` is a job that failed for good, listed by `jobs list`, see [install.md](install.md#background-work-that-failed-nfr-08)), `nabu.jobs.duration`, `nabu.ocr.duration`, `nabu.guides.generated` and `nabu.guides.imported` (by `nabu.import.format`: `pdf` or `word`). |
| Logs | The same log lines as the console, with their structured values. |

## What is never sent

- **Secrets in addresses.** A request's path is replaced by its route template before it leaves, so share-link tokens
  (`/s/{token}`), invitation codes and signed media addresses stay on the server. Query strings and full URLs are
  dropped.
- **SQL text and parameters.** SQL Server calls are recorded with their duration and database, not their statements.
- **Content and people.** Spans and metrics carry job types, outcomes and durations, never guide text, names or email
  addresses. Logs follow the rule the whole code base follows: no passwords, tokens or personal data in log messages.

## Trying it locally

The OpenTelemetry Collector's `debug` exporter prints what it receives, which is the quickest way to see what Nabu
sends:

```bash
docker run --rm -p 4317:4317 otel/opentelemetry-collector:latest
```

Then start Nabu with the two variables above, pointing at `http://localhost:4317`.
