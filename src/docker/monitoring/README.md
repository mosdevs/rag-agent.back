# Local monitoring and operational acceptance

This optional overlay connects the existing Gateway/Auth/Chat/File OTLP exporters to an OpenTelemetry Collector, Prometheus, Tempo and a provisioned Grafana dashboard. It follows the service-owned structure and the external Python boundary in [ADR 0004](../../../docs/adr/0004-external-python-rag-integration.md). It deploys no .NET RAG API or GPU/model service.

## Start and stop

Use Compose 2.20+ and complete the base [Docker runbook](../README.md), including local secrets and reviewed migrations. From the **repository root**, generate only the additional Grafana bootstrap secret, then validate/start the overlay:

```sh
sh src/docker/monitoring/prepare-secret.sh
docker compose --env-file .env -f src/docker/compose.yml -f src/docker/monitoring/compose.yml config -q
docker compose --env-file .env -f src/docker/compose.yml -f src/docker/monitoring/compose.yml up -d --build
```

The first Compose file must be `src/docker/compose.yml`: overlay mount paths are relative to it. Do not combine this overlay with the root include wrapper; use the two files above. Preserve `CRA_SECRET_DIRECTORY` if set during base secret generation. The helper refuses to overwrite an existing password. Grafana reads the file only when initializing its database; changing the file later does not rotate a stored Grafana credential.

Open `http://localhost:3000`, sign in as `cra-admin` using the ignored `src/.docker/secrets/grafana_admin_password` file (or the configured secret directory), and open **CRA → CRA Backend Operations**. Do not paste that password in issue reports. Anonymous sign-in and account creation are disabled. Grafana is the sole monitoring port published to the host and binds only to `127.0.0.1`. Prometheus, Tempo, collector OTLP and broker metrics remain on private Docker networks. Never expose unauthenticated OTLP or internal metrics on a public listener. Plain internal gRPC is local Compose transport; production needs authenticated TLS and a reviewed collector trust boundary.

```sh
docker compose --env-file .env -f src/docker/compose.yml -f src/docker/monitoring/compose.yml stop grafana prometheus tempo otel-collector
```

Stopping monitoring does not remove authoritative application data. Named monitoring volumes preserve dashboard state, seven days/up to 2 GB of metrics, and 24 hours of traces. Trace storage has no byte cap: monitor disk space and adjust retention for actual traffic. Do not use `down -v` against the combined application stack to resolve monitoring issues. Recreate the backend services without the overlay when removing their OTLP override.

## Signals and privacy

| Signal | Producer / meaning | Prometheus series |
| --- | --- | --- |
| HTTP p50/p95/p99, request rates and 5xx | Native ASP.NET Core request duration; a streaming request lasts until its connection finishes | `http_server_request_duration_bucket`, `_count`, `_sum` |
| SignalR active transports | Native `Microsoft.AspNetCore.Http.Connections` meter, aggregated by service | `signalr_server_active_connections` |
| Remote RAG stream latency and outcomes | Chat's timed external SSE enumeration; includes transport, remote work and stream completion; `outcome=completed/cancelled/incomplete` | `cra_rag_pipeline_duration_seconds_bucket`, `cra_rag_requests_total` |
| RabbitMQ queue depth | Real `rabbitmq_prometheus` plugin; broker-wide ready/unacknowledged aggregates | `rabbitmq_queue_messages_ready`, `rabbitmq_queue_messages_unacked` |
| Python stage latency | **External producer required**; example bounded `stage=embedding/search/generation` histogram contract | `cra_rag_stage_duration_seconds_bucket` |
| GPU load | **External DCGM exporter required** on the authorized GPU host | `DCGM_FI_DEV_GPU_UTIL` (percent), or `DCGM_FI_DEV_GPU_UTIL_RATIO` (ratio) |
| Store-host disk free | **External node-exporter required** on the host owning the volumes | `node_filesystem_avail_bytes`, `_size_bytes`, `_readonly` |

The collector deliberately uses `UnderscoreEscapingWithoutSuffixes` for stable Prometheus names and copies only `service.name` to a `service_name` label. Histograms remain in seconds. Do not change translation without updating dashboards and alerts. Never add phone/user/session/document/request IDs, query tokens, prompts, extracted content or full URLs as metric labels. SQL/Mongo durable outboxes are separate from RabbitMQ queue depth; the broker panel does not show work still waiting in an outbox.

Canonical application logs are structured JSON on container stdout with validated correlation IDs and trace/span identity where an activity is active. OTLP log exports are accepted by the collector's `logs` pipeline and reduced to basic batch counts; they are **not stored or searchable in Grafana**. This avoids adding a duplicate log archive or printing verbose log attributes. Inspect the service logs through `docker compose ... logs --tail=100 auth-service chat-service file-service gateway`, observing the same privacy rules.

### External exporter prerequisites

`prometheus/targets/{external-rag,node-exporter,dcgm}.json` start as empty arrays. Empty panels and absent series mean **no data**, not zero duration/load/disk use. `prometheus/examples/` contains target shape examples using invalid placeholder hostnames; copy only after replacing them with trusted, reachable internal endpoints. The private monitoring network has no external egress. For exporters on another network, add a separately reviewed Compose network attachment and scrape configuration; do not publish the collector or broker to make it work.

The Python service must implement its own stage metrics and independently sanitize labels. The example stage metric is a proposed monitoring contract, not an existing Python endpoint or evidence of embedding/search/model execution. DCGM requires supported NVIDIA drivers/tooling and permissions on the GPU host; this overlay neither installs an exporter nor requests GPU access. Node-exporter must describe the **actual store host** and its mounted volumes, not just its own container filesystem. Scope it to authorized read-only host paths and a private scrape listener. TLS/authentication configuration for remote exporters must be reviewed with their owner rather than copying plain HTTP examples to a public network.

## Alerts and response

Prometheus evaluates six local alert rules. Grafana displays firing rules; outbound notification receivers and an Alertmanager deployment remain an explicit operational configuration step. There is no email, chat or paging delivery claim.

- `CraHttpErrorRate`: 5xx over 5% for five minutes with at least 20 requests per five-minute window. Follow service traces and store readiness; separate expected domain 4xx responses from server faults.
- `CraHttpLatency`: REST p95 above two seconds for ten minutes with the same traffic floor. Known `/hubs/**` and `/api/rag/ask` streaming routes are excluded; inspect connection pools and upstream health before raising timeouts.
- `CraTelemetryTargetDown`: configured collector/broker/optional exporter unreachable for two minutes. Empty optional target files create no target.
- `CraServiceTelemetryMissing`: a named backend has no HTTP samples for ten minutes. Send ordinary health/ready requests and inspect OTLP export before interpreting this as downtime; idle traffic may explain missing samples.
- `CraRabbitQueueBacklog`: more than 1000 broker-ready messages for ten minutes. Inspect consumers, dead letters, retries and quarantine. Preserve message/outbox identity during recovery.
- `CraDiskSpaceLow`: less than 10% available space for ten minutes on a writable non-ephemeral filesystem, from a real node-exporter. Inspect usage and retention; never delete authoritative store volumes.

Thresholds are conservative local starting points, not measured production SLOs. Review after representative load and define separate budgets for remote model streams. Infrastructure exporter absence does not establish disk/GPU health.

## Trace acceptance procedure

Generate an authorized synthetic flow through Gateway → Auth/Chat/File with controlled SMS/RAG providers and a disposable broker/store deployment. Use a validated `X-Correlation-ID` and collect the `traceparent`/trace ID from the service activity or JSON logs. In **Explore → Tempo**, look up that trace ID, then confirm gateway/server HTTP spans and MassTransit publish/send/receive/consume spans carry related W3C context. New Auth/File SQL outbox records, File processing work and Chat Mongo outbox records retain only the bounded W3C `traceparent`; background dispatch/processing restores that parent before native MassTransit publication. No baggage or `tracestate` is persisted. Legacy records without a stored parent begin a new trace. Inspect actual parentage and log correlation before claiming full Gateway → broker continuity.

Hold a real SignalR connection open and verify the active-connection series rises, then returns to baseline after disconnect. Run a successful and a cancelled/error remote SSE stream and verify duration buckets and bounded outcomes. Verify RabbitMQ `up=1` and queue series after publishing/consuming a synthetic event. Verify error/latency alert state with disposable injected failures; do not trigger failures against live user traffic. Record trace IDs without tokens or document bodies in acceptance notes. The deployment still needs the external Python HTTP/private-index prerequisites in Phase 4; no monitoring panel proves those capabilities.

## Reproducible configuration checks

With the **pinned matching binaries** available, run from the repository root:

```sh
otelcol-contrib validate --config=src/docker/monitoring/collector.yml
tempo -config.file=src/docker/monitoring/tempo.yml -config.verify=true
promtool check config --syntax-only src/docker/monitoring/prometheus/prometheus.yml
promtool check rules src/docker/monitoring/prometheus/alerts.yml
promtool test rules src/docker/monitoring/prometheus/alerts.test.yml
sh -n src/docker/monitoring/prepare-secret.sh
```

Container alternatives are `docker compose ... run --rm --no-deps otel-collector validate --config=/etc/otelcol/config.yml` and `docker compose ... run --rm --no-deps --entrypoint /bin/promtool prometheus check config /etc/prometheus/prometheus.yml`. Do not execute `docker compose config` without `-q` if a future override contains inline sensitive environment settings.

Verification performed on 2026-12-12: merged Compose validation; official image manifest/digest verification; pinned Collector 0.140.1 and Tempo 2.9.0 native configuration validation; Prometheus 3.8.1 configuration/rules and six alert behavior scenarios; YAML/JSON parsing and shell syntax. A disposable native loopback Collector → Tempo smoke check ingested synthetic OTLP metrics/traces, verified the dashboard's exported metric/label names, and read the synthetic trace back. This establishes configuration/wire compatibility, not a running Compose deployment. Docker daemon access was denied; Grafana provisioning/UI, live broker metrics, actual service-to-broker trace continuity, notifications, node/GPU exporters and real Python stage timings remain runtime acceptance gates.

Pinned image tags/digests: `otel/opentelemetry-collector-contrib:0.140.1`, `prom/prometheus:v3.8.1`, `grafana/grafana:12.3.1`, `grafana/tempo:2.9.0` (see overlay for immutable manifests). References: [Collector Prometheus exporter at 0.140.1](https://github.com/open-telemetry/opentelemetry-collector-contrib/blob/v0.140.1/exporter/prometheusexporter/README.md), [RabbitMQ 3.13.7 Prometheus plugin](https://github.com/rabbitmq/rabbitmq-server/blob/v3.13.7/deps/rabbitmq_prometheus/README.md), [Tempo 2.9.0 example](https://github.com/grafana/tempo/blob/v2.9.0/example/docker-compose/local/tempo.yaml), [Prometheus alert tests](https://prometheus.io/docs/prometheus/latest/configuration/unit_testing_rules/), [Grafana provisioning](https://grafana.com/docs/grafana/latest/administration/provisioning/), [DCGM exporter](https://github.com/NVIDIA/dcgm-exporter).

Pinned MassTransit native fault spans include immutable provider exception details; the backend excludes those fault spans from export. Normal messaging spans, native failure metrics and sanitized durable worker logs remain. This can leave gaps in fault traces and must not be interpreted as successful delivery.
