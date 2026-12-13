# CRA RAG Chatbot - Backend Architecture Design

## Executive Summary

A **.NET 10** microservices backend for a Persian RAG chatbot with:
- **DDD + CQRS** with Event-Driven Architecture
- **PostgreSQL** (EF Core Code-First) + **pgvector** for embeddings
- **MongoDB** for chat sessions/history (shared collections, userId partitioned)
- **RabbitMQ** for inter-service communication
- **YARP** API Gateway
- **SignalR** for streaming responses (ChatGPT-like)
- **sms.ir** OTP → JWT (access 15min + refresh 30 days)
- **H200 GPU** for self-hosted models: **BGE-M3** (embeddings) + **Qwen2.5-7B/14B** (generation)

---

## Service Boundaries (4 Services)

```
┌─────────────────────────────────────────────────────────────────────────────┐
│                              YARP API Gateway                                │
│                        (Auth validation, Rate limiting,                      │
│                         Request routing, Health checks)                      │
└─────────────────────────────────────────────────────────────────────────────┘
          │                    │                    │                    │
    ┌─────▼─────┐        ┌─────▼─────┐        ┌─────▼─────┐        ┌─────▼─────┐
    │   Auth    │        │   Chat    │        │    RAG    │        │   File    │
    │ Service   │        │ Service   │        │ Service   │        │ Service   │
    └───────────┘        └───────────┘        └───────────┘        └───────────┘
    │                    │                    │                    │
    │ PostgreSQL         │ PostgreSQL         │ PostgreSQL         │ PostgreSQL
    │  (Users,           │  (Sessions,        │  (DocumentChunk    │  (UploadedFile
    │   RefreshTokens)   │   Messages proj)   │   + pgvector)      │   metadata)
    │                    │                    │                    │
    │                    │ MongoDB            │                    │ MongoDB
    │                    │ (chat_sessions,    │                    │ (GridFS for
    │                    │  chat_messages)    │                    │  PDF blobs)
```

### 1. Auth Service (Identity & Access)
**Bounded Context**: User identity, authentication, authorization
- Phone registration/login via **sms.ir OTP**
- JWT tokens (RS256): Access 15min, Refresh 30 days with rotation
- Rate limiting: 3 OTP/min, 10/hour per phone
- User profile: name, avatar, settings (Persian locale, theme)
- **Endpoints**: `POST /otp/send`, `POST /otp/verify`, `POST /auth/refresh`, `GET /profile`, `PUT /profile`

### 2. Chat Service (Conversation)
**Bounded Context**: Chat sessions, messages, real-time streaming
- **Aggregates**: `Session`, `Message`
- **SignalR Hub**: `ChatHub` with groups `session-{id}`, `user-{id}`
- **Streaming pattern**: User message → persist → SignalR "start" → RAG call → stream tokens → persist assistant → SignalR "complete"
- **Commands**: `CreateSession`, `SendMessage`, `DeleteSession`, `RenameSession`, `SetTyping`
- **Queries**: `GetSessions`, `GetMessages`, `SearchMessages`
- **Events published**: `SessionCreated`, `MessageSent`, `SessionDeleted`

### 3. RAG Service (Knowledge & Retrieval) — External Python Service

**Accepted boundary (ADR 0004):** The RAG engine lives in the separate Python repository `/home/mos/Desktop/rag/` and owns all retrieval, chunking, embeddings, graph indexes, and generation. This backend **does not implement a RAG engine**. It integrates with the external Python service via:

- **Subprocess bridge** (current): `CRA.RagService/Bridge/rag_bridge.py` calls the Python graph as a library for shared-corpus queries
- **HTTP/SSE API** (future): `POST /api/rag/ask`, `POST /api/rag/ingest`, `POST /api/rag/delete` — requires Python service to implement authenticated endpoints
- **File ingestion callback**: `POST /api/files/internal/{id}/ingested` — backend receives completion acknowledgment

**Current Python RAG state (CLI/library only):**
- `main.py` reads via `input()` and calls `stream_turn` in-process
- **No HTTP server**, no JWT validation, no File client/callback
- **No Dockerfile**, no locked dependencies, no deployment manifests
- **Global indexes only** — no private upload isolation (ownership filtering not implemented)
- **In-memory checkpoints only** (`InMemorySaver`) — no durable clarification continuation
- Uses **OpenAI models** (`gpt-5.6-luna`, `text-embedding-3-large`), **not** BGE-M3/Qwen2.5
- Uses **LlamaIndex file-based stores**, not pgvector/HNSW

**Backend integration scope (implemented):**
- Subprocess bridge for shared-corpus queries (`rag_bridge.py`)
- `PythonRagClient` / `RagHttpClient` for future HTTP integration
- Chat rejects private attachments when `Chat__Rag__SupportsAttachments=false`
- File HTTP ingestion disabled by default (`File__Rag__Enabled=false`)
- Clarification state reconstructed from committed assistant metadata
- Dataset preparation tool (offline, `CRA.RagService/Tools/DatasetPreparation`)

**External Python RAG work required (not in this repository):**
- HTTP/SSE server with JWT authentication (`/api/rag/ask`, `/api/rag/ingest`, `/api/rag/delete`, `/ready`, `/health`)
- Private upload isolation (ownership filtering in retrievers before ranking)
- Durable checkpointing (replace `InMemorySaver` with `PostgresSaver`/`SqliteSaver`)
- Ingestion/deletion APIs with 202 durable acceptance, idempotency, tombstones
- Docker/K8s deployment, locked dependencies, OpenTelemetry, health probes
- Model/infrastructure alignment per architecture decision (Option A: BGE-M3/Qwen/pgvector or Option B: accept OpenAI/LlamaIndex)

See [ADR 0004](adr/0004-external-python-rag-integration.md), [integration runbook](../src/CRA.RagService/README.md), and [FinalRagBackFix.md](../FinalRagBackFix.md) for details.

### 4. File Service (Document Management)
**Bounded Context**: File upload, storage, text extraction
- **Upload**: Multipart → **MongoDB GridFS** (blob) + PostgreSQL `UploadedFile` (metadata)
- **Max file**: 50MB, PDF/DOCX/TXT
- **Text extraction**: PdfPig (PDF), OpenXml (DOCX), streaming
- **Processing**: Async virus scan (ClamAV) → extract text → chunk → publish `DocumentReadyForIngestion`
- **Queries**: `GetUserFiles` (left sidebar), `GetFile`, `DeleteFile`
- **Events published**: `DocumentUploaded`, `DocumentProcessingCompleted`, `DocumentProcessingFailed`

---

## Data Models

### PostgreSQL (EF Core Code-First)

```csharp
// Auth Service
public class User
{
    public Guid Id { get; set; }
    public string PhoneHash { get; set; } = default!;      // SHA256(phone)
    public string PhoneNumber { get; set; } = default!;    // +989xxxxxxxxx
    public string? FullName { get; set; }
    public string? AvatarUrl { get; set; }
    public string SettingsJson { get; set; } = "{}";       // { locale: "fa", theme: "dark" }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public class RefreshToken
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string TokenHash { get; set; } = default!;      // SHA256(token)
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public Guid? ReplacedByTokenId { get; set; }
}

// Chat Service (Read Models / Projections)
public class Session
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Title { get; set; } = default!;
    public int MessageCount { get; set; }
    public DateTimeOffset LastMessageAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class Message
{
    public Guid Id { get; set; }
    public Guid SessionId { get; set; }
    public string Role { get; set; } = default!;           // user | assistant | system
    public string Content { get; set; } = default!;
    public int TokenCount { get; set; }
    public string? MetadataJson { get; set; }              // { attachedFiles: [], model: "qwen2.5" }
    public DateTimeOffset CreatedAt { get; set; }
}

// File Service
public class UploadedFile
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string OriginalName { get; set; } = default!;
    public string MimeType { get; set; } = default!;
    public long SizeBytes { get; set; }
    public string GridFsId { get; set; } = default!;       // MongoDB ObjectId as string
    public string Status { get; set; } = "uploading";      // uploading | processing | ready | failed
    public int ChunkCount { get; set; }
    public string? ExtractedTextHash { get; set; }         // SHA256 for dedup
    public DateTimeOffset CreatedAt { get; set; }
}

// RAG Service
public class DocumentChunk
{
    public Guid Id { get; set; }
    public Guid DocumentId { get; set; }
    public string SourceType { get; set; } = default!;     // cra_dataset | user_upload
    public string SourceId { get; set; } = default!;
    public int ChunkIndex { get; set; }
    public string Content { get; set; } = default!;
    public vector Embedding { get; set; } = default!;      // pgvector(1024) - BGE-M3
    public string? MetadataJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
```

### MongoDB Collections

```javascript
// chat_sessions (TTL index on updatedAt: 1 year)
{
  _id: ObjectId,
  userId: UUID,
  title: string,
  createdAt: ISODate,
  updatedAt: ISODate
}

// chat_messages (append-only, high write throughput)
{
  _id: ObjectId,
  sessionId: ObjectId,
  role: "user" | "assistant" | "system",
  content: string,
  tokens: int,
  metadata: Document,
  createdAt: ISODate
}

// uploaded_files (GridFS metadata mirror + processing state)
{
  _id: ObjectId,
  userId: UUID,
  fileId: UUID,
  gridFsId: ObjectId,
  status: "uploading" | "processing" | "ready" | "failed",
  progress: int,        // 0-100
  error: string,
  createdAt: ISODate
}
```

---

## CQRS Implementation Details

### Command Side (Write Model)
```
┌─────────────────────────────────────────────────────────────────┐
│                      SendMessageCommand                          │
│  { SessionId, UserId, Content, AttachedFileIds[] }              │
└──────────────────────────┬──────────────────────────────────────┘
                           ▼
┌─────────────────────────────────────────────────────────────────┐
│                    ChatService Application                       │
│  1. Validate session ownership                                   │
│  2. Persist User Message (EF Core)                              │
│  3. Publish MessageSent event → RabbitMQ                        │
│  4. Call RAG Service: Ask(question, contextFiles)               │
│  5. Stream tokens via SignalR                                    │
│  6. Persist Assistant Message                                    │
│  7. Update Session projection (LastMessageAt, MessageCount)     │
└─────────────────────────────────────────────────────────────────┘
```

### Query Side (Read Models)
- **PostgreSQL projections**: Updated via event handlers (eventual consistency < 500ms)
- **MongoDB**: Direct writes for chat history (source of truth for messages)
- **Materialized views**: `Session` with `MessageCount`, `LastMessageAt` for fast listing

---

## SignalR Architecture (ChatGPT-like Streaming)

### Hub Definition
```csharp
public interface IChatClient
{
    Task ReceiveToken(string sessionId, string token);           // Streaming token
    Task ReceiveMessageComplete(string sessionId, MessageDto message);
    Task ReceiveError(string sessionId, string error);
    Task TypingIndicator(string sessionId, string userId, bool isTyping);
}

[Authorize]
public class ChatHub : Hub<IChatClient>
{
    // Groups: "session-{sessionId}", "user-{userId}"
    public async Task JoinSession(Guid sessionId) { ... }
    public async Task LeaveSession(Guid sessionId) { ... }
    public async Task SendMessage(SendMessageDto dto) { ... }
    public async Task SetTyping(Guid sessionId, bool isTyping) { ... }
}
```

### Streaming Flow
```
Client                          Server (ChatHub)                    RAG Service
  │                                │                                   │
  ├─ SendMessage {content, files}─►│                                   │
  │                                ├─ Persist user message            │
  │                                ├─ SignalR: ReceiveToken("", "")  │── "start"
  │                                ├─ Ask(question, files) ─────────►│
  │                                │◄──── stream tokens ─────────────┤
  │                                ├─ ReceiveToken(token) ──────────►│ (per token)
  │                                │                                   │
  │                                ├─ Persist assistant message       │
  │                                ├─ Update Session projection       │
  │                                └─ ReceiveMessageComplete(message)│
  │◄──────────────────────────────────────────────────────────────────┤
```

### SignalR Auth
- JWT in query string: `/hubs/chat?access_token={jwt}`
- `JwtBearer` middleware validates → `Context.User` populated
- Connection mapped to `UserId` claim for authorization

---

## Event Contracts (RabbitMQ / MassTransit)

```csharp
// Auth Events
record UserRegistered(Guid UserId, string PhoneNumber, string FullName, DateTimeOffset Timestamp);

// Chat Events
record SessionCreated(Guid SessionId, Guid UserId, string Title, DateTimeOffset Timestamp);
record MessageSent(Guid MessageId, Guid SessionId, Guid UserId, string Role, string Content, DateTimeOffset Timestamp);
record SessionDeleted(Guid SessionId, Guid UserId, DateTimeOffset Timestamp);

// File Events
record DocumentUploaded(Guid FileId, Guid UserId, string GridFsId, string MimeType, DateTimeOffset Timestamp);
record DocumentProcessingCompleted(Guid FileId, Guid UserId, int ChunkCount, string ExtractedTextHash, DateTimeOffset Timestamp);
record DocumentProcessingFailed(Guid FileId, Guid UserId, string Error, DateTimeOffset Timestamp);

// RAG Events
record DocumentReadyForIngestion(Guid DocumentId, string SourceType, string SourceId, string Content, Dictionary<string, object> Metadata);
record DocumentIngested(Guid DocumentId, int ChunkCount, DateTimeOffset Timestamp);
```

**Exchange**: `cra.events` (topic)  
**Routing keys**: `auth.user.registered`, `chat.session.created`, `chat.message.sent`, `file.document.uploaded`, `file.document.processed`, `rag.document.ready`

---

## API Gateway (YARP) Configuration

**Accepted integration update (2026-12-12):** [ADR 0005](adr/0005-gateway-and-local-integration.md) and the [Gateway runbook](../src/CRA.ApiGateway/README.md) supersede this illustrative configuration: anonymous OTP/refresh POST routes, hub negotiation and transport subpaths, private File/RAG operations, exact external RAG ask route, explicit proxy trust and shared HTTP policies are implemented. The root Compose file includes the service-owned [local stack](../src/docker/README.md); external Python deployment and live full-stack acceptance remain pending.

```json
{
  "ReverseProxy": {
    "Routes": {
      "auth": {
        "ClusterId": "auth",
        "Match": { "Path": "/api/auth/{**catch-all}" },
        "AuthorizationPolicy": "default",
        "RateLimiterPolicy": "fixed"
      },
      "chat": {
        "ClusterId": "chat",
        "Match": { "Path": "/api/chat/{**catch-all}" },
        "AuthorizationPolicy": "default",
        "RateLimiterPolicy": "fixed"
      },
      "rag": {
        "ClusterId": "rag",
        "Match": { "Path": "/api/rag/{**catch-all}" },
        "AuthorizationPolicy": "default",
        "RateLimiterPolicy": "fixed"
      },
      "files": {
        "ClusterId": "files",
        "Match": { "Path": "/api/files/{**catch-all}" },
        "AuthorizationPolicy": "default",
        "RateLimiterPolicy": "fixed"
      },
      "signalr": {
        "ClusterId": "chat",
        "Match": { "Path": "/hubs/chat" },
        "AuthorizationPolicy": "signalr",
        "WebSockets": { "Enabled": true }
      }
    },
    "Clusters": {
      "auth": { "Destinations": { "d1": { "Address": "http://auth-service:8080" } } },
      "chat": { "Destinations": { "d1": { "Address": "http://chat-service:8080" } } },
      "rag": { "Destinations": { "d1": { "Address": "http://rag-service:8080" } } },
      "files": { "Destinations": { "d1": { "Address": "http://file-service:8080" } } }
    }
  }
}
```

---

## External Python RAG Specification (Requirements for Python Service)

**Per ADR 0004**, the following are **requirements for the external Python RAG service** (`/home/mos/Desktop/rag/`), not backend implementation tasks. The backend integrates via subprocess bridge (current) or HTTP/SSE (future).

### Embedding Model (Architecture Target)
- **Model**: BGE-M3 (1024-dimensional, Persian-optimized)
- **Deployment**: vLLM / TGI on H200 (FP8 quantization)
- **Current Python reality**: OpenAI `text-embedding-3-large` (3072-dim) — **diverges from architecture**

### Generation Model (Architecture Target)
- **Model**: Qwen2.5-14B-Instruct
- **Context**: 32K tokens
- **Deployment**: vLLM with PagedAttention, streaming
- **Current Python reality**: OpenAI `gpt-5.6-luna` via LangChain — **diverges from architecture**

### Chunking Strategy (Architecture Target)
```csharp
// RecursiveCharacterTextSplitter with Persian-aware separators (token budgets)
var splitter = new RecursiveCharacterTextSplitter(
    chunkSize: 512,           // tokens (not chars)
    chunkOverlap: 64,
    separators: [
        "\n\n", "\n", "۔", "؟", "!", "؟", ".", " ", ""  // Persian punctuation
    ]
);
```
**Current Python reality**: LlamaIndex `HierarchicalNodeParser` (2048/512/128 tokens) — **diverges**

### Hybrid Search (Architecture Target)
```sql
-- Vector similarity (pgvector HNSW)
SELECT id, content, 1 - (embedding <=> $1) AS similarity
FROM document_chunks
WHERE source_type = 'cra_dataset' OR source_id IN ($2)  -- user's attached files
ORDER BY embedding <=> $1
LIMIT 20;

-- BM25 (PostgreSQL tsvector) — verify Persian config supports intended behavior
SELECT id, content, ts_rank_cd(to_tsvector('persian', content), plainto_tsquery('persian', $1)) AS rank
FROM document_chunks
WHERE to_tsvector('persian', content) @@ plainto_tsquery('persian', $1)
ORDER BY rank DESC
LIMIT 20;

-- Combine: RRF (Reciprocal Rank Fusion) or weighted score
```
**Current Python reality**: `AutoMergingRetriever` + `PGRetriever` (synonym + vector) — **diverges**

### Required HTTP/SSE Contract (Must Match Backend Expectations)

**Endpoints:**
```
POST /api/rag/ask          # SSE streaming with JWT auth
POST /api/rag/ingest       # Document ingestion (202 durable acceptance)
POST /api/rag/delete       # Document deletion (202 durable acceptance)
POST /api/rag/ready        # Health/readiness probe
GET  /api/rag/health       # Liveness probe
```

**Authentication:**
- RS256 JWT validation (signature, issuer, audience, expiry, subject)
- Derive `user_id` from `sub` claim — **never** trust body `userId`
- Scope retrieval to authenticated user before ranking/graph traversal/parent merge
- Reject requests with `attachedFileIds` until private isolation implemented

**SSE Contract:**
```
data: {"token": " Persian token text"}

data: {"token": " continuation"}

data: [DONE]
```
- UTF-8 only, strict JSON per frame
- `[DONE]` required for successful completion
- `event: error` for failures (no `[DONE]` after error)
- Frame/line limits: 16,384 UTF-16 units
- Total output limit: 32,000 UTF-16 units

**Clarification Contract:**
- Return full clarification question as **normal token text** followed by `[DONE]`
- Next turn: same authenticated user/session resumes pending state
- External service must bind opaque graph thread to `user_id` + `session_id`
- Serialize continuation, isolate from other users
- **Durable checkpoints required** (not `InMemorySaver`)

### Deployment & Operations (Python Service Must Provide)
- Dockerfile with multi-stage build (runtime + model deps)
- docker-compose.yml for local dev (with model serving)
- Kubernetes manifests (Deployment, Service, HPA, PDB, NetworkPolicy)
- Health/readiness endpoints (`/health`, `/ready`)
- Locked dependencies (`requirements.lock` via `pip-tools` or `uv`)
- Security scanning (Trivy, Snyk, or GitHub Dependabot)
- OpenTelemetry instrumentation (traces, metrics, logs)
- Structured JSON logging (UTC, correlation IDs)
- Graceful shutdown (SIGTERM handling, in-flight request drain)
- GPU resource requests/limits for H200

---

## Testing and operational observability

**Accepted Phase 7 update (2026-12-12):** [ADR 0007](adr/0007-testing-and-observability.md) preserves the service layers and external Python RAG boundary. The backend adds actual Auth/Chat/File cross-service acceptance scenarios, optional persisted W3C trace parents across durable work/outboxes, native MassTransit/SignalR telemetry, bounded remote SSE latency/outcomes, UTC JSON logs, Development-only Gateway Swagger with a public File spec, and an optional private Collector/Prometheus/Tempo/Grafana overlay. See [verification and operations](../src/operations/README.md), [acceptance suite](../src/CRA.IntegrationTests/README.md) and [monitoring runbook](../src/docker/monitoring/README.md). Additive Auth/File trace migrations precede new binaries. Native messaging fault spans containing immutable exception bodies are omitted for privacy; sanitized worker logs and failure metrics remain. No domain/data authority, Python/model code, tenancy or retention decision changes. Live broker/container/Grafana/external model acceptance and measured scale/performance remain explicit gates.

---

## Deployment preparation (Phase 8, 2026-12-12)

ADR 0008 and the Kubernetes deployment guide add provider-neutral staging/production Kustomize references for the four deployed backend services (YARP, Auth, Chat, File). RAG retrieval/indexing/model serving remain in the existing Python repository under ADR 0004; no GPU/model or unused .NET RAG deployment is created. Chat stays at one instance with recreate-only updates until a tested SignalR backplane exists. Per-service verified TLS, External Secrets contracts, restrictive fail-closed NetworkPolicies, bounded resources, health checks, PDBs, and HPA for Gateway/Auth/File are represented; real endpoints, controller, trust, secrets, broker/storage infrastructure and CNI selectors require an approved hosting decision.

The GitHub Actions pipeline in .github/workflows verifies PRs/main and publishes immutable runtime and migration digests only through an explicit manual release. It blocks on HIGH/CRITICAL image findings, applies sequential TLS-verified migrations before workloads, and promotes matching digests through protected staging/production with read-only service smoke checks. The repository now pins the supported .NET SDK 10.0.405 and ASP.NET Core runtime 10.0.16. Registry publication, cluster rollout, and production external acceptance remain unverified. See the release guide at ../src/ci/README.md for required environment setup and remaining operational gates.

## Project Structure

```
src/
├── CRA.RagChatbot.sln
│
├── CRA.Shared.Kernel/                 # Building blocks
│   ├── Domain/                        # Entity, AggregateRoot, ValueObject, IDomainEvent
│   ├── Cqrs/                          # ICommand, IQuery, Handlers
│   ├── Results/                       # Result<T>, Error
│   ├── Behaviors/                     # Validation, Logging, DomainEventPublishing
│   ├── Messaging/                     # IMessagePublisher
│   └── DependencyInjection.cs
│
├── CRA.Shared.Messaging/              # RabbitMQ implementation
│   ├── Configuration/
│   ├── RabbitMqMessagePublisher.cs
│   └── DependencyInjection.cs
│
├── CRA.Shared.Observability/          # OpenTelemetry, Aspire
│   ├── Logging/
│   ├── Metrics/
│   └── Tracing/
│
├── CRA.AuthService/
│   ├── CRA.AuthService.Api/           # Controllers, Program.cs
│   ├── CRA.AuthService.Application/   # Commands, Queries, Handlers, Validators
│   ├── CRA.AuthService.Domain/        # User, RefreshToken, Events
│   ├── CRA.AuthService.Infrastructure/# EF Core, sms.ir, JWT, Repositories
│   └── CRA.AuthService.Tests/
│
├── CRA.ChatService/
│   ├── CRA.ChatService.Api/           # Controllers, SignalR Hub, Program.cs
│   ├── CRA.ChatService.Application/   # Commands, Queries, Handlers
│   ├── CRA.ChatService.Domain/        # Session, Message, Events
│   ├── CRA.ChatService.Infrastructure/# EF Core, MongoDB, SignalR, RabbitMQ
│   └── CRA.ChatService.Tests/
│
├── CRA.RagService/                    # UNUSED SCAFFOLDING — see ADR 0004
│   ├── Bridge/                        # rag_bridge.py (subprocess integration) ✅ ACTIVE
│   ├── Tools/
│   │   └── DatasetPreparation/        # Offline CRA corpus preparation ✅ ACTIVE
│   ├── CRA.RagService.Api/            # NOT USED (scaffolding)
│   ├── CRA.RagService.Application/    # NOT USED (scaffolding)
│   ├── CRA.RagService.Domain/         # NOT USED (scaffolding)
│   ├── CRA.RagService.Infrastructure/ # NOT USED (scaffolding)
│   └── CRA.RagService.Tests/          # NOT USED (scaffolding)
│
├── CRA.FileService/
│   ├── CRA.FileService.Api/           # Controllers, Program.cs
│   ├── CRA.FileService.Application/   # Upload, Extract, Process handlers
│   ├── CRA.FileService.Domain/        # UploadedFile, Events
│   ├── CRA.FileService.Infrastructure/# GridFS, PdfPig, OpenXml, ClamAV, RabbitMQ
│   └── CRA.FileService.Tests/
│
├── CRA.ApiGateway/                    # YARP, Program.cs
│
└── docker-compose.yml                 # Full local stack (4 backend services + infra)
```

---

## Docker Compose (Local Development)

```yaml
services:
  postgres:
    image: pgvector/pgvector:pg17
    environment:
      POSTGRES_DB: cra_chatbot
      POSTGRES_USER: cra
      POSTGRES_PASSWORD: cra_dev
    ports: ["5432:5432"]
    volumes: ["postgres_data:/var/lib/postgresql/data"]
    healthcheck: { test: ["CMD-SHELL", "pg_isready -U cra"], interval: 10s }

  mongodb:
    image: mongo:7
    environment:
      MONGO_INITDB_DATABASE: cra_chatbot
    ports: ["27017:27017"]
    volumes: ["mongo_data:/data/db"]

  rabbitmq:
    image: rabbitmq:3.13-management
    ports: ["5672:5672", "15672:15672"]
    environment:
      RABBITMQ_DEFAULT_USER: cra
      RABBITMQ_DEFAULT_PASS: cra_dev
    volumes: ["rabbitmq_data:/var/lib/rabbitmq"]

  redis:
    image: redis:7-alpine
    ports: ["6379:6379"]
    command: redis-server --appendonly yes
    volumes: ["redis_data:/data"]

  # H200 GPU services (run on GPU node)
  # vllm-embedding:
  #   image: vllm/vllm-openai:latest
  #   deploy:
  #     resources:
  #       reservations:
  #         devices: [{ driver: nvidia, count: 1, capabilities: [gpu] }]
  #   command: --model BAAI/bge-m3 --port 8001 --dtype float16

  # vllm-generation:
  #   image: vllm/vllm-openai:latest
  #   deploy:
  #     resources:
  #       reservations:
  #         devices: [{ driver: nvidia, count: 1, capabilities: [gpu] }]
  #   command: --model Qwen/Qwen2.5-14B-Instruct --port 8002 --dtype float16 --max-model-len 32768

volumes:
  postgres_data:
  mongo_data:
  rabbitmq_data:
  redis_data:
```

---

## Key NuGet Packages per Service

| Package | Version | Purpose |
|---------|---------|---------|
| `Microsoft.EntityFrameworkCore` | 9.0+ | ORM |
| `Npgsql.EntityFrameworkCore.PostgreSQL` | 9.0+ | PostgreSQL provider |
| `MongoDB.Driver` | 3.0+ | MongoDB |
| `MongoDB.Driver.GridFS` | 3.0+ | GridFS |
| `MassTransit.RabbitMQ` | 8.3+ | Message broker |
| `Microsoft.AspNetCore.SignalR` | 9.0+ | Real-time |
| `Microsoft.AspNetCore.Authentication.JwtBearer` | 9.0+ | JWT auth |
| `System.IdentityModel.Tokens.Jwt` | 8.0+ | Token handling |
| `FluentValidation` | 11.9+ | Validation |
| `MediatR` | 12.4+ | CQRS |
| `FluentResults` | 3.16+ | Result pattern |
| `PdfPig` | 0.1.8+ | PDF text extraction |
| `DocumentFormat.OpenXml` | 3.2+ | DOCX extraction |
| `ClamAV.Net` | 1.0+ | Virus scanning |
| `Yarp.ReverseProxy` | 2.2+ | API Gateway |
| `OpenTelemetry.Extensions.Hosting` | 1.9+ | Observability |

**Note:** `pgvector.EntityFrameworkCore` and vLLM client packages belong to the **Python RAG service** (`requirements.lock`), not this backend. The `CRA.RagService` scaffolding is unused per ADR 0004.

---

## Implementation Priority

1. **Week 1**: Solution structure, Shared Kernel, Auth Service (OTP + JWT)
2. **Week 2**: Chat Service (SignalR, MongoDB, Sessions/Messages)
3. **Week 3**: File Service (GridFS, Text extraction, Event publishing)
4. **Week 4**: External RAG Integration (bridge, contracts, dataset prep) — Python implements retrieval
5. **Week 5**: API Gateway (YARP), Integration, Docker, Observability

---

## Open Decisions for You

| Decision | Options | Recommendation |
|----------|---------|----------------|
| **CRA dataset ingestion** | One-time bulk vs incremental | Start with bulk load script, add incremental later |
| **Persian text normalization** | Hazm, custom, none | Use Hazm for tokenization + custom normalizer for ZWNJ |
| **Reranker model** | BGE-Reranker-v2-M3, none | Add later if precision@k needs improvement |
| **Deployment target** | K8s (Aspire → K8s), Azure Container Apps, VMs | Aspire for local, K8s for prod |
| **Multi-tenancy** | Single org vs multi-org | Single org for now, add `TenantId` later if needed |
| **Chat history retention** | TTL 1 year, manual delete | TTL index on MongoDB + user-initiated delete |

---

## Next Steps

1. Run the solution creation script (or use the structure above)
2. Implement Shared Kernel first (building blocks)
3. Build Auth Service with sms.ir integration
4. Set up PostgreSQL + pgvector migration for `DocumentChunk`
5. Configure vLLM on H200 for BGE-M3 and Qwen2.5
6. Wire SignalR with JWT authentication
7. Add integration tests with Testcontainers

This architecture scales from single-instance to Kubernetes, keeps services loosely coupled via events, and leverages your H200 for state-of-the-art Persian RAG.
