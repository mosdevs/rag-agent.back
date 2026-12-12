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

### 3. RAG Service (Knowledge & Retrieval)

**Accepted boundary update (2026-12-12):** RAG already lives in the separate Python repository `/home/mos/Desktop/rag/`. It owns LlamaIndex hierarchical/property-graph retrieval and LangGraph clarification/generation. Per the user, this backend integrates with that service and leaves its code unchanged; it does not implement a second RAG engine. [ADR 0004](adr/0004-external-python-rag-integration.md) supersedes the .NET/pgvector/BGE-M3/Qwen examples below for this boundary. Existing `CRA.RagService` projects are unused scaffolding. See the [integration runbook](../src/CRA.RagService/README.md) for required HTTP/SSE, File delivery, acknowledgment and ownership contracts. The current project at `/home/mos/Desktop/rag/` is a CLI/library: `main.py` reads with `input()` and calls `stream_turn` in-process. It has no HTTP server, JWT validation, File client/callback, Dockerfile, locked dependency manifest, or deployment resources. Live Chat integration and private upload indexing remain pending external work; this backend repository does not package or alter the Python project.

**Accepted dataset preparation update (2026-12-12):** [ADR 0006](adr/0006-cra-dataset-preparation.md) and the [dataset preparation runbook](../src/CRA.RagService/Tools/DatasetPreparation/README.md) define the Phase 6 backend scope. An offline utility under `CRA.RagService/Tools/DatasetPreparation` validates JSON/JSONL/CSV and emits original, unchunked CRA documents with stable identities, revision/content hashes, citation provenance, explicit corpus-policy references and resumable preparation manifests. The external Python adapter must map document identity/text/metadata into its shared hierarchy and both retrieval stores; that adapter and real indexing remain pending. `accessScope: cra_corpus` and `prepared` status grant neither public access nor searchable/indexed state. No real CRA export was found in the backend or Python repository, and no bulk load, HNSW build or search-quality validation is claimed. Parquet conversion requires separately recorded original-export provenance. The .NET RAG API remains undeployed scaffolding, and the Python repository remains unchanged.

**Bounded Context**: Document ingestion, vector search, answer generation
- **Ingestion pipeline**: CRA dataset + user uploads → chunk → embed → store
- **Embeddings**: **BGE-M3** on H200 (1024-dim, Persian-optimized)
- **Vector store**: **pgvector** with HNSW index (`DocumentChunk.Embedding vector(1024)`)
- **Hybrid search**: Vector similarity + PostgreSQL `tsvector` BM25
- **Reranking**: Optional cross-encoder (pluggable)
- **Generation**: **Qwen2.5-14B** on H200 via vLLM/TGI (streaming)
- **Commands**: `IngestDocument`, `DeleteDocument`, `Reindex`
- **Queries**: `Search`, `Ask` (full RAG pipeline)
- **Events consumed**: `DocumentReadyForIngestion`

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

## RAG Pipeline (Persian, H200 GPU)

### Embedding Model: BGE-M3
- **Dimensions**: 1024
- **Max tokens**: 8192
- **Persian support**: Excellent (trained on multilingual data)
- **Deployment**: vLLM / TGI on H200 (FP8 quantization for throughput)
- **Batch size**: 32-64 for ingestion throughput

### Generation Model: Qwen2.5-14B-Instruct
- **Context**: 32K tokens (sufficient for RAG + history)
- **Persian**: Native support, instruction-tuned
- **Deployment**: vLLM with PagedAttention, streaming enabled
- **Quantization**: AWQ 4-bit or FP8 for H200

### Chunking Strategy
```csharp
// RecursiveCharacterTextSplitter with Persian-aware separators
var splitter = new RecursiveCharacterTextSplitter(
    chunkSize: 512,           // tokens (not chars)
    chunkOverlap: 64,
    separators: [
        "\n\n", "\n", "۔", "؟", "!", "؟", ".", " ", ""  // Persian punctuation
    ]
);
```

### Hybrid Search Query
```sql
-- Vector similarity (pgvector HNSW)
SELECT id, content, 1 - (embedding <=> $1) AS similarity
FROM document_chunks
WHERE source_type = 'cra_dataset' OR source_id IN ($2)  -- user's attached files
ORDER BY embedding <=> $1
LIMIT 20;

-- BM25 (PostgreSQL tsvector)
SELECT id, content, ts_rank_cd(to_tsvector('persian', content), plainto_tsquery('persian', $1)) AS rank
FROM document_chunks
WHERE to_tsvector('persian', content) @@ plainto_tsquery('persian', $1)
ORDER BY rank DESC
LIMIT 20;

-- Combine: RRF (Reciprocal Rank Fusion) or weighted score
```

### RAG Ask Endpoint
```
POST /api/rag/ask
{
  "question": "مراحل صدور مجوزURLConnection چیست؟",
  "sessionId": "guid",
  "attachedFileIds": ["guid1", "guid2"],
  "options": {
    "topK": 5,
    "useHybridSearch": true,
    "rerank": true,
    "temperature": 0.3,
    "maxTokens": 2048
  }
}
```

**Response**: Server-Sent Events (SSE) or SignalR streaming tokens

---

## Testing and operational observability

**Accepted Phase 7 update (2026-12-12):** [ADR 0007](adr/0007-testing-and-observability.md) preserves the service layers and external Python RAG boundary. The backend adds actual Auth/Chat/File cross-service acceptance scenarios, optional persisted W3C trace parents across durable work/outboxes, native MassTransit/SignalR telemetry, bounded remote SSE latency/outcomes, UTC JSON logs, Development-only Gateway Swagger with a public File spec, and an optional private Collector/Prometheus/Tempo/Grafana overlay. See [verification and operations](../src/operations/README.md), [acceptance suite](../src/CRA.IntegrationTests/README.md) and [monitoring runbook](../src/docker/monitoring/README.md). Additive Auth/File trace migrations precede new binaries. Native messaging fault spans containing immutable exception bodies are omitted for privacy; sanitized worker logs and failure metrics remain. No domain/data authority, Python/model code, tenancy or retention decision changes. Live broker/container/Grafana/external model acceptance and measured scale/performance remain explicit gates.

---

## Deployment preparation (Phase 8, 2026-12-12)

ADR 0008 and the Kubernetes deployment guide add provider-neutral staging/production Kustomize references for the four deployed backend services (YARP, Auth, Chat, File). RAG retrieval/indexing/model serving remain in the existing Python repository under ADR 0004; no GPU/model or unused .NET RAG deployment is created. Chat stays at one instance with recreate-only updates until a tested SignalR backplane exists. Per-service verified TLS, External Secrets contracts, restrictive fail-closed NetworkPolicies, bounded resources, health checks, PDBs, and HPA for Gateway/Auth/File are represented; real endpoints, controller, trust, secrets, broker/storage infrastructure and CNI selectors require an approved hosting decision.

The GitHub Actions pipeline in .github/workflows verifies PRs/main and publishes immutable runtime and migration digests only through an explicit manual release. It blocks on HIGH/CRITICAL image findings, applies sequential TLS-verified migrations before workloads, and promotes matching digests through protected staging/production with read-only service smoke checks. Docker image builds/scans, registry publication, cluster rollout, and production external acceptance remain unverified. The repository is pinned to .NET 10 RC2; replace its SDK/runtime with an approved supported release before any production rollout. See the release guide at ../src/ci/README.md for required environment setup and remaining operational gates.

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
├── CRA.RagService/
│   ├── CRA.RagService.Api/            # Controllers, Program.cs
│   ├── CRA.RagService.Application/    # Ingestion, Search, Ask handlers
│   ├── CRA.RagService.Domain/         # DocumentChunk, EmbeddingProvider, LlmProvider
│   ├── CRA.RagService.Infrastructure/ # EF Core (pgvector), vLLM clients, RabbitMQ
│   └── CRA.RagService.Tests/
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
└── docker-compose.yml                 # Full local stack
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
| `pgvector.EntityFrameworkCore` | 0.2+ | Vector support |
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

---

## Implementation Priority

1. **Week 1**: Solution structure, Shared Kernel, Auth Service (OTP + JWT)
2. **Week 2**: Chat Service (SignalR, MongoDB, Sessions/Messages)
3. **Week 3**: File Service (GridFS, Text extraction, Event publishing)
4. **Week 4**: RAG Service (pgvector, BGE-M3, Qwen2.5, Hybrid search)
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