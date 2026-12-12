# Local gateway and service stack

This Compose model runs Auth, Chat, File, YARP and their infrastructure. The fourth bounded context is the existing external Python RAG service ([ADR 0004](../../docs/adr/0004-external-python-rag-integration.md)); the unused .NET RAG scaffold is not deployed. Do not enable private uploads in Python until it implements the documented ownership, durable ingestion/deletion and acknowledgment contracts. [env.example](env.example) lists the non-secret settings consumed by this model.

Requirements: Docker Engine, Compose 2.20+ (for the root file's `include`), OpenSSL, enough memory for ClamAV's signatures and the backend, and network access for image/package downloads, ClamAV signature updates and any explicitly requested SMS/RAG calls. The inherited SDK/runtime are .NET 10 RC2, matching `global.json`. Images have fixed tags and registry manifest digests; this is not a container vulnerability scan.

Run the following from the repository root. The root `docker-compose.yml` includes this model; when using this file directly, add `-f src/docker/compose.yml` to each Compose command.

```sh
cp .env.example .env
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

Set `RAG_ORIGIN` to the external API's HTTPS origin before generation. `https://rag.example.invalid/` is an intentional unusable placeholder. Gateway `/ready` returns `503` until every configured destination, including external RAG's `/ready`, is ready. Auth/Chat/File may run while external RAG is unavailable; a failed generation leaves the already-saved user message and no successful assistant message. The external API must validate the forwarded user JWT and expose the [required SSE contract](../CRA.RagService/README.md). Its deployment, indexes, private data isolation, model calls and search quality remain outside this backend stack.

File HTTP ingestion remains disabled by default. Enable it only with a local Compose override after the external API implements durable acceptance/deduplication/deletion and File acknowledgment. That override must provide `File__Rag__Enabled`, `File__Rag__BaseUrl`, and File's separate `File__IngestionJwt__Issuer/Audience/KeyId/AllowedSubjects__0`. Mount the external service token at `/run/secrets/rag_service_token` and its public verification key at `/run/secrets/file_ingestion_public_key`; the entrypoint maps those optional files to their typed settings. No external signing secret belongs in File. The external service reaches the internal File API through an explicitly authorized private network/TLS endpoint; these internal routes are intentionally unavailable on the gateway. Follow the [external RAG runbook](../CRA.RagService/README.md) for scopes, rotations, callback replay and readiness rules.

For a live end-to-end check after those external prerequisites are met: authenticate through gateway, upload a controlled TXT, observe quarantine → Extracted → Ready after the external acknowledgment, create a Chat session, connect SignalR through `wss://localhost:8443/hubs/chat`, and send a question with that file's ID. Verify incremental tokens, persistent assistant completion, cross-user denial, disconnect cancellation and deletion before a second question. This requires an authorized SMS path or test issuer and the real external API; controlled backend tests do not establish live model integration.

Validation in this environment: Compose rendering and shell syntax can run without Docker daemon access. Docker builds, live daemon health checks, the full stack and Python/model end-to-end verification require the corresponding runtime and external service. Consult the Phase 5 plan notes for checks actually executed.
