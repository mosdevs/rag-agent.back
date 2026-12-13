# CRA RAG Chatbot - Backend Implementation Plan

This plan breaks down the architecture into granular, trackable steps with checkboxes. Check off each item as you complete it.

---

## Phase 0: Repository Setup & Tooling

### 0.1 Solution & Project Structure
- [ ] Create solution file `CRA.RagChatbot.sln`
- [ ] Create folder structure per architecture:
  - [ ] `src/CRA.Shared.Kernel/`
  - [ ] `src/CRA.Shared.Messaging/`
  - [ ] `src/CRA.Shared.Observability/`
  - [ ] `src/CRA.AuthService/` (Api, Application, Domain, Infrastructure, Tests)
  - [ ] `src/CRA.ChatService/` (Api, Application, Domain, Infrastructure, Tests)
  - [ ] `src/CRA.RagService/` (Api, Application, Domain, Infrastructure, Tests)
  - [ ] `src/CRA.FileService/` (Api, Application, Domain, Infrastructure, Tests)
  - [ ] `src/CRA.ApiGateway/`
- [ ] Add all projects to solution
- [ ] Create `Directory.Build.props` for common package versions
- [ ] Create `.editorconfig` for consistent formatting
- [ ] Create `.gitignore` for .NET projects

### 0.2 Docker Compose (Local Stack)
- [ ] Create `docker-compose.yml` with all services (PostgreSQL+pgvector, MongoDB, RabbitMQ, Redis)
- [ ] Add healthchecks for all infrastructure services
- [ ] Create `.env.example` for local configuration
- [ ] Test `docker-compose up -d` starts all services cleanly
- [ ] Verify pgvector extension is available in PostgreSQL container

### 0.3 Shared Kernel - Building Blocks
- [ ] **Domain**: Implement `Entity<TId>`, `AggregateRoot<TId>`, `ValueObject`, `IDomainEvent`
- [ ] **Domain**: Add `IDomainEventPublisher` interface
- [ ] **Cqrs**: Implement `ICommand`, `ICommand<TResult>`, `IQuery<TResult>`
- [ ] **Cqrs**: Implement `ICommandHandler<TCommand>`, `ICommandHandler<TCommand, TResult>`, `IQueryHandler<TQuery, TResult>`
- [ ] **Results**: Add `Result<T>`, `Result`, `Error` types (or use FluentResults)
- [ ] **Behaviors**: Create MediatR pipeline behaviors:
  - [ ] ValidationBehavior (FluentValidation)
  - [ ] LoggingBehavior
  - [ ] DomainEventPublishingBehavior
  - [ ] TransactionBehavior (optional, for EF Core)
- [ ] **Messaging**: Define `IMessagePublisher` interface
- [ ] **DI**: Create `DependencyInjection.cs` extension for Shared.Kernel
- [ ] Write unit tests for core building blocks

### 0.4 Shared Messaging - RabbitMQ Implementation
- [ ] Configure MassTransit with RabbitMQ
- [ ] Implement `RabbitMqMessagePublisher` implementing `IMessagePublisher`
- [ ] Set up exchange `cra.events` (topic) with routing keys
- [ ] Add consumer configuration pattern
- [ ] Add serialization (System.Text.Json)
- [ ] Add retry policy and dead-letter handling
- [ ] Create `DependencyInjection.cs` for Shared.Messaging
- [ ] Write integration tests with Testcontainers RabbitMQ

### 0.5 Shared Observability
- [ ] Configure OpenTelemetry (logging, metrics, tracing)
- [ ] Add Aspire integration (optional but recommended)
- [ ] Create standard logging format with correlation IDs
- [ ] Add custom metrics: request duration, queue depth, error rates
- [ ] Create `DependencyInjection.cs` for Shared.Observability

---

## Phase 1: Auth Service (Week 1)

### 1.1 Domain Layer
- [x] Create `User` aggregate root with: `Id`, `PhoneHash`, `PhoneNumber`, `FullName`, `AvatarUrl`, `SettingsJson`, `CreatedAt`, `UpdatedAt`
- [x] Create `RefreshToken` entity with: `Id`, `UserId`, `TokenHash`, `ExpiresAt`, `RevokedAt`, `ReplacedByTokenId`
- [x] Define domain events: `UserRegistered`
- [x] Add value objects: `PhoneNumber` (validation), `UserSettings` (locale, theme)
- [x] Implement domain logic: passwordless auth, token rotation rules

### 1.2 Application Layer
- [x] **Commands**: `SendOtpCommand`, `VerifyOtpCommand`, `RefreshTokenCommand`, `UpdateProfileCommand`
- [x] **Queries**: `GetProfileQuery`
- [x] **Validators**: FluentValidation rules for each command
- [x] **Handlers**: Implement command/query handlers
- [x] **DTOs**: Request/Response DTOs for API
- [x] **Interfaces**: `IOtpProvider`, `IJwtTokenGenerator`, `IUserRepository`, `IRefreshTokenRepository`

### 1.3 Infrastructure Layer
- [x] **EF Core**: `AuthDbContext` with User and RefreshToken configurations
- [x] **Migrations**: Create initial migration for Users and RefreshTokens tables
- [x] **Repositories**: `UserRepository`, `RefreshTokenRepository`
- [x] **sms.ir Integration**: Implement `OtpProvider` with rate limiting (3/min, 10/hour)
- [x] **JWT**: RS256 token generation (access 15min, refresh 30 days with rotation)
- [x] **Token Storage**: SHA256 hash for refresh tokens in DB
- [x] **Event Publishing**: Publish `UserRegistered` event via `IMessagePublisher`

### 1.4 API Layer
- [x] Create `Program.cs` with:
  - [x] JWT Bearer authentication (RS256 validation)
  - [x] Rate limiting policies
  - [x] MediatR registration
  - [x] FluentValidation registration
  - [x] EF Core + PostgreSQL
  - [x] MassTransit/RabbitMQ
  - [x] OpenTelemetry
- [x] **Controllers**:
  - [x] `POST /api/auth/otp/send` - Send OTP
  - [x] `POST /api/auth/otp/verify` - Verify OTP, return tokens
  - [x] `POST /api/auth/refresh` - Refresh access token
  - [x] `GET /api/auth/profile` - Get current user profile
  - [x] `PUT /api/auth/profile` - Update profile
- [x] Add Swagger/OpenAPI documentation
- [x] Add global exception handling

### 1.5 Auth Service Tests
- [x] Unit tests for domain logic
- [x] Unit tests for command/query handlers
- [x] Integration tests for API endpoints (Testcontainers PostgreSQL)
- [x] Contract tests for sms.ir integration (mock)

Implementation notes (2026-12-12):
- Preserved the existing Api/Application/Domain/Infrastructure/Tests boundaries. Security and consistency decisions are recorded in [ADR 0001](adr/0001-auth-security-and-consistency.md); configuration, migration commands, API examples, and operational limits are in [the Auth runbook](../src/CRA.AuthService/README.md).
- PostgreSQL coordinates per-phone OTP limits and single-use verification across replicas. Refresh reuse revokes its family; registration events use a transactional outbox and the versioned `UserRegisteredV1` contract without phone/name payloads.
- Final gates passed: solution build (0 warnings/errors), formatting verification, 98 Auth tests (0 failed/skipped), migration application, and EF model/migration parity. The other service test projects remain empty scaffolds.
- Automated verification uses mocked sms.ir and real disposable PostgreSQL. Live paid SMS and live RabbitMQ delivery were not exercised. The supplied sms.ir credentials are stored only in ignored local configuration.
- The inherited SDK remains the repository-pinned .NET 10 RC2; this phase does not upgrade the SDK. Remaining pre-existing advisory findings in MongoDB compression and Testcontainers SSH dependencies need compatible dependency upgrades; a direct SharpCompress upgrade was rejected after a driver binary-compatibility check failed.

---

## Phase 2: Chat Service (Week 2)

### 2.1 Domain Layer
- [x] Create `Session` aggregate root: `Id`, `UserId`, `Title`, `MessageCount`, `LastMessageAt`, `CreatedAt`
- [x] Create `Message` entity: `Id`, `SessionId`, `Role`, `Content`, `TokenCount`, `MetadataJson`, `CreatedAt`
- [x] Define domain events: `SessionCreated`, `MessageSent`, `SessionDeleted`
- [x] Add business rules: session ownership, message ordering

### 2.2 Application Layer
- [x] **Commands**: `CreateSessionCommand`, `SendMessageCommand`, `DeleteSessionCommand`, `RenameSessionCommand`, `SetTypingCommand`
- [x] **Queries**: `GetSessionsQuery`, `GetMessagesQuery`, `SearchMessagesQuery`
- [x] **Handlers**: Implement all command/query handlers
- [x] **SignalR Integration**: Define `IChatClient` interface, hub methods
- [x] **Interfaces**: `ISessionRepository`, `IMessageRepository`, `IChatHubContext`

### 2.3 Infrastructure Layer
- [x] **EF Core**: `ChatDbContext` for Session/Message projections (read models)
- [x] **Migrations**: Create projections tables
- [x] **MongoDB**: Configure `IMongoDatabase`, collections for `chat_sessions`, `chat_messages`
- [x] **MongoDB Repositories**: Authoritative transactional writes/reads for sessions and messages, durable outbox
- [x] **SignalR Hub**: `ChatHub` with groups (`session-{id}`, `user-{id}`)
  - [x] `JoinSession`, `LeaveSession`
  - [x] `SendMessage` (triggers command)
  - [x] `SetTyping`
- [x] **SignalR Auth**: JWT validation from query string, map to `UserId` claim
- [x] **Event Handlers**: Durable outbox and idempotent subscriber update PostgreSQL projections
- [x] **RAG Service Client**: HTTP client for calling RAG Service `/api/rag/ask`

### 2.4 API Layer
- [x] Create `Program.cs` with all dependencies
- [x] **REST Controllers**:
  - [x] `POST /api/chat/sessions` - Create session
  - [x] `GET /api/chat/sessions` - List user sessions (with pagination)
  - [x] `GET /api/chat/sessions/{id}` - Get session details
  - [x] `PUT /api/chat/sessions/{id}` - Rename session
  - [x] `DELETE /api/chat/sessions/{id}` - Delete session
  - [x] `GET /api/chat/sessions/{id}/messages` - Get messages (pagination)
  - [x] `GET /api/chat/messages/search` - Search messages
- [x] **SignalR Endpoint**: `/hubs/chat`
- [x] Add Swagger documentation

### 2.5 Chat Service Tests
- [x] Unit tests for domain and handlers
- [x] Integration tests for MongoDB operations
- [x] SignalR hub tests (functional)
- [x] End-to-end streaming test with mocked RAG service

Implementation notes (2026-12-12):
- Kept the existing `Api/Application/Domain/Infrastructure/Tests` structure. MongoDB is authoritative for sessions/history; PostgreSQL projections are rebuildable. [ADR 0002](adr/0002-chat-authority-and-delivery.md) resolves the conflicting EF-first example and records ordering, ownership, request deduplication, durable delivery and deletion semantics.
- Added all planned REST endpoints, authorized SignalR groups/typing, validated JWT identity and exact credential forwarding, bounded RAG SSE parsing, cancellation/partial-failure handling, and operator projection rebuild. [Chat runbook](../src/CRA.ChatService/README.md) documents configuration, migration, examples, recovery and upstream contracts.
- Final gates: solution build with 0 warnings/errors, solution formatting verification, 70 Chat tests with 0 failures/skips, real MongoDB replica-set/PostgreSQL operations, migration application and model parity. TRX results were parsed and accounted for all discovered cases. Native disposable MongoDB 7.0.50/PostgreSQL 18.7 replaced unavailable Docker for this run; reusable Testcontainers fixtures remain in the suite.
- Live RabbitMQ delivery and a deployed RAG provider were not exercised; RAG streaming uses a controlled fake/HTTP contract tests until Phase 4. The inherited standalone Compose MongoDB example requires replica-set initialization for Chat. Deploy one Chat API instance until the planned SignalR backplane is configured. No retention duration or tenancy decision was introduced.
- Existing pinned SDK/package versions were preserved. Dependency audit still reports the inherited SharpCompress advisory previously documented in Phase 1; a compatible MongoDB driver/dependency upgrade remains separate work.

---

## Phase 3: File Service (Week 3)

### 3.1 Domain Layer
- [x] Create `UploadedFile` aggregate: `Id`, `UserId`, `OriginalName`, `MimeType`, `SizeBytes`, `GridFsId`, `Status`, `ChunkCount`, `ExtractedTextHash`, `CreatedAt`
- [x] Define events: `DocumentUploaded`, `DocumentProcessingCompleted`, `DocumentProcessingFailed`
- [x] Add status enum: `Uploading`, `Processing`, `Extracted`, `Ready`, `Failed`, `Deleted`

### 3.2 Application Layer
- [x] **Commands**: `UploadFileCommand`, `DeleteFileCommand`, `ProcessFileCommand`
- [x] **Queries**: `GetUserFilesQuery`, `GetFileQuery`
- [x] **Handlers**: Implement all handlers
- [x] **Interfaces**: `IFileStorage` (GridFS), `ITextExtractor`, `IVirusScanner`, `IFileRepository`

### 3.3 Infrastructure Layer
- [x] **EF Core**: `FileDbContext` for UploadedFile metadata
- [x] **Migrations**: Create UploadedFiles table
- [x] **MongoDB GridFS**: Configure GridFS bucket for file blobs
- [x] **Text Extraction**:
  - [x] PDF: PdfPig implementation
  - [x] DOCX: OpenXml implementation
  - [x] TXT: Direct read
  - [x] Streaming extraction for large files
- [x] **Virus Scanning**: Configurable bounded asynchronous ClamAV INSTREAM transport; pinned ClamAV.Net has uncancellable connection/disposal paths (ADR 0003)
- [x] **Chunking ownership**: RAG owns tokenizer-based recursive chunking and Persian normalization; File preserves original extraction text ([ADR 0003](adr/0003-file-quarantine-and-ingestion.md))
- [x] **Background Processing**: Durable SQL work/leases → scan → isolated extraction → transactional outbox publishing an authenticated `DocumentReadyForIngestionV1` reference
- [x] **Progress Tracking**: Update MongoDB `uploaded_files` with progress (0-100)

### 3.4 API Layer
- [x] Create `Program.cs`
- [x] **Controllers**:
  - [x] `POST /api/files/upload` - Multipart upload (max 50MB)
  - [x] `GET /api/files` - List user files (left sidebar)
  - [x] `GET /api/files/{id}` - Get file metadata
  - [x] `GET /api/files/{id}/download` - Download file from GridFS
  - [x] `DELETE /api/files/{id}` - Tombstone immediately; durable GridFS cleanup and versioned downstream chunk-deletion notification
- [x] Add file validation (type, size)
- [x] Add Swagger documentation

### 3.5 File Service Tests
- [x] Unit tests for text extraction (PDF, DOCX, TXT)
- [x] Integration tests for GridFS operations
- [x] ClamAV INSTREAM protocol integration tests (controlled endpoint, including EICAR fixture; live clamd remains an operational smoke check)
- [x] Upload → process → outbox/event publishing workflow tests (real PostgreSQL/GridFS and recording publisher; live RabbitMQ remains an operational smoke check)

### Phase 3 implementation notes

- [ADR 0003](adr/0003-file-quarantine-and-ingestion.md) resolves metadata authority, quarantine, extraction/ingestion ownership, durable cross-store reconciliation and deletion. See [the File Service runbook](../src/CRA.FileService/README.md) for configuration, migrations, API examples and recovery.
- PostgreSQL owns File metadata/work/inbox/outbox; GridFS stores immutable originals/extracted text; MongoDB progress is a versioned mirror. Owner predicates and separate scoped service JWTs protect downloads and extraction references.
- Successful extraction remains `Extracted` until Phase 4 sends a matching owner/generation/hash ingestion acknowledgment. Phase 4 owns tokenizer budgets, normalization, embeddings and physical vector deletion; these are not claimed as implemented here.
- Verification: full solution build with zero warnings/errors; File **88/88**, Auth **98/98**, Chat **70/70** tests passed (**256 total, zero skipped**, TRX counters and records checked); solution `dotnet format --verify-no-changes` and `git diff --check` passed. Real PostgreSQL/MongoDB tests use disposable isolated databases. Controlled scanner responses and recording publishers do not establish live clamd signature detection or RabbitMQ delivery.
- Existing SDK/package versions were preserved; the already pinned EF Design package was added for reviewed File migrations, and the unused ClamAV.Net reference was removed after transport compatibility checks. The dependency audit reports the inherited MongoDB SharpCompress 0.30.1 advisory (GHSA-6c8g-7p36-r338); compatible dependency upgrades remain separate work.

---

## Phase 4: External RAG Integration (Backend scope)

The user clarified that the RAG engine already lives in `/home/mos/Desktop/rag/` and requested **backend changes only**, leaving that Python repository unchanged. [ADR 0004](adr/0004-external-python-rag-integration.md) supersedes the earlier new .NET RAG/pgvector/BGE-M3/Qwen implementation checklist. The existing `CRA.RagService` projects remain unused scaffolding; retrieval, chunking, embeddings, graph indexes and generation belong to the external Python service.

### 4.1 External service boundary
- [x] Inspect the existing Python pipeline and preserve its ownership/models/retrieval structure
- [x] Document the external HTTP/SSE, clarification continuation and File V1 contracts
- [x] Keep Python repository unchanged and avoid implementing a duplicate RAG engine

### 4.2 Chat streaming integration
- [x] Use configurable external origin with validated user JWT forwarding and attachment scope
- [x] Preserve token SSE protocol, cancellation, output bounds and mandatory completion
- [x] Reject invalid UTF-8 and recognize SSE error fields with optional spaces
- [x] Test incremental Persian output, clarification follow-up, cancellation, errors and truncation through real loopback HTTP

### 4.3 Durable File integration
- [x] Add optional authenticated HTTP delivery for existing ingestion/deletion V1 notifications
- [x] Preserve SQL outbox identity, bounded leases/retries/backoff/quarantine and default broker behavior
- [x] Require 202 durable acceptance, disable redirects, bound response/deadline and carry Idempotency-Key
- [x] Keep extracted files unready until matching completion acknowledgment

### 4.4 Completion callback
- [x] Add POST `/api/files/internal/{id}/ingested` with separate service audience/allowed subjects and `files.ingestion.ack` scope
- [x] Map HTTP/broker acknowledgments to one application contract and atomic inbox/effect transaction
- [x] Enforce owner/extraction-generation/hash matching and prevent duplicate/stale/deleted acknowledgments changing state
- [x] Add configuration examples, API documentation, ADR and recovery runbook

### 4.5 Backend verification
- [x] Focused HTTP delivery/streaming tests and real PostgreSQL/MongoDB callback/outbox tests
- [x] Final solution build, affected full suites and formatting gates

### External prerequisites (outside this backend-only request)
- [ ] Existing Python project exposes authenticated ask/ingest/delete APIs
- [ ] Private upload isolation before ranking, graph traversal and parent merging
- [ ] Durable remote ingestion/deduplication, deletion tombstones and completion delivery
- [ ] Durable owner/session-bound clarification continuation and built indexes
- [ ] Live end-to-end Python/model/search-quality validation and deployment benchmarks

Verification (2026-12-12): solution build passed with zero warnings/errors; solution formatting verification and `git diff --check` passed. File **146/146**, Chat **85/85**, Auth **98/98** tests passed (**329 total**, zero failures/skips), with TRX counters and every result record checked. Real disposable PostgreSQL 18.7 and MongoDB 7.0.50 replica-set databases replaced unavailable Docker; controlled external HTTP endpoints supplied streaming/delivery responses. No Python model calls or live RabbitMQ delivery were exercised. Existing package/SDK versions were preserved.

Backend HTTP delivery defaults to disabled until these prerequisites are implemented. Controlled external endpoints validate this backend contract; they are not evidence of live Python integration. No GPU deployment or model/provider migration was performed.

---

## Phase 5: API Gateway & Integration (Week 5)

### 5.1 YARP API Gateway
- [x] Create `CRA.ApiGateway` project
- [x] Configure `Program.cs` with YARP ReverseProxy
- [x] **Routes** (architecture updated by ADRs 0004/0005):
  - [x] `/api/auth/**` → Auth Service; anonymous OTP send/verify and refresh POST exceptions
  - [x] `/api/chat/**` → Chat Service
  - [x] `POST /api/rag/ask` → external Python RAG; unpublished ingestion/admin routes stay private
  - [x] `/api/files/**` → File Service; `/api/files/internal/**` excluded
  - [x] `/hubs/chat` plus negotiation/transport subpaths → Chat Service (WebSockets and SSE)
- [x] **Clusters**: Define destinations for each service
- [x] **Authentication**: RS256 JWT issuer/audience/signature/lifetime/subject validation and public-key rotation
- [x] **Rate Limiting**: Bounded fixed-window policies per route and validated subject/anonymous peer IP
- [x] **CORS**: Exact configured frontend origins; explicit hub origin checks
- [x] **Health Checks**: Separate liveness and bounded aggregate readiness from all destinations
- [x] **Request Logging**: Safe correlation ID propagation; query-token and sensitive URL redaction

### 5.2 Service-to-Service Communication
- [x] Configure static Compose service names and configurable cluster origins resolved through normal service DNS; K8s manifests remain Phase 8
- [x] Add bounded HTTP retry, circuit-breaker, concurrency and timeout policies; automatic retries only for GET/HEAD
- [x] Configure HttpClient factories with policies, retaining typed-client deadlines and durable outbox retry semantics
- [x] Add distributed HTTP tracing/header propagation; live RabbitMQ trace validation remains Phase 7

### 5.3 Cross-Cutting Concerns
- [x] **Global Exception Handling**: Sanitized shared ProblemDetails with consistent correlation/trace identity
- [x] **Correlation IDs**: Middleware to validate/generate/propagate `X-Correlation-ID`
- [x] **API Versioning**: Existing routes are v1; explicit additive `/api/v2/...` routes and compatibility overlap for breaking contracts ([ADR 0005](adr/0005-gateway-and-local-integration.md))
- [x] **Security Headers**: HSTS/HTTPS, CSP/nosniff/frame/referrer restrictions and explicit trusted proxies

### 5.4 Docker Compose - Full Stack
- [x] Update root `docker-compose.yml` to include Auth/Chat/File/Gateway and private infrastructure; fourth bounded context remains the configurable external Python RAG per ADR 0004
- [x] Configure dependencies/startup order, authenticated MongoDB replica-set initialization, isolated database accounts and explicit migration jobs
- [x] Add actual service environment mappings, generated file-backed secrets, localhost TLS and container resource restrictions
- [x] Validate Compose configuration, bootstrap secret generation, pinned image manifests and shell syntax
- [ ] Build container images and test full stack: `docker compose up -d` (Docker socket access denied in this environment)
- [ ] Verify live Compose inter-service communication and daemon health checks
- [ ] Test live end-to-end flow: Upload → Process → Chat → external Python RAG (requires the external APIs/private indexes and runtime prerequisites in Phase 4)

Implementation notes (2026-12-12):
- Preserved the existing project boundaries and external Python RAG ownership. [ADR 0005](adr/0005-gateway-and-local-integration.md), [Gateway runbook](../src/CRA.ApiGateway/README.md) and [Docker runbook](../src/docker/README.md) describe routes, trust, versioning, limits, secrets, migrations and outstanding operational gates.
- Gateway functional tests use real YARP and controlled HTTP/WebSocket/SSE destinations; shared transport tests cover sanitized errors, proxy trust, correlation, privacy and safe HTTP resilience. Tests caught unsafe-method retries on transport exceptions/timeouts in the pinned helper behavior; the final predicate reads the original request from the resilience context and allows only GET/HEAD retries for every outcome.
- Local stack deploys no .NET RAG scaffold or model containers. File HTTP ingestion remains disabled, and gateway readiness fails until the configured external RAG `/ready` succeeds. Redis provisioning does not claim a SignalR backplane or distributed edge rate limiting.
- The inherited .NET 10 RC2 SDK is preserved. The added stable `Microsoft.Extensions.Http.Resilience` 9.5.0 dependency is centrally pinned. NuGet audit still reports the inherited SharpCompress 0.30.1 advisory (GHSA-6c8g-7p36-r338); no new advisory was reported for HTTP resilience.
- Final verification: solution restore and build passed (0 warnings/errors); solution formatting verification and `git diff --check` passed; solution `dotnet test --no-build --no-restore` passed **406/406** cases: Auth **98**, Chat **85**, File **146**, Gateway **45**, shared transport **32**, zero failed/skipped. TRX counters and every individual result record were checked; the unused RAG scaffold contains zero tests. Real disposable PostgreSQL 18.7/MongoDB 7.0.50 replica-set instances supported service verification.
- Release publishing and EF idempotent SQL generation passed for Auth/Chat/File. Compose normal/migration profiles, secret generation/TLS/PFX/nonoverwrite checks, entrypoint JWT/secret mappings, shell/JS syntax and official image manifest pins passed. Docker build/up, live broker/scanner behavior and live Python/model quality remain unverified; controlled backend endpoints and disposable stores do not establish those outcomes.

---

## Phase 6: CRA Dataset Preparation and External Import

[ADR 0006](adr/0006-cra-dataset-preparation.md) reconciles this phase with the accepted external Python RAG boundary. Backend preparation preserves original documents and provenance; chunking, embeddings, both retrieval stores and generation remain Python responsibilities. The former .NET `DocumentChunk`/pgvector HNSW checklist is superseded for this boundary.

### 6.1 Backend dataset preparation
- [x] Inspect the backend and `/home/mos/Desktop/rag/` for a CRA dataset and existing ingestion entry points; found no CRA JSON/JSONL/CSV/Parquet export or built Python indexes
- [x] Add an offline .NET 10 preparation tool under `CRA.RagService/Tools/DatasetPreparation` without changing the service layers or Python repository
- [x] Read bounded strict UTF-8 JSON/JSONL/CSV with explicit case-sensitive source-field mappings; preserve original Persian text and provenance
- [x] Emit canonical unchunked schema-v1 documents with `sourceType: cra_dataset`, stable dataset/source identity, revision, content SHA256, title/URL and explicit corpus-policy reference
- [x] Produce deterministic bounded JSONL batches, per-batch/input hashes, manifest status and preparation progress; verify checkpoints on explicit resume
- [x] Document mapping to Python `Document.id_`/text/metadata and propagation through shared hierarchy/graph provenance; keep corpus scope distinct from private File uploads
- [x] Add focused synthetic-fixture tests, CLI/runbook examples and final build/format checks

### 6.2 Incremental ingestion design (execution remains future work)
- [x] Define stable-ID comparison using content and provenance/policy hashes, generation-safe upserts/tombstones and publication only after both stores are ready
- [x] Require explicit authoritative snapshot/deletion semantics; missing records in a partial export do not authorize deletion
- [ ] Implement and validate external incremental ingestion, durable checkpoints, reconciliation and revision publication

### 6.3 Real corpus and external acceptance gates (Python service responsibility)
- [ ] Obtain an approved real CRA export and record its provenance, redistribution rights, audience and accepted field mapping
- [ ] If the source is Parquet, perform a separately reviewed conversion and retain the original export hash/conversion recipe; the backend tool supports JSON/JSONL/CSV only
- [ ] Approve/enforce the `cra_corpus` access policy in external retrieval before ranking, graph traversal, parent merging, caching and citations; a preparation scope reference does not grant access
- [ ] Implement the external adapter/import contract and run a real controlled bulk load with shared-hierarchy and both-store indexing progress **(Python service)**
- [ ] Verify representative Persian search relevance, source citations, insufficient-evidence behavior and corpus/private-upload isolation on the real dataset **(Python service)**

Implementation notes (2026-12-12):
- The existing `CRA.RagService` API and service layers remain scaffolding; only an offline preparation utility is added. No database, schema, package, model/provider or Python-repository change is introduced. See [ADR 0006](adr/0006-cra-dataset-preparation.md) and the [preparation runbook](../src/CRA.RagService/Tools/DatasetPreparation/README.md).
- Source discovery found only four arXiv demonstration PDFs in the Python repository and `storage/.gitkeep`; these are not a CRA corpus. Real export acquisition, approved mapping/access policy and external import/search acceptance remain pending.
- `preparing`/`prepared` and progress counts describe local preparation. Resume verifies identical input/settings and committed hashes, then replays the same canonical batches; it does not submit data or establish indexed/searchable state. Generated artifacts contain original text and must remain protected and outside Git.
- Final verification: Solution restore/build passed with zero warnings/errors; solution formatting verification and git diff --check passed. Solution tests passed 474 cases with zero failed/skipped; all TRX counters and individual results were parsed. Dataset preparation and CLI behavior use synthetic fixtures; existing service suites use disposable local PostgreSQL 18.7 and MongoDB 7.0.50 replica-set databases. Python code and real model/indexing operations were not exercised. Existing SDK/package versions were preserved.
- No actual corpus bulk load, model call, HNSW/index construction or search-quality evaluation was performed. Incremental execution remains future external work; only its change-detection/publication design is recorded.

---

## Phase 7: Testing, Observability & Polish

[ADR 0007](adr/0007-testing-and-observability.md) records the backend implementation and its acceptance boundaries. Existing service authority and external Python RAG ownership remain unchanged. Controlled providers and native test stores establish backend behavior; live deployment and model acceptance remain separate gates.

### 7.1 Integration & Contract Tests
- [x] Retain service-owned xUnit/Testcontainers integration suites, with dedicated disposable PostgreSQL/MongoDB alternatives for hosts without Docker
- [x] Add executable HTTP/event/SSE contracts and native MassTransit in-memory trace propagation; no additional Pact infrastructure or test-framework dependency
- [x] Add cross-service acceptance suite using the actual Auth/Chat/File API entry points, Auth-issued JWTs, real SQL migrations, MongoDB transactions and GridFS
- [x] Verify registration → login/refresh → session → Persian SignalR stream → committed answer
- [x] Verify upload → quarantine → isolated extraction → durable content-reference delivery → authenticated extraction fetch/hash → acknowledgment-before-ready → attachment answer and foreign-owner denial → deletion
- [x] Verify ordered history and request deduplication across reconnections; truncated external SSE never commits a partial assistant answer
- [x] Add reproducible solution verification and strict TRX discovery/counter/individual-result validation
- [ ] Run the same operational flows through the deployed Gateway/TLS, real broker/scanner and external Python private indexes/model

### 7.2 Observability
- [x] Use native MassTransit tracing/metrics; persist bounded optional W3C parent identity in Auth/File SQL outbox, File work and Chat Mongo outbox for retry/restart continuity
- [x] Verify durable parent capture/restoration against real stores and native in-memory send/consume propagation
- [x] Measure complete remote RAG SSE consumption with bounded completed/cancelled/incomplete outcomes
- [x] Emit structured UTC JSON logs with correlation and trace/span scope; suppress unsafe native transport logs and exclude fault spans containing immutable private exception events
- [x] Add private, pinned Collector/Prometheus/Tempo/Grafana Compose overlay and authenticated loopback Grafana with generated ignored secret
- [x] Provision request latency percentiles, errors, native SignalR active connections, remote RAG duration/outcomes and RabbitMQ queue panels
- [x] Add six tested local alert rules covering errors, latency, absent/down telemetry, queue backlog and actual filesystem capacity
- [x] Validate native monitoring configurations, alert scenarios, dashboard PromQL and synthetic Collector → Prometheus/Tempo wire behavior
- [ ] Verify live Gateway → service → RabbitMQ traces, actual queue metrics, SignalR series and Grafana UI in Docker
- [ ] Connect trusted external Python stage, DCGM GPU and node filesystem exporters; empty targets do not claim stage/GPU/disk coverage
- [ ] Configure approved notification receivers and verify outbound alert delivery

### 7.3 Performance Tuning
- [x] Review existing PostgreSQL/MongoDB/broker pool lifetimes, timeouts and bounded concurrency; document per-replica capacity budgeting
- [x] Preserve one Chat replica until a tested SignalR backplane/topology is supplied; Redis provisioning alone does not establish scale-out
- [ ] Measure representative deployment load and saturation before changing pool/concurrency limits
- [ ] Tune external Python retrieval indexes, model batching and GPU concurrency with measured evidence; the unused .NET RAG scaffold owns no live HNSW/vLLM configuration
- [ ] Implement and validate SignalR multi-instance topology when scale-out is required

### 7.4 Security Hardening
- [x] Verify endpoint validation, ownership and foreign-attachment denial through service and cross-service suites
- [x] Verify distributed per-phone Auth limits and per-instance Gateway/File limits; document their different scopes
- [x] Verify upload signatures, streamed size/type limits, quarantine, scanner failure and extraction bounds
- [x] Verify RS256 signature/algorithm, issuer/audience, lifetime/skew and claims checks; OTP/refresh replay and race behavior
- [x] Verify restricted CORS, forwarded-header trust, sanitized telemetry and query-credential handling
- [x] Keep generated secrets outside Git and monitoring endpoints private; preserve explicit external/provider security prerequisites

### 7.5 Documentation
- [x] Add Development-only Gateway Swagger UI with exact GET proxies to Auth/Chat/public File documents; exclude internal File operations from its public spec
- [x] Record accepted backend decisions in ADR 0007 and update Architecture
- [x] Add verification, deployment/migration order, readiness, recovery, security-evidence and monitoring runbooks
- [x] Preserve existing deployment guide and explicitly record live deployment/external acceptance gates

Implementation notes (2026-12-12):
- No Python changes, provider/framework upgrades, production deployment or measured performance improvement are claimed. The obsolete MassTransit instrumentation adapter is removed in favor of the installed native source/meter.
- Auth/File SQL changes are additive nullable 55-character TraceParent columns; apply migrations before new binaries. Legacy pending work remains deliverable without context. Chat's diagnostic field is optional. No event payload/business contract is changed.
- Backend verification results: The pinned-SDK solution restore/build and formatting verification passed with zero build warnings/errors. All **499/499** tests passed across seven suites: Auth **98**, Chat **90**, File **147**, dataset preparation **68**, Gateway **55**, shared observability **38**, cross-service acceptance **3**. TRX suite discovery, counters and all individual results were validated; zero failed/skipped. Real disposable PostgreSQL 18.7 and MongoDB 7.0.50 replica-set stores supported persistence/acceptance checks. Auth/File model parity and idempotent deployment SQL generation passed. Shell/Python syntax and git diff --check passed.
- Monitoring native configuration checks, six alert scenarios, 14 dashboard PromQL queries, secret/nonoverwrite checks and synthetic OTLP metric/trace readback passed. Docker socket access remains unavailable; image build/startup, live broker/scanner/Grafana, outbound alerts and actual external Python/model/index/GPU acceptance remain pending.
- Use the [operations runbook](../src/operations/README.md), [acceptance suite](../src/CRA.IntegrationTests/README.md), [monitoring runbook](../src/docker/monitoring/README.md) and [ADR 0007](adr/0007-testing-and-observability.md) for evidence and remaining gates.

---

## Phase 8: Deployment Preparation

### 8.1 Container Images
- [x] Optimize multi-stage images for the four backend services and isolated Auth/Chat/File migration jobs; preserve the repository-pinned SDK and exclude secrets/build artifacts from the context
- [ ] Build and publish release images to the registry (manual, verified GitHub workflow; not run in this task)
- [ ] Scan the release images for vulnerabilities (blocking HIGH/CRITICAL CI gate; no registry images were available to scan in this task)

### 8.2 Kubernetes / Production Config
- [x] Create provider-neutral Kustomize staging/production references for Gateway, Auth, Chat and File; Python owns RAG per ADR 0004
- [x] Configure autoscaling for Gateway/Auth/File; keep Chat at one replica with no overlapping rollout until its SignalR backplane is tested; configure PodDisruptionBudgets
- [x] Set initial CPU, memory, ephemeral-storage and parser scratch limits; configure External Secrets contracts, verified edge and service TLS, and restrictive NetworkPolicy templates
- [ ] Apply real public/private endpoints, trusted proxy addresses, controller/CA/secret-store identities and restrictive egress addresses from the selected hosting environment
- [ ] Configure managed Auth/Chat/File PostgreSQL, MongoDB replica-set and RabbitMQ infrastructure; their provider and host are open decisions. Python-owned vector indexes/pgvector are outside this backend deployment
- [ ] Complete production deployment using the pinned supported .NET 10.0.405 SDK and 10.0.16 runtime after approved hosting, external RAG, registry and security gates; no production deployment was authorized here

### 8.3 CI/CD Pipeline
- [x] Add GitHub Actions PR/main verification plus explicit manual release, immutable runtime/migration image digests and blocking image scans
- [x] Add protected staging → production deployment flow that promotes the same digest set; no push or automatic production deployment
- [x] Generate and review separate idempotent EF migration images; run isolated TLS-verified Auth, Chat and File migration jobs sequentially, with advisory locking and no API startup migrations
- [x] Add read-only, bounded post-deploy checks for TLS, authorization, private File routes, database-backed Auth/Chat/File reads and SignalR negotiation
- [ ] Run the GitHub image build and vulnerability scan, then deploy/smoke-test staging and production against approved hosted infrastructure

Phase 8 implementation notes (2026-12-12): ADR 0008 records the deployable backend scope and explicit hosting/provider prerequisites. See the Kubernetes guide at ../src/deploy/kubernetes/README.md and release guide at ../src/ci/README.md. Four-service publish and all three migration SQL generation/application/replay were validated locally against disposable PostgreSQL; image builds, registry publication/scanning and cluster deployment remain unexecuted because Docker daemon and hosting infrastructure/credentials were unavailable. Inspection of `/home/mos/Desktop/rag/` confirmed it is currently a CLI/library without an HTTP server, JWT validation, File adapter, container packaging or deployment manifests; full-stack RAG deployment remains blocked until those external capabilities are implemented and accepted. The SQL BOM failure and prerelease EF-tool runtime setting were fixed. Database products remain existing externally owned infrastructure; no cloud, pgvector engine, Python model, GPU, managed broker, or tenant/retention choices were introduced.

---

## Open Decisions (Track Resolution)

### Backend Decisions

| Decision | Options | Status | Resolution |
|----------|---------|--------|------------|
| Auth identity, credentials, and registration delivery | Phone hashing, distributed OTP, refresh rotation, event privacy | ☑ Resolved | [ADR 0001](adr/0001-auth-security-and-consistency.md): keyed phone lookup, PostgreSQL coordination, RS256, token families, transactional outbox |
| Chat authority, ordering and durable delivery | MongoDB source of truth, projection replay, stream races and tombstones | ☑ Resolved | [ADR 0002](adr/0002-chat-authority-and-delivery.md) |
| File quarantine, authority and ingestion ownership | SQL metadata/work/outbox, immutable GridFS, tokenizer owner, deletion | ☑ Resolved | [ADR 0003](adr/0003-file-quarantine-and-ingestion.md) |
| Gateway boundary, HTTP policies and local stack | Route exemptions, private operations, retry/trust/versioning and external RAG deployment | ☑ Backend resolved; live stack pending | [ADR 0005](adr/0005-gateway-and-local-integration.md) |
| CRA dataset ingestion | Offline preparation, corpus scope and external generation publication | ☑ Backend preparation/design resolved; real corpus/import pending | [ADR 0006](adr/0006-cra-dataset-preparation.md): initial reviewed bulk preparation; external incremental execution and corpus acceptance remain gated |
| RAG service ownership | New .NET service vs existing external Python service | ☑ Resolved | [ADR 0004](adr/0004-external-python-rag-integration.md): existing Python owns RAG; backend-only HTTP/event integration |
| Backend testing and operational telemetry | Durable parent identity, native instrumentation, private monitoring and acceptance boundaries | ☑ Backend resolved; live acceptance pending | [ADR 0007](adr/0007-testing-and-observability.md): controlled cross-service acceptance, additive trace metadata, bounded metrics and explicit runtime/provider gates |
| Deployment target | K8s (Aspire → K8s), Azure Container Apps, VMs | ☐ Pending | |
| Multi-tenancy | Single org vs multi-org | ☐ Pending | |
| Chat history retention | TTL 1 year, manual delete | ☐ Pending | |

### External Python RAG Decisions (Not Backend Scope — See ADR 0004)

| Decision | Options | Status | Resolution |
|----------|---------|--------|------------|
| Persian text normalization | Hazm, custom, none | ☐ Pending | Python owns chunking/normalization; backend preserves raw extraction |
| Reranker model | BGE-Reranker-v2-M3, none | ☐ Pending | Python owns retrieval pipeline; backend does not enforce |
| Embedding model | BGE-M3 (1024-dim) vs OpenAI text-embedding-3-large (3072-dim) | ☐ Pending | Architecture target: BGE-M3; Python currently uses OpenAI |
| Generation model | Qwen2.5-14B vs OpenAI gpt-5.6-luna | ☐ Pending | Architecture target: Qwen2.5; Python currently uses OpenAI |
| Vector store | pgvector + HNSW vs LlamaIndex file-based | ☐ Pending | Architecture target: pgvector; Python currently uses LlamaIndex |
| Chunking strategy | 512 tokens / 64 overlap vs Hierarchical 2048/512/128 | ☐ Pending | Architecture target: 512/64; Python currently uses Hierarchical |
| Hybrid search | pgvector + tsvector BM25 + RRF vs AutoMergingRetriever | ☐ Pending | Architecture target: BM25+RRF; Python currently uses AutoMergingRetriever |

---

## Progress Tracking

```
Phase 0: Repository Setup          [ ] [ ] [ ] [ ] [ ]  0/5
Phase 1: Auth Service              [x] [x] [x] [x] [x]  5/5
Phase 2: Chat Service              [x] [x] [x] [x] [x]  5/5
Phase 3: File Service              [x] [x] [x] [x] [x]  5/5
Phase 4: External RAG (backend)    [x] [x] [x] [x] [x]  5/5; external prerequisites pending
Phase 5: API Gateway & Integration [x] [x] [x] [ ]      3/4; Compose assets complete, live stack/external acceptance pending
Phase 6: CRA Dataset Preparation   [x] [ ] [ ]         1/3; local preparation complete, incremental design recorded; real corpus/import/quality pending
Phase 7: Testing & Observability   [x] [ ] [ ] [x] [x]  3/5; backend tests/security/docs complete; live monitoring, measured tuning and external acceptance pending
Phase 8: Deployment Preparation    [ ] [ ] [ ] [ ]      0/4
```

---

## Notes

- Each phase builds on the previous; complete Phase 0-1 before starting Phase 2
- Phases 3-4 can be developed in parallel by different team members
- RAG deployment and model setup belong to the existing external Python project (ADR 0004)
- Keep the `plan.md` updated - check off items as you go
- Add new items discovered during implementation
- Record decisions in the "Open Decisions" table as they're made
