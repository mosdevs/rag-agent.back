# Chat Service (Phase 2)

.NET 10 controllers, CQRS application handlers, provider-free domain objects, MongoDB authoritative storage, PostgreSQL projections, SignalR streaming and durable RabbitMQ notifications. See `docs/adr/0002-chat-authority-and-delivery.md` for the consistency decision.

## Configure and run

From `src`, use the repository-pinned SDK (`../.dotnet/dotnet` locally). Supply configuration through environment variables or approved secret storage. No Auth private signing key belongs in Chat.

| Setting | Required value |
| --- | --- |
| `ChatMongo__ConnectionString` | MongoDB replica-set URI with write credentials scoped to the Chat database |
| `ChatMongo__DatabaseName` | Chat-owned database, e.g. `cra_chat` |
| `ConnectionStrings__ChatDatabase` | PostgreSQL connection scoped to Chat's `chat` schema |
| `Chat__Jwt__Issuer`, `Chat__Jwt__Audience` | Match Auth's access tokens |
| `Chat__Jwt__KeyId`, `Chat__Jwt__PublicKeyPem` | Auth's current key identifier and RSA public key (at least 2048 bits) |
| `Chat__Jwt__PreviousPublicKeys__<kid>` | Optional previous RSA public keys during rotation |
| `Chat__Rag__Mode` | `Python` for the existing graph (default); `Http` only for an independently implemented HTTP provider |
| `Chat__Rag__Python__PythonExecutable`, `Chat__Rag__Python__RagRoot` | Absolute interpreter and separate RAG checkout paths, including dependencies, provider settings and built indexes |
| `Chat__Rag__BaseUrl` | Required only in `Http` mode; HTTPS except loopback development HTTP |
| `Chat__AllowedOrigins__0` | Explicit frontend origin; empty list denies browser cross-origin access |
| `AllowedHosts` | Deployment hostnames |
| `RabbitMq__Host`, `RabbitMq__Username`, `RabbitMq__Password`, `RabbitMq__VirtualHost` | Broker configuration |

Shared observability also accepts `ConnectionStrings__postgres`, `mongodb`, `rabbitmq`, `redis` and standard OTLP environment variables. Keep each credential private. Hub request URL logging is suppressed and automatic hub URL tracing is excluded to avoid query credential exposure; configure gateway/proxy access logs to omit query strings too.

MongoDB **must** run as a replica set (including single-node development) or sharded cluster: authoritative mutations and outbox writes use majority transactions. Startup checks this prerequisite and creates indexes. The current Compose model includes a `mongo-init` job; wait for it to exit successfully before starting Chat. No TTL is installed: retention and organization tenancy remain open decisions.

Apply the generated PostgreSQL migration explicitly before starting the API. Use EF CLI 9.0.3 matching this repository's EF provider:

```sh
dotnet ef database update --project CRA.ChatService/Infrastructure --startup-project CRA.ChatService/Infrastructure --context ChatDbContext
dotnet run --project CRA.ChatService/Api --launch-profile https
```

`ChatDbContextFactory` reads `ConnectionStrings__ChatDatabase`. Schema migrations never run automatically in API replicas. `/live` checks the process; `/ready` checks Chat storage connectivity and outstanding migrations. Development Swagger is `/swagger`; REST examples are in `Api/Chat.http`.

## REST and SignalR contracts

All `/api/chat` routes and `/hubs/chat` require an RS256 access JWT with a nonempty UUID `sub`, matching issuer/audience, valid expiry, and at most 30 seconds clock skew. Identity always comes from this validated subject. Missing, deleted and foreign sessions return the same 404. Page sizes are 1–100; offsets are bounded at 10,000. Sessions sort by creation descending with UUID tie-breaker; messages sort by monotonic `sequence`, using `afterSequence` cursors. Search uses bounded literal substring matching within the owner's messages (not a regex or language-aware full-text index).

Hub methods:

- `JoinSession(sessionId)` / `LeaveSession(sessionId)` authorize membership every time.
- `SendMessage({ sessionId, content, attachedFileIds, requestId })` accepts a new nonempty UUID `requestId` per turn. Reusing a submitted ID returns a conflict and never duplicates the user message. After a lost connection, fetch messages using the last sequence before starting another turn with a fresh ID.
- `SetTyping(sessionId, isTyping)` authorizes before broadcasting.

Callbacks are `ReceiveMessageComplete(sessionId, message)`, `ReceiveToken(sessionId, token)`, `ReceiveError(sessionId, safeError)`, and `TypingIndicator(sessionId, userId, isTyping)`. The user completion precedes an empty-token start signal, streamed tokens, and the assistant completion. Groups use `user-{uuid}` and `session-{uuid}`; private group membership is checked against MongoDB.

WebSockets and SSE accept `access_token` only on the exact `/hubs/chat` transport path. Negotiation and long polling use the Authorization header; REST never accepts query credentials. Connections close when authentication expires. Reconnect with a fresh token, rejoin authorized sessions and reload history. Connection disconnect cancels generation. Browser origins must match the configured list, including for WebSockets.

One generation per user and per session can run at once across replicas. Generation is bounded to two minutes with a three-minute crash-recovery lease. User content stays committed on upstream failure; partial assistant output is transient and never saved. A failed/cancelled turn requires a new request ID. If a process dies, wait for the lease to expire before another turn. Messages must not contain NUL because PostgreSQL projections cannot represent it. Token counts stay zero until RAG supplies authoritative tokenizer usage; zero means unavailable, not an estimated count.

## Current Python RAG integration

Chat:Rag:Mode defaults to Python, using the [backend bridge](../CRA.RagService/Bridge/README.md) against the unchanged graph and existing shared corpus. Configure absolute Chat__Rag__Python__PythonExecutable and Chat__Rag__Python__RagRoot; the bridge script is included in the Chat build/publish output. Questions are bounded to 4,000 UTF-16 units, answers to 32,000, and private attachments are rejected before persistence. Chat supplies bounded owned history and saves pending clarification in committed assistant metadata for restart/reconnect continuation. Readiness checks runtime/index prerequisites as well as Chat stores.

## Optional RAG HTTP contract

This retained transport requires Chat__Rag__Mode=Http and an independently implemented HTTP provider. It is not a requirement of the frozen Python project. Both transports accept at most 32,000 UTF-16 units per answer.

Chat forwards the validated caller bearer token to `POST /api/rag/ask`, sending `{ question, sessionId, attachedFileIds }`. RAG must independently validate that JWT and authorize all attachment IDs. There is no caller-controlled body `userId`. Redirects are disabled to prevent credential forwarding to another destination.

The optional response must be `text/event-stream` with frames `data: {"token":"..."}\n\n`, terminated by `data: [DONE]\n\n`. Frames/lines are bounded to 16,384 UTF-16 units and total output to 32,000 units. Malformed/error frames, truncation, timeout and cancellation fail the assistant turn. Backend HTTP tests use controlled endpoints; the default Python transport consumes the graph library directly.

## Durable events, deletion and recovery

MongoDB owns `chat_sessions`, `chat_messages`, `chat_generations`, `chat_user_streams` and `chat_outbox`. Public IDs are UUIDs encoded as BSON standard UUID, never implicitly converted to ObjectIds. Each committed mutation writes an outbox notification in the same Mongo transaction. Versioned `ChatChangedV1` contains message identity, owner/session IDs, resource message ID, version, kind, timestamps and correlation/causation; it excludes chat content and titles.

The worker updates PostgreSQL and sends to topic exchange `cra.events` using `chat.session.created`, `chat.session.renamed`, `chat.session.deleted` or `chat.message.sent`. The `cra-chat-projections-v1` queue binds `chat.#`; the consumer can replay notifications. PostgreSQL inbox identity, projection effects and tombstones commit together. Canonical version checks plus per-session PostgreSQL locks tolerate duplicate/out-of-order delivery. API reads use canonical MongoDB to enforce immediate ownership/deletion while projections converge.

Deleting a session atomically tombstones it, clears active generation state and removes its messages. Late appends are rejected. Projection replay consults canonical tombstones so old events cannot restore deleted history. Tombstone/dedup/outbox/inbox retention needs an explicit operational purge policy; do not delete these arbitrarily.

Dispatch retries with bounded backoff and quarantines a notification after ten failed attempts. Alert on pending/quarantined rows and queue errors. Repair the underlying storage/broker/payload issue first; operators may reset `Quarantined=false`, `Attempts=0`, `NextAttemptAt` on the exact affected `chat_outbox` records while preserving `_id`. Stable event identity makes redelivery safe. Do not log payload contents during investigation.

To rebuild missing projections without truncating live tables, run the API with `--rebuild-chat-projections` (same configuration and database permissions). This operator-only process streams canonical state in bounded batches and exits without opening HTTP listeners. It does not migrate the database. Rebuild adds synthetic inbox rows; account for them in the eventual purge policy. Existing tombstones survive replay. Back up and restore MongoDB as the source of truth; PostgreSQL is rebuildable.

SignalR uses its in-process connection manager in this phase. Deploy a single Chat API instance until the planned Redis backplane is configured and tested; persistence/concurrency/outbox operations already tolerate multiple workers.

## Verification

```sh
dotnet build CRA.RagChatbot.sln --no-restore
dotnet test CRA.ChatService/Tests/CRA.ChatService.Tests.csproj
dotnet format CRA.RagChatbot.sln --verify-no-changes --no-restore
```

Tests use xUnit, real disposable Mongo replica-set/PostgreSQL databases, actual JWT middleware/controllers and SignalR WebSocket protocol, and mocked RAG streams. Existing databases can be supplied with `CHAT_TEST_MONGO` and `CHAT_TEST_DATABASE` (disposable **test databases only**). The Mongo fixture isolates its database. No GPU/model calls are required. Live RabbitMQ delivery and a deployed RAG service are separate operational checks.

Phase 2 verification (2026-12-12): final solution build and formatting verification, real MongoDB 7.0.50 replica set and PostgreSQL 18.7 tests, migration application/model parity. Docker was unavailable in this workspace, so the same repository tests used temporary native loopback databases through the documented test overrides. A dependency audit still reports the inherited MongoDB compression dependency `SharpCompress 0.30.1` advisory GHSA-6c8g-7p36-r338; Phase 1 already documented why a direct incompatible upgrade was rejected. This phase adds no package versions.
