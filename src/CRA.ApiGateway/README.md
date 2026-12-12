# API Gateway and integration

The YARP gateway is the public entry point. Keep the existing `CRA.*` and service `Api/Application/Domain/Infrastructure/Tests` boundaries; the gateway owns HTTP transport policies and never accesses service databases. Python remains the external RAG owner ([ADR 0004](../../docs/adr/0004-external-python-rag-integration.md)); the unused .NET RAG scaffold is not deployed.

## Public contract

| Request | Destination | Credential |
| --- | --- | --- |
| `POST /api/auth/otp/send`, `POST /api/auth/otp/verify` | Auth | Anonymous, IP rate limited |
| `POST /api/auth/refresh` | Auth | Refresh credential in body; no access JWT required |
| Other `/api/auth/**` | Auth | Valid user access JWT |
| `/api/chat/**` | Chat | Valid user access JWT |
| `/api/files/**` | File | Valid user access JWT |
| `POST /api/rag/ask` | External Python RAG | Valid user access JWT |
| `/hubs/chat` and its negotiation/transport subpaths | Chat | Valid user access JWT |
| `GET /live`, `GET /ready` | Gateway | Anonymous; operational network access |

File `/api/files/internal/**` and unpublished RAG ingestion, deletion, search and administration routes are excluded from the public edge. They use private service endpoints with their own scoped service credentials. Gateways and downstream services independently validate identity; forwarded `X-User-ID` is removed and never establishes ownership.

Access JWTs require RS256, the Auth public key/key ID, matching issuer/audience, expiry with 30 seconds of skew, and a nonempty UUID subject. Set `Gateway:Jwt:PreviousPublicKeys:<kid>` during a signing-key overlap. The gateway has no signing key. Send `Authorization: Bearer ...` on REST requests, hub negotiation and long polling. Query `access_token` authentication is accepted only on HTTPS `/hubs/chat` WebSocket/SSE transports; the gateway forwards the validated credential in Authorization and strips query credentials. Do not enable query-string request logging in any upstream ingress.

YARP forwards WebSocket upgrades and negotiation/subpaths without rewriting paths. Streaming response buffering is disabled; disconnect cancels upstream work. Cluster activity timeout is two minutes, so producers must send data/keep-alives before that idle period. SignalR's application protocol supplies keep-alives. Proxy retries are disabled: SMS, refresh, writes and partially emitted generation cannot be replayed safely.

## Configuration

See `appsettings.json` for `Gateway`, `ReverseProxy:Routes` and `ReverseProxy:Clusters`. Each cluster's configured destinations use normal DNS: Compose service names locally and service DNS names in Kubernetes. Kubernetes manifests and deployment remain later work. Origins must be exact scheme/host/port values, without paths or trailing slash. An empty origin list permits no browser origin; credentials never use wildcard CORS.

Fixed-window limits default to 60 requests/minute per authenticated subject and route; anonymous auth routes default to 10/minute per peer IP and route. There is no queue, and rejected requests return 429 ProblemDetails and Retry-After. These gateway counters are per process. Auth's PostgreSQL per-phone 3/minute and 10/hour safeguards remain distributed. Coordinate edge rate limits before scaling gateway replicas. Unknown forwarded headers cannot change the peer IP.

`Api:TrustedProxies` lists exact addresses permitted to supply X-Forwarded-For and X-Forwarded-Proto; forwarding is ignored when this list is empty. The local stack assigns the gateway an explicit private address and trusts it only at backend APIs. Configure real ingress addresses at the gateway before terminating TLS elsewhere. Do not enable unrestricted forwarded-header trust. Non-probe HTTP requests redirect to HTTPS; HSTS applies outside Development. Responses include nosniff, frame restrictions, referrer and CSP headers. Swagger remains an operator/development feature on individual services, not a public wildcard proxy route.

`/live` confirms the process responds; `/ready` concurrently probes `/ready` at every cluster with bounded HTTP deadlines, succeeding when each cluster has at least one healthy destination. Missing external RAG makes gateway readiness fail. Keep readiness behind operational network restrictions; it exposes only aggregate status, not addresses or exceptions.

## Cross-service behavior

The shared API middleware validates or generates `X-Correlation-ID`, adds it to responses and logging scope, and propagates it through factory-created HTTP clients. W3C traceparent/tracestate propagation uses the HTTP and OpenTelemetry instrumentation. URL query strings and credentials are excluded from exported HTTP spans and default URL logs; full hub URL spans are excluded. This verifies HTTP propagation, not an end-to-end live RabbitMQ trace.

Factory-created HTTP clients have bounded concurrency, attempt/overall deadlines and a circuit breaker. Only GET/HEAD retries are enabled, with bounded backoff/jitter. Typed clients retain their shorter deadlines. POST/PUT/PATCH/DELETE, SMS, generation and outbox deliveries do not receive automatic HTTP retries; durable outbox retry identity remains the application's responsibility. These HTTP resilience policies bound the request/headers phase: stream parsing and generation retain their application deadline/cancellation controls.

Unhandled errors use sanitized application/problem+json with correlation/trace identity. Expected domain/validation errors retain service-specific HTTP mappings. No exception message, provider response, credential or user content is returned. Existing unversioned `/api/...` routes are the v1 contract; introduce explicit `/api/v2/...` routes only for breaking changes and support a documented overlap. New version prefixes require explicit gateway routes and downstream handlers; no broad version wildcard grants access.

## Local stack and checks

See [the Docker runbook](../docker/README.md) for generated local secrets, explicit migration jobs, startup order, TLS and external RAG configuration. Do not substitute a placeholder RAG engine or enable File HTTP delivery before the real external service satisfies ADR 0004.

From the repository root, using its existing local SDK:

```sh
.dotnet/dotnet restore src/CRA.RagChatbot.sln
.dotnet/dotnet build src/CRA.RagChatbot.sln --no-restore
.dotnet/dotnet test src/CRA.ApiGateway.Tests/CRA.ApiGateway.Tests.csproj --no-build
.dotnet/dotnet test src/CRA.Shared.Observability.Tests/CRA.Shared.Observability.Tests.csproj --no-build
.dotnet/dotnet format src/CRA.RagChatbot.sln --no-restore --verify-no-changes
```

Gateway tests exercise real YARP forwarding to controlled loopback HTTP services, strict JWTs, anonymous auth, CORS, limits, readiness, correlation/tracing, WebSocket frames and incremental SSE cancellation. The WebSocket test uses a real Kestrel gateway behind an explicitly trusted simulated TLS ingress; it does not exercise the container TLS certificate path. Existing service suites use real disposable PostgreSQL/MongoDB with controlled SMS/scanner/RAG adapters. Neither harness proves a working external Python deployment, live antivirus signatures or live broker delivery. Keep Docker build/up and Upload → Process → Chat → RAG acceptance pending until those dependencies can be exercised.

References: [YARP WebSockets and activity timeouts](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/yarp/websockets), [HTTP resilience](https://learn.microsoft.com/en-us/dotnet/core/resilience/http-resilience).

## Phase 7 development documentation

When the gateway and backend services run in Development, `/swagger/index.html` lists Auth, Chat and public File OpenAPI documents. Only exact GET `/docs/auth/openapi.json`, `/docs/chat/openapi.json` and `/docs/files/openapi.json` are proxied; the File document filters internal extraction/acknowledgment paths. No documentation wildcard or external RAG specification is published. Production disables the UI and document routes. This development behavior supersedes the earlier service-only Swagger note above. See [verification and operations](../operations/README.md) and [optional monitoring](../docker/monitoring/README.md).
