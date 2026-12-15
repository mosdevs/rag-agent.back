# Local gateway and service stack

Chat uses the [Python bridge](../CRA.RagService/Bridge/README.md) to run the RAG graph against the shared corpus. Compose mounts the sibling `../rag` checkout at `/opt/rag` and the backend's `src/.docker/rag-runtime` at `/opt/rag-runtime`, both read-only. On a compatible Linux host with `uv`, run `sh src/docker/prepare-rag-runtime.sh` from the backend root for the complete interpreter and locked packages. You can override either location with an absolute `RAG_PROJECT_DIRECTORY` or `RAG_RUNTIME_DIRECTORY`. Supply model settings through a protected Compose override or the RAG `.env` file. The non-root Chat process needs read access to those settings and both indexes. Check the [bridge prerequisites](../CRA.RagService/Bridge/README.md) before starting Chat.

The default frontend origin is `http://localhost:3000`. Use `NEXT_PUBLIC_API_BASE_URL=https://localhost:8443` when starting or building the sibling Next.js app. Trust the development gateway certificate in the browser for HTTPS and WebSocket access.

This Compose model runs Auth, Chat, File, YARP and their infrastructure. RAG owns its graph, prompts, models and indexes; Chat owns authenticated session handling and the process bridge. The unused .NET RAG API is not deployed. Every user must be authorized for the configured shared corpus. Private attachment requests are rejected before message creation; uploaded files can be scanned and extracted but are not indexed by this bridge. [env.example](env.example) lists the non-secret settings consumed by this model.

Requirements: Docker Engine, Compose 2.20+ (for the root file's `include`), OpenSSL, enough memory for ClamAV's signatures and the backend, and network access for image/package downloads, ClamAV signature updates and any explicitly requested SMS/RAG calls. The repository selects .NET SDK 10.0.405 and the container uses ASP.NET Core runtime 10.0.16. Images have fixed tags and registry manifest digests. This is not a container vulnerability scan.

Run the following from the repository root. The root `docker-compose.yml` includes this model; when using this file directly, add `-f src/docker/compose.yml` to each Compose command.

```sh
test -e .env || cp src/docker/env.example .env
# First installation only. Keep existing keys on a restart.
sh src/docker/prepare-local-secrets.sh
docker compose config --quiet
docker compose build
docker compose up -d postgres mongodb rabbitmq redis clamav mongo-init
docker compose wait mongo-init
docker compose --profile migrations build auth-migrate chat-migrate file-migrate
docker compose --profile migrations run --rm auth-migrate
docker compose --profile migrations run --rm chat-migrate
docker compose --profile migrations run --rm file-migrate
docker compose up -d auth-service chat-service file-service gateway
docker compose ps
curl --cacert src/.docker/secrets/gateway_tls_cert https://localhost:8443/live
curl --cacert src/.docker/secrets/gateway_tls_cert https://localhost:8443/ready
```

Stop on any migration/init error. Migrations are explicit one-shot operator jobs that apply generated idempotent SQL to each service's own database. APIs never migrate automatically. Review the generated SQL before shared deployment: `docker compose --profile migrations run --rm --entrypoint cat auth-migrate /migrations/migration.sql` (and likewise Chat/File). PostgreSQL initialization creates separate service accounts/databases and revokes other roles' connection rights. Initialization scripts run only for new volumes; upgrading an existing stack requires an explicit reviewed data/credential migration. Preserve volume data and original secrets when restarting.

`prepare-local-secrets.sh` refuses to overwrite an existing directory. It generates random independent database/broker/cache/HMAC secrets, an Auth RSA signing pair, a MongoDB replica key and a 30-day localhost TLS certificate. Only Auth receives the signing key. Services receive individual Docker file-backed secrets and their own store credentials. The directory is mode `0700`; files are readable by the container's non-root UID. Their values never enter Compose's rendered environment or build layers. The Dockerfile-specific ignore file excludes local secret/build directories from the build context. To keep secrets elsewhere, set `CRA_SECRET_DIRECTORY` to the same **absolute** path for the script and Compose. Never commit that directory or a populated `.env`.

Replace the `sms_api_key` placeholder file and configure `SMS_IR_TEMPLATE_ID` before an authorized real OTP request. Starting the service alone does not send SMS. Automated backend tests use provider fakes. `FRONTEND_ORIGIN` is one exact frontend origin, without a trailing slash; it is applied to gateway and Chat/File CORS. Keep JWT issuer/audience/key ID consistent across every service; `.env.example` gives the common local values. Key rotation requires coordinated current and previous public-key configuration.

Only `127.0.0.1:8443` is published. Gateway terminates localhost TLS and forwards over a private Docker network. Infrastructure and backend APIs have no host ports; databases and broker management are private. HTTP `/live` exists only inside the network for container probes; use HTTPS from the host. Apps run as the image's non-root `app` user with read-only filesystems, dropped capabilities, bounded processes/memory/CPU and temporary storage. The File parser still runs in its separate bounded worker process.

Gateway has the fixed internal address `172.30.80.10`; Auth/Chat/File trust forwarded client/scheme headers from that exact address only. Each API has a separate egress network so its shared gateway connection uses the private network. If the default subnet conflicts with existing networks, change `BACKEND_SUBNET` and `GATEWAY_INTERNAL_IP` together. Never allow arbitrary proxies or copy this trust address to another deployment without matching its network. The gateway itself does not trust browser-supplied forwarded headers. Production ingress TLS and trust configuration still require an explicit deployment decision.

MongoDB starts with authentication and a replica-set key; `mongo-init` creates `rs0`, waits for its primary and provisions separate least-privilege Chat/File accounts. Chat's authoritative transactions require this replica set. Do not scale Chat beyond one instance until a SignalR backplane is implemented and verified. Redis is provisioned for later use; its presence does not enable a backplane or distributed gateway rate limiting. ClamAV must load current signatures and become healthy before File starts. Scanner outages keep files quarantined.

Chat `/ready` checks its stores and the configured Python interpreter, required imports, model settings and readable index prerequisites. Gateway `/ready` probes Auth, Chat and File. Missing Python prerequisites keep Chat and Gateway unready; no separate Python `/ready` endpoint is needed. These checks do not call a model or prove index integrity or answer quality. A failed generation leaves the saved user message and no committed partial assistant answer. Runtime provisioning, approved corpus access, index preparation and authorized live model checks remain operator tasks.

File HTTP ingestion stays disabled for the unchanged Python graph. An optional independently implemented HTTP provider may use the retained File transport after implementing durable acceptance, deduplication, ownership-scoped indexing, deletion and acknowledgment. That requires an explicit Compose override with `File__Rag__Enabled`, `File__Rag__BaseUrl`, and separate `File__IngestionJwt__Issuer/Audience/KeyId/AllowedSubjects__0` settings. Mount its service token at `/run/secrets/rag_service_token` and public verification key at `/run/secrets/file_ingestion_public_key`; the entrypoint maps those optional files to typed settings. No external signing secret belongs in File. Internal File routes remain unavailable on the public gateway and need a reviewed private TLS endpoint. See [the optional HTTP contract](../CRA.RagService/README.md). Enabling notification delivery alone does not make private attachments supported by Python mode.

For a live shared-corpus check after provisioning runtime and indexes: authenticate through Gateway, create a Chat session, connect SignalR through `wss://localhost:8443/hubs/chat`, and ask an approved corpus question without attachments. Verify Persian output, clarification and contextual follow-ups, committed history, cross-user session denial and disconnect cancellation. Confirm that a nonempty attachment list is rejected and never changes private files into searchable data. This requires an authorized SMS path or test issuer and the real configured model provider; deterministic backend tests do not establish live model integration.

Validation in this environment: Compose rendering, bridge/configuration regressions and shell syntax can run without Docker daemon access. Docker builds, live daemon health checks and Python/model acceptance require their actual runtime, indexes and authorized provider access. Consult the current verification report for checks actually executed.
