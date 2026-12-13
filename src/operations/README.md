# Backend verification and operations

Run `src/operations/verify.sh` from any directory, or `src/windows-dev/verify.ps1` from PowerShell on Windows. These use the repository-pinned SDK, restore/build the actual solution, check formatting, run every suite, validate individual TRX records and suite discovery, and check the diff. Reports and temporary files default to ignored directories under `src/TestResults` so upload tests do not depend on a small system temporary volume. Generated reports, extracted content, keys and prepared datasets must stay outside Git. Python 3 is required for report validation. See the [Windows run guide](../windows-dev/README.md).

The service fixtures start disposable Testcontainers by default. On a host without Docker, use **dedicated disposable infrastructure only**, with an account allowed to create/drop databases. Tests create unique databases and apply the real migrations. Chat requires a writable MongoDB replica set. Supply `AUTH_TEST_DATABASE`, `CHAT_TEST_DATABASE`, `FILE_TEST_DATABASE`, `CHAT_TEST_MONGO`, `FILE_TEST_MONGO`, and `CRA_TEST_POSTGRES`/`CRA_TEST_MONGO` for the new acceptance suite. Values are connection strings/URIs and must come from protected environment settings. Never supply production stores. See [acceptance coverage](../CRA.IntegrationTests/README.md). Native test stores establish provider semantics; they do not validate container packaging.

## Deployment and readiness

Use [the local deployment guide](../docker/README.md) and the optional [monitoring overlay](../docker/monitoring/README.md). Generate ignored file-backed secrets; configure real sms.ir and public signing keys, exact frontend origins, trusted ingress addresses and the separate Python RAG runtime/checkout. Apply reviewed Auth, Chat and File migrations through explicit jobs before starting APIs. Phase 7 adds nullable `TraceParent` columns to Auth outbox, File outbox and File work; deploy these additive migrations **before** new worker/API binaries. Chat's optional Mongo field is compatible with existing documents. Historical pending entries without context remain deliverable. No startup replica performs migrations.

Reference production manifests and release workflows live under `deploy/kubernetes` and `.github/workflows`; deployment and load acceptance still require the target environment. Use one Chat API replica until a tested SignalR backplane/sticky-connection topology is supplied. Redis's presence does not establish scale-out. Gateway rate limits are per instance; Auth's database-backed OTP limits remain distributed. Do not increase replicas or claim cluster-wide edge limits without coordinating that policy.

The gateway `/live` checks the process and `/ready` checks downstream readiness, including Chat's Python runtime and index prerequisites. Use `rag_bridge.py --rag-root <checkout> --diagnose` for actionable local prerequisite failures, then `--check`. Neither check proves live model accessibility or retrieval quality. The current Python bridge supports only the existing shared corpus and rejects private attachments. File HTTP ingestion is optional and requires a separately implemented provider; it is not part of this graph's setup.

## Operator recovery

- For 5xx/readiness failures, correlate sanitized stdout JSON `CorrelationId` and W3C trace/span IDs, check service-owned stores, then upstream health. Use `/live` separately to distinguish process health. Metrics labels contain bounded operational dimensions; never add user/file/session/request IDs or content.
- For queued or quarantined File work, follow the [File recovery procedure](../CRA.FileService/README.md). Preserve original message IDs, extraction generation, hashes and owner. `Extracted` is not `Ready`; only a matching ingestion acknowledgment makes a document ready. Avoid manually changing statuses to clear a queue.
- For stale Chat projections, follow the [projection rebuild procedure](../CRA.ChatService/README.md). MongoDB remains authoritative. Reconnection retrieves committed history; interrupted partial assistant output is not committed.
- For OTP/refresh failures or key rotation, follow the [Auth procedure](../CRA.AuthService/README.md). Never log or reuse OTPs or expose refresh hashes. Rotate key IDs with the documented overlap.
- For broker faults, inspect queue depth, consumer readiness, retries and dead-letter queues. Broker queue depth excludes pending SQL/Mongo outboxes. Preserve their identities during replay. Auth/File/Chat workers restore bounded persisted W3C parent IDs on dispatch; old work starts a new trace.
- For low disk alerts, verify the exporter describes the actual volume host. Review retention and storage usage. Never delete authoritative Docker volumes to repair telemetry. Monitoring stores have independent retention.

## Security verification map

| Boundary | Durable automated evidence |
| --- | --- |
| OTP abuse, expiry, verification and refresh replay/races | Auth handler/domain/provider/API and real PostgreSQL suites |
| RS256, issuer/audience, lifetime/skew, wrong algorithm/key, claims | Auth JWT contracts and Gateway/Chat/File endpoint suites |
| REST/SignalR ownership, foreign attachments, deletion and late acknowledgment | Chat/File suites and cross-service acceptance tests |
| Multipart limit/type/signature, quarantine, scanner failure, extraction bounds | File contracts, API and real GridFS workflows |
| Exact CORS, gateway rate limit isolation, forwarded headers and query credentials | Gateway and shared API transport suites |
| Bounded SSE parsing, completion, cancellation, partial errors and reconnect | Chat contracts, functional hub tests and acceptance suite |
| Telemetry privacy, native messaging context and durable parent handoff | Shared tracing tests, native in-memory transport contract and real-store outbox tests |

These are backend acceptance checks with controlled SMS/scanner/RAG peers. They establish neither live provider availability nor Persian retrieval/model quality. The [monitoring procedure](../docker/monitoring/README.md) lists real broker/Grafana/OTLP/external-exporter gates. No outbound alert delivery is configured.

## Performance and API documentation

Npgsql connection pooling is enabled by the existing provider, with separate service connection strings; Mongo clients and the MassTransit bus are retained by their owning singleton services. Mongo's driver shares equivalent cluster/pool settings. Keep total per-replica pool budgets below server limits and measure saturation/queueing before changing pool sizes. Existing Chat client selection/connect/socket timeouts, bounded HTTP concurrency and consumer prefetch remain in effect. No database pool, HNSW, vLLM batching or GPU throughput improvement is claimed without representative load measurements. HNSW/vLLM/Python concurrency tuning belongs to the external RAG owner under ADR 0004.

Start Gateway **and Auth/Chat/File** in Development to use Gateway `/swagger/index.html`. The three exact GET `/docs/{auth|chat|files}/openapi.json` routes proxy service-owned specs; the File public spec excludes internal extraction/acknowledgment operations. Production does not publish these docs routes. Internal operators retain the full File spec directly in Development. Swagger is already an installed dependency; this phase adds no new API documentation package. SignalR and the external RAG protocol are documented in their service runbooks.

Apply [ADR 0007](../../docs/adr/0007-testing-and-observability.md) with the earlier accepted authority/integration decisions. No retention duration, tenancy, production scale or model/provider migration is introduced.
