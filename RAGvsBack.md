# RAG ↔ Backend Integration Guide

Developer handoff — 2026-12-12. Verified against backend commit `06cb7f91cc1efb39bad30dfcf9d10836f6cea3c4`.

This guide defines the API that the existing Python project at `/home/mos/Desktop/rag/` must expose to connect to this backend. It describes implemented backend behavior and the Python work still required. It does not establish that a live Python API, GPU host, or end-to-end deployment already exists.

## 1. Ownership and implementation scope

Extend the existing Python engine; do not create another RAG project. Reuse its hierarchical retrieval, property graph, LangGraph clarification flow, models, and indexes. `CRA.RagService` in the backend is unused scaffolding from the original repository setup. It is not the service to deploy and does not implement this Python engine.

| Component | Responsibility |
| --- | --- |
| Auth service | User authentication and user access JWTs. |
| Chat service | Session ownership, user/assistant message persistence, generation lifecycle, frontend SignalR streaming. |
| File service | Upload quarantine/scanning, extraction, canonical file ownership/status, extracted-text access, durable notification outbox. |
| External Python RAG | API authentication, scoped retrieval, chunking/embeddings, both indexes, generation/clarification, durable ingestion/deletion jobs and checkpoints. |

```mermaid
flowchart LR
    UI[Frontend] --> Chat[Chat service]
    Chat -->|User JWT + question; SSE response| RAG[Existing Python RAG + API adapter]
    File[File service outbox] -->|Service JWT; ingest/delete notifications| RAG
    RAG -->|Scoped service JWT; fetch extracted text| File
    RAG -->|Scoped service JWT; indexing acknowledgment| File
```

Services communicate through these APIs. Python must not read the Auth, Chat, or File databases/GridFS directly. Its own job, checkpoint, vector, and graph stores remain its responsibility. The accepted external-service boundary supersedes the earlier .NET/pgvector/model-provider implementation examples; connecting the services does not require a model migration.

**No mandatory backend code change is needed for the contracts below.** Python implementation, deployment credentials/configuration, and live acceptance tests are still required. Optional contract extensions are listed in section 10.

### Existing Python code to adapt

- `main.py` is a CLI that loads indexes and reads/prints text; it is not an HTTP server.
- `graph.py` contains the reusable graph and clarification continuation. Adapt its message iterator to yield HTTP tokens; do not capture shared stdout to serve concurrent requests.
- Its current `InMemorySaver` and random CLI thread ID need a durable, authenticated session mapping for service use.
- `retrieval/hierarchical.py` and `retrieval/knowledge_graph.py` currently use global retrieval. Private uploads require scope enforcement throughout both paths.
- `ingestion/shared_nodes.py` currently builds from local documents. Add durable per-file processing/deletion around the existing pipeline.

Keep the local CLI usable if needed. Load required models/indexes once per worker where appropriate, and expose readiness only when the worker can safely serve its advertised capabilities.

## 2. Endpoint map and authentication

| Caller → receiver | Endpoint | Credential | Success |
| --- | --- | --- | --- |
| Chat → Python | `POST /api/rag/ask` | Original user access JWT | `200`, `text/event-stream`, tokens then `[DONE]` |
| File → Python | `POST /api/rag/ingest` | Dedicated File-to-RAG service JWT | Exactly `202`, after durable acceptance |
| File → Python | `POST /api/rag/delete` | Dedicated File-to-RAG service JWT | Exactly `202`, after durable acceptance |
| Python → File | `GET /api/files/internal/{fileId}/extracted?userId={ownerId}&version={extractionVersion}` | File internal service JWT with `files.extract.read` | `200`, raw UTF-8 text |
| Python → File | `POST /api/files/internal/{fileId}/ingested` | File internal service JWT with `files.ingestion.ack` | `204`, durable acknowledgment processing |
| Python → File | `GET /api/files/{fileId}` | Forwarded user JWT | `200`, owned file metadata |
| Python → Chat | `GET /api/chat/sessions/{sessionId}` | Forwarded user JWT | `200`, owned session |
| Python → Chat | `GET /api/chat/sessions/{sessionId}/messages?afterSequence=0&limit=100` | Forwarded user JWT | `200`, paged history, when needed |

Use exact paths without relying on trailing-slash redirects. Backend RAG HTTP clients disable redirects. Verify TLS certificates; do not bypass validation.

### User JWT: Chat → Python

Python must validate the JWT independently: RS256 only, trusted RSA public key of at least 2048 bits, signature, configured issuer/audience, expiration and not-before, and a nonempty UUID `sub`. Match the backend's bounded clock skew of 30 seconds. Auth currently issues 15-minute access tokens with a signing-key `kid`.

Derive user identity from the validated `sub`, never a body/header supplied as a user ID. Use the actual deployed Auth issuer/audience and current/previous public keys. No JWKS/discovery endpoint is currently implemented; arrange public-key distribution and rotation explicitly. Do not share Auth's private signing key with Python.

The forwarded token uses the existing user audience and has no required `rag.ask` scope. Requiring a new audience or scope without a coordinated token-contract change will reject legitimate Chat requests.

### Service JWTs: two separate directions

1. **File → Python:** `File__Rag__ServiceToken` is sent to ingestion/deletion. Agree on its issuer, separate RAG service audience, allowed File subject, and ingestion/deletion permissions with deployment owners. Those Python-side claim names are not fixed by the backend. A user JWT must not authorize these routes.
2. **Python → File:** use a JWT recognized by File's existing internal authentication scheme. Its audience must differ from File's user-token audience. Validation requires RS256, issuer/audience/lifetime checks, a trusted RSA public key, and an explicitly allowlisted, case-sensitive service `sub`, for example `rag-service`. The service subject is a string, not a user UUID requirement.

File reads permissions from the claim named **`scope`**, as a space-separated value or repeated claims. It does not recognize `scp`. A credential permitted to do both operations can carry:

```json
{"scope":"files.extract.read files.ingestion.ack"}
```

Use narrower separate credentials if appropriate. User tokens cannot fetch internal extracted text or acknowledge indexing.

The backend currently provides no automatic service-token issuance/refresh endpoint. Agree on the credential issuer, renewal, and secret delivery before deployment. File's outbound service token is static configuration, without automatic refresh; rotate its configured secret and reload/restart the deployment before expiration. Distribute only public verification keys to verifiers. Never put real credentials in this guide, source control, logs, or API examples.

## 3. Answer and clarification streaming

### Request received by Python

```http
POST /api/rag/ask
Authorization: Bearer <user-access-jwt>
Accept: text/event-stream
Content-Type: application/json
```

```json
{
  "question":"شرایط این سند چیست؟",
  "sessionId":"33333333-3333-4333-8333-333333333333",
  "attachedFileIds":["22222222-2222-4222-8222-222222222222"]
}
```

These are the fields Chat actually sends. It does **not** send `userId`, conversation history, `requestId`, `generationId`, or a LangGraph thread ID.

Validate a nonempty UUID session, a non-whitespace question of at most **32,000 UTF-16 code units**, no NUL character, and at most **20 distinct nonempty UUID** attachment IDs. Chat already performs its checks, but Python still owns its API boundary validation and authorization.

Chat authorizes session ownership before calling Python. Before using stored Python session state, verify canonical session existence/ownership through Chat's authorized session endpoint; fail closed if it cannot be established. If history is needed, fetch bounded pages through Chat's messages endpoint, with `limit` at most 100 and the same user JWT. Use a configured trusted Chat origin. The current user message has already been persisted before this call: do not append it twice when combining fetched history with `question`.

The history response uses camelCase fields `items`, `afterSequence`, and `limit`. Each item includes `id`, `sessionId`, `role`, `content`, `sequence`, `tokenCount`, `metadataJson`, and `createdAt`. The response's `afterSequence` echoes the request; use the last returned item's `sequence` to request the next page, stop on a short page, and bound total history fetched. Frontend Chat requests also have a 64 KiB encoded transport cap, so the 32,000 UTF-16 application ceiling does not guarantee every encoded question fits its enclosing request.

### Successful response

Return `200` with `Content-Type: text/event-stream; charset=utf-8`, disable response caching/proxy buffering, and flush tokens as they are available:

```text
data: {"token":"بخشی از پاسخ"}

data: {"token":" و ادامهٔ آن"}

data: [DONE]

```

Every event ends with a blank line, including `[DONE]`. The `token` field is lowercase, case sensitive, and a JSON string. OpenAI-style `choices[].delta`, a `content` field alone, and typed clarification objects are not this protocol. Extra JSON metadata is ignored by the current Chat client.

Send exact `[DONE]` only after successful completion. Connection closure without it is a failure. The final answer must contain non-whitespace text; an empty/whitespace-only or `[DONE]`-only stream cannot be saved as an assistant message.

| Limit | Actual backend behavior |
| --- | --- |
| Question | At most 32,000 UTF-16 code units; non-whitespace; no NUL. |
| Complete assistant text | At most **32,000 UTF-16 code units**; non-whitespace; no NUL. |
| Each decoded SSE line and assembled `data` event | At most 16,384 UTF-16 code units, including JSON overhead where applicable. |
| Parser's cumulative token ceiling | 100,000 UTF-16 code units; the stricter 32,000 assistant limit still applies. |
| Total lines read | At most 100,000, including comments and blank lines. |
| Chat generation deadline | Two minutes for the generation operation, including final persistence/notifications. |

The text limits above are .NET UTF-16 lengths, **not UTF-8 byte counts or Python character counts**. For ordinary valid Python text, an equivalent count is `len(text.encode("utf-16-le")) // 2`. Budget output before hitting the limit; token count is not an exact character bound. Use strict UTF-8 and valid JSON, preserve Persian/ZWNJ, and reject malformed Unicode. Keep Python's work deadline shorter than Chat's deadline to leave room for final persistence.

### Failure and cancellation

Before sending headers, return a sanitized HTTP error: for example invalid input/auth, inaccessible attachments, unavailable dependencies, or overload. Chat maps upstream failures to its generic generation failure; it does not transparently forward Python's status/body to the frontend.

After streaming has begun, a supported failure frame is:

```text
event: error
data: {"error":"generation_failed"}

```

Chat rejects `event: error` and JSON objects containing an `error` property. Do not send `[DONE]` after an error. Invalid UTF-8/JSON, oversize events/output, deadline expiry, and truncated streams also fail generation.

Propagate HTTP disconnect/cancellation to graph/model work, release locks/resources, and define checkpoint recovery for interrupted turns. Chat keeps the user message and discards the uncommitted partial assistant result on failure/cancellation; already displayed tokens are transient. Chat does not automatically retry generation. A frontend retry uses a new frontend `requestId`, which is not forwarded to Python; do not deduplicate questions by their text.

### Clarification and session state

For a clarification, stream the **complete clarification question** as ordinary `token` text, then `[DONE]`. Chat saves it as an assistant turn. Return from HTTP; do not wait on the same connection for the user's reply. The next `question` for that authenticated owner/session resumes the existing graph clarification mechanism. Preserve the current bounded clarification behavior, including the existing four-round limit unless intentionally changed within Python.

Bind opaque graph threads/checkpoints to `(validated user sub, sessionId)`. Persist checkpoints, serialize continuations across Python replicas, isolate users/sessions, and reset completed-turn transient fields before a new question. An in-memory saver alone is insufficient for restart-safe operation. Prevent old private passages from leaking through graph state, cached results, or earlier turns when the allowed attachment set changes.

Chat serializes generation for an owner/session across its replicas, but Python must still protect its own state against duplicate/direct requests and worker races. The current API has no generation ID or acknowledgment that Chat committed an answer after `[DONE]`; it cannot guarantee end-to-end exactly-once turn processing. Document the cancellation/retry policy rather than claiming that guarantee.

## 4. Durable File notification endpoints

The File outbox sends the stored JSON unchanged, using **PascalCase** property names. Python schema aliases must accept these names; do not expect only camelCase, a broker envelope, or an uploaded binary file.

Both routes receive:

```http
Authorization: Bearer <file-to-rag-service-jwt>
Content-Type: application/json; charset=utf-8
Idempotency-Key: <MessageId-as-hyphenated-UUID>
```

### `POST /api/rag/ingest`

Example `DocumentReadyForIngestionV1`:

```json
{
  "MessageId":"44444444-4444-4444-8444-444444444444",
  "FileId":"22222222-2222-4222-8222-222222222222",
  "UserId":"11111111-1111-4111-8111-111111111111",
  "Version":3,
  "SourceType":"user_upload",
  "ContentPath":"/api/files/internal/22222222-2222-4222-8222-222222222222/extracted?userId=11111111-1111-4111-8111-111111111111&version=3",
  "ExtractedTextHash":"9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08",
  "ExtractionVersion":"file-extraction-v1",
  "OccurredAt":"2026-12-12T12:00:00Z",
  "CorrelationId":"22222222-2222-4222-8222-222222222222",
  "CausationId":null,
  "ContractVersion":1
}
```

The example hash is SHA256 of the UTF-8 bytes `test`; real events carry the hash of their actual extracted content. `Version` is the numeric **extraction generation**. `ExtractionVersion` is the string identifying the extraction algorithm; they are different fields. Preserve both.

### `POST /api/rag/delete`

Example `DocumentDeletedV1`:

```json
{
  "MessageId":"55555555-5555-4555-8555-555555555555",
  "FileId":"22222222-2222-4222-8222-222222222222",
  "UserId":"11111111-1111-4111-8111-111111111111",
  "Version":5,
  "OccurredAt":"2026-12-12T12:05:00Z",
  "CorrelationId":"22222222-2222-4222-8222-222222222222",
  "CausationId":null,
  "ContractVersion":1
}
```

Deletion `Version` is the file aggregate's deletion version. Current producer correlation IDs equal `FileId`, and its causation IDs are null. Preserve the received identities for diagnostics and callbacks.

### Acceptance, deduplication, and retries

1. Authenticate/authorize the service credential. Validate contract version 1, required identities, positive version, event fields, and agreement between `Idempotency-Key` and `MessageId`. Reject malformed/unsupported requests explicitly.
2. Commit an inbox entry and durable job atomically, with a unique `MessageId`. Persist the operation and immutable payload identity. Do not rely on an in-memory task or acknowledge before the durable commit.
3. Return **exactly `202 Accepted`** promptly. An empty response body is recommended. Return `202` again for an identical duplicate, without creating another job. Conflicting reuse of an identity must fail, for example with `409`, and raise an operational alert.
4. A supervised worker performs expensive work and persists its progress. Retry transient failures with bounded backoff; quarantine permanent/repeated failures with operator replay/reconciliation using the original identities.

File limits notification JSON to **16,384 UTF-8 bytes**, and the completed response body to **8,192 bytes**. These are byte limits, unlike Chat's UTF-16 text limits. File's HTTP timeout defaults to 10 seconds and is configurable from 1–30 seconds. Do not wait for indexing/model work before responding.

`200`, `204`, redirects, timeouts, oversized responses, and errors all fail File delivery. It retries the same ID/payload with bounded backoff and quarantines after ten failed attempts. There is no special `Retry-After` scheduling for `429`.

**After `202`, File marks delivery dispatched. Python owns all subsequent job retries, recovery, and callback delivery.** File will not redeliver an accepted notification just because indexing later fails. A durable queue without a working recovery/quarantine/reconciliation path is incomplete.

HTTP mode replaces only ready/delete delivery. Other File events still use RabbitMQ. Switching transport does not replay already-dispatched events: coordinate pending work, bootstrap/reconciliation, and remote deduplication before enabling or switching it.

## 5. Ingestion worker and private retrieval

For an accepted ready notification:

1. Resolve `ContentPath` against a configured trusted File service origin. Validate or construct its exact canonical path/query using the event's `FileId`, `UserId`, and numeric `Version`. Reject absolute/arbitrary URLs, host overrides, redirects, and mismatched references.
2. Fetch it using a File internal service JWT with `files.extract.read`:

   ```http
   GET /api/files/internal/22222222-2222-4222-8222-222222222222/extracted?userId=11111111-1111-4111-8111-111111111111&version=3
   Authorization: Bearer <rag-to-file-service-jwt>
   ```

3. A successful response is raw `text/plain; charset=utf-8`, not JSON/base64/PDF. Compute SHA256 over the **exact response content bytes before normalization** and compare with `ExtractedTextHash`. Never index a mismatch. Bound reads, runtime, and memory; File's extraction character cap defaults to 4,000,000 characters, not bytes.
4. Reuse Python's normalization, tokenizer-aware chunking, embedding, hierarchical and graph pipelines. File has already scanned/extracted this content; no original-file parser or File storage credentials are required here. Preserve original text/citation provenance even if indexed text is normalized.
5. Store owner, file ID, extraction generation/hash, chunk identity, source/citation provenance, and normalization/chunking/embedding model versions. Make partial index generations invisible. Check deletion/version fences again before publishing a complete, queryable generation.
6. Only after every required retrieval path is durably ready, create the stable indexing acknowledgment in a durable outgoing queue and deliver it as specified in section 6.

Extraction response handling:

| Response | Meaning / required handling |
| --- | --- |
| `200` | Verify bytes/hash, then index. |
| `400` | Invalid reference/request; inspect the contract rather than retrying an altered owner/version. |
| `401` / `403` | Credential/issuer/audience/subject or scope problem; repair credentials/configuration, never downgrade authentication. |
| `404` | Missing, foreign-owned, or deleted reference; do not index cached/unrelated content. |
| `409` | Not extracted or wrong generation; reconcile against canonical state; never substitute another generation silently. |
| Network / `5xx` | Retry durably within the job policy. |

Classify stale/deleted references separately from transient dependency failures. Preserve the event extraction generation even after acknowledgment: the file's aggregate metadata version advances when it becomes Ready, while its extraction generation stays stable.

### Required authorization for private attachments

Validate each requested file with `GET /api/files/{fileId}` using the same user JWT; missing/foreign/deleted files are not accessible. Require canonical `ready` status and the corresponding complete local index generation. If authorization/status cannot be verified or indexing is incomplete, fail closed; do not fall back to a global index.

Apply `(owner sub, explicitly authorized attachedFileIds)` **before** vector/lexical retrieval, ranking, parent merging, graph traversal, prompt construction, and citations. The same scope belongs in cache keys and checkpoint reuse. Filtering only final results is insufficient because private information could already have influenced ranking, traversal, or generation.

An empty attachment list does not grant access to all uploads. Approved public CRA corpus material needs an explicit separate access classification; a missing owner must not make an upload public. Until private isolation exists in both current Python retrievers, reject nonempty attachment lists and keep File HTTP ingestion disabled.

## 6. Indexing acknowledgment to File

After durable successful indexing, call:

```http
POST /api/files/internal/22222222-2222-4222-8222-222222222222/ingested
Authorization: Bearer <rag-to-file-service-jwt-with-files.ingestion.ack>
Content-Type: application/json
```

```json
{
  "messageId":"66666666-6666-4666-8666-666666666666",
  "fileId":"22222222-2222-4222-8222-222222222222",
  "userId":"11111111-1111-4111-8111-111111111111",
  "version":3,
  "extractedTextHash":"9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08",
  "chunkCount":12,
  "correlationId":"22222222-2222-4222-8222-222222222222",
  "causationId":"44444444-4444-4444-8444-444444444444",
  "contractVersion":1
}
```

This HTTP body uses normal camelCase API binding. It has **no required `occurredAt`**. Use a new acknowledgment UUID, distinct from the ready notification ID. Persist it and its immutable payload before sending; retry an uncertain callback with exactly that acknowledgment ID, including after worker restarts. Echo the original correlation ID and reference the ready `MessageId` as causation.

Validation requires nonempty UUIDs for message/file/user/correlation IDs; causation may be null but must be a nonempty UUID when supplied. Numeric version must satisfy `0 < version < 9223372036854775807`; `contractVersion` is 1; hash is 64 hexadecimal characters; `chunkCount` is **1–1,000,000 inclusive**. Route and body file IDs must match. Use the original extraction version/hash, not a later aggregate metadata version. An empty/unindexable document must follow a failure policy, not a fake `chunkCount: 0` success.

| Response | Meaning / required handling |
| --- | --- |
| `204` | Durable inbox processing completed. Stop retrying this acknowledgment. |
| `400` | Invalid payload or route/body mismatch; quarantine/repair deliberately, keeping identity semantics. |
| `401` / `403` | Repair service credential/subject/audience/scope configuration. |
| Network / `5xx` | Retry durably with the same acknowledgment ID/payload. |

Only a matching owner, extraction generation, hash, and `Extracted` file state transitions to `Ready`. Duplicate, stale, wrong-hash, foreign-owner, missing, deleted, and already-Ready acknowledgments return **`204` without changing state**. Therefore `204` is not proof that the file is now Ready. Reconcile canonical status when confirmation is needed; do not continually generate new acknowledgment IDs for stale work. A successful matching acknowledgment advances File's progress from Extracted (80%) to Ready (100%).

An optional existing broker alternative is `DocumentIngestedV1` on `rag.document.ingested`, using its versioned messaging contract, including `OccurredAt`. It shares File's inbox deduplication with HTTP, so the same acknowledgment identity must be retained across retries/transports. The HTTP route is sufficient for this integration; do not assume raw HTTP JSON is a complete MassTransit wire envelope.

There is currently **no indexing-failure callback and no deletion-completion callback**. If indexing permanently fails after `202`, File can remain Extracted until recovery. Python must expose operational visibility and recovery for that state; do not invent a backend endpoint or report failed work as success.

## 7. Deletion, ordering, and stale work

At durable acceptance of a deletion, record a monotonic tombstone/deny marker keyed by owner and file ID together with its version and job. Idempotently remove that file's vector chunks, graph nodes/edges, hierarchical parents, cached passages/answers, and affected checkpoint content. Preserve other owners' data and shared public data.

Late ready notifications, duplicate deletes, or workers already indexing an older generation must not resurrect a deleted file. Check tombstones/version fences before making any index generation visible and before acknowledging success. An obsolete notification may be durably recorded as ignored and accepted with `202`; it must not create searchable content.

Deletion delivery and physical cleanup are asynchronous. Canonical File ownership/status checks on each ask prevent using a deleted attachment while its notification is still pending. Recheck authorization before exposing results as appropriate, and define cancellation behavior for deletion during an active generation; tokens already emitted cannot be withdrawn. Never claim that receipt of a delete notification alone proves instant cleanup everywhere.

Do not expire tombstones under an arbitrary short TTL or reuse a file UUID for a new upload. Retention and full account/session cleanup policy need explicit agreement. Chat session deletion currently has no RAG cleanup notification: verify session existence before reusing checkpoints, and coordinate automatic durable state cleanup separately.

## 8. Configuration and deployment sequence

### Existing backend settings

| Setting | Required value / behavior |
| --- | --- |
| `Chat__Rag__BaseUrl` | Actual Python origin, e.g. `https://rag.internal.example/`. |
| `File__Rag__Enabled` | Keep `false` until durable jobs, deletion, callbacks, authentication, and private isolation pass acceptance. |
| `File__Rag__BaseUrl` | Actual Python origin. |
| `File__Rag__ServiceToken` | Secret File-to-Python service JWT, without the `Bearer ` prefix. |
| `File__Rag__TimeoutSeconds` | Integer 1–30; default 10. |
| `File__IngestionJwt__Issuer` | Trusted issuer for Python-to-File internal service JWTs. |
| `File__IngestionJwt__Audience` | Dedicated internal audience, different from `File__Jwt__Audience`. |
| `File__IngestionJwt__KeyId` | Current trusted verification key ID. |
| `File__IngestionJwt__PublicKeyPem` | Current public verification key; not a private signing key. |
| `File__IngestionJwt__PreviousPublicKeys__<kid>` | Previous public keys during rotation, when needed. |
| `File__IngestionJwt__AllowedSubjects__0` | Allowed service subject; add indexed entries for additional approved subjects. |

Both RAG base URLs must be an origin/root URL ending at `/`: no `/api` prefix, embedded credentials, query, or fragment. HTTPS is required except HTTP to loopback for local testing, such as `http://127.0.0.1:9000/`. A remote container URL such as `http://rag:9000/` is not accepted by current validation; supply internal HTTPS. The sample `https://localhost:7204/` in Chat configuration is not a deployed Python API; replace it with the actual origin.

### Python deployment inputs to agree

Provide trusted File/Chat origins, user JWT verification settings/public keys, File-to-Python JWT verification policy, Python-to-File credential issuance/renewal, durable inbox/job/checkpoint/index stores, model configuration, timeouts, concurrency limits, and observability. These describe required configuration categories, not environment-variable names already implemented in Python.

Keep model/database/broker endpoints private. Bound queues and concurrency; reject overload before streaming rather than waiting indefinitely. Configure reverse proxies to flush SSE without buffering/caching and to allow the intended generation window while Python remains within Chat's two-minute operation deadline. Provide separate liveness and readiness checks in Python and metrics for queue age/depth, retries/quarantine, index readiness, acknowledgment failures, stream failures/cancellation, and latency. Do not log JWTs, full prompts, extracted text, or private responses by default.

### Recommended rollout

1. Implement the API adapter around the existing Python engine, authentication, and strict SSE behavior. Verify public-corpus asks and clarification with attachments rejected until isolation is complete.
2. Implement durable inbox/jobs, per-file indexing in both stores, tombstones, callback outbox, owner/file filtering, and durable scoped graph checkpoints.
3. Configure keys/credentials and trusted origins. Validate exact routes, status codes, response limits, TLS, restart recovery, and service-token rotation.
4. Run the live tests below with disposable users/files and approved model resources. Reconcile any already-dispatched notifications before a transport transition.
5. Point Chat at Python; enable File HTTP delivery only after the private-file and durable-processing gates pass. Monitor accepted jobs through indexing and callback completion, not just `202` counts.

No GPU deployment is assumed by this handoff. Model hosting/resources must be supplied separately for live generation tests.

## 9. Acceptance tests before enabling private-file integration

Backend contract tests already exist, but controlled HTTP endpoints do not prove the Python implementation works. The RAG developer should provide automated API/worker tests and evidence from a live end-to-end run.

- **Authentication:** valid user/service credentials; forged signature, expired/not-yet-valid token, wrong issuer/audience, unknown key, wrong service subject, and missing/wrong scope denied. User JWTs cannot invoke ingest/delete or File internal routes. Validate key/token rotation.
- **SSE:** exact request fields and lowercase token frames; incremental arrival through the proxy; Persian/ZWNJ/emoji and network splits inside UTF-8 sequences; `[DONE]`; malformed JSON/UTF-8; error frames; premature close; oversize lines/events/assistant output; whitespace-only output. Check UTF-16 limits, not just Python `len()`.
- **Chat lifecycle:** user persists before generation; completed assistant persists once in the normal flow; failed/cancelled partial assistant is discarded; cancellation/deadline stops model work. Test disconnect near `[DONE]` and document the current commit-acknowledgment limitation.
- **Clarification/state:** multiple rounds resume the correct owner/session; ordinary later questions reset transient state; concurrent workers serialize continuations; restarts retain pending clarification; different users/sessions never share state. Deleted sessions are not resumed.
- **Private isolation:** two users upload different documents and try each other's file IDs. Test both retrievers, graph traversal, merged parents, caches, citations, prior-turn state, empty attachment lists, and attachment changes. Foreign, deleted, not-Ready, unavailable, and locally unindexed files fail closed.
- **Ingestion:** PascalCase notification accepted; exact duplicate creates one job; conflicting identity rejected; crash before/after `202` recovers correctly. Verify raw-byte hash, canonical origin/path, owner/version matching, partial index invisibility, both-store readiness, and stable callback identity.
- **Acknowledgment:** lost response/restart retry; matching Extracted → Ready; duplicate, wrong owner/hash/generation, deleted and already-Ready no-op; route mismatch/zero chunks rejected. Confirm `204` no-op is not interpreted as proof of Ready.
- **Deletion:** delete before ingest, during indexing, after Ready, and before delayed ready delivery. Duplicate/reordered events and restarted workers cannot resurrect content; remove private graph/cache/checkpoint material. Test canonical status denial while physical cleanup is pending.
- **Operations:** accepted job later fails; worker retries/quarantines and operators can replay/reconcile. Exercise callback credential expiry, dependency downtime, overload, token renewal, proxy flush, queue backlog, and transport transition without assuming automatic replay.
- **Quality:** representative Persian fixtures with expected evidence/citations, normalization variants, mixed-language questions, insufficient-evidence behavior, and retrieval relevance. A successful HTTP stream alone does not prove answer quality.

Minimum live flow: upload → scan/extract → ready notification → `202` → canonical fetch/hash verification → durable scoped indexes → acknowledgment → File Ready → attached-file answer/clarification → delete → access denied and index cleanup. Repeat with a second user and process restarts.

## 10. Known limits and optional coordinated backend changes

The current contracts are sufficient for interoperable token streaming and durable file integration. These enhancements require a separately agreed contract/backend change; they are not available merely by adding Python fields:

| Desired capability | Current limitation |
| --- | --- |
| Strong end-to-end generation idempotency/replay | Chat does not forward a stable generation/request ID, and Python receives no acknowledgment of Chat's final commit. |
| Typed clarification state, structured citations/token usage | Chat consumes token text; extra SSE metadata is ignored. Render source references in answer text today if needed, using valid provenance. |
| Automatic cleanup on Chat session deletion | No RAG cleanup event/callback currently exists. Canonical session verification prevents reuse but is not automatic physical cleanup. |
| User-visible indexing failure / confirmed deletion completion | File currently accepts only successful indexing acknowledgment; there are no external failure/deletion-completion callbacks. |
| Automatic renewal of File's outbound RAG token | Current setting is static; a dynamic credential provider/token exchange would require backend work. |

Do not silently add an incompatible required field, scope, response envelope, or callback. Coordinate any extension with the backend developer and retain compatibility until both sides are deployed.

## 11. Backend source references

Paths below are relative to this backend repository. Use these as the authority when reviewing the contract; earlier plan/runbook summaries may abbreviate limits.

- Architecture and scope: [Architecture](docs/Architecture.md), [Phase 4 plan](docs/plan.md), [ADR 0004](docs/adr/0004-external-python-rag-integration.md), [existing RAG runbook](src/CRA.RagService/README.md).
- Ask/SSE implementation: [RagHttpClient.cs](src/CRA.ChatService/Infrastructure/Rag/RagHttpClient.cs), [SendMessageCommandHandler.cs](src/CRA.ChatService/Application/Commands/SendMessageCommandHandler.cs), [ChatValidators.cs](src/CRA.ChatService/Application/Validators/ChatValidators.cs), [Message.cs](src/CRA.ChatService/Domain/Entities/Message.cs).
- Notification contracts and delivery: [FileIntegrationEvents.cs](src/CRA.Shared.Messaging/Contracts/Files/FileIntegrationEvents.cs), [ExternalRagDelivery.cs](src/CRA.FileService/Infrastructure/Rag/ExternalRagDelivery.cs), [FileOutboxDispatcher.cs](src/CRA.FileService/Infrastructure/Messaging/FileOutboxDispatcher.cs), [FileRepository.cs](src/CRA.FileService/Infrastructure/Persistence/FileRepository.cs).
- File internal API/authentication: [ExtractedContentController.cs](src/CRA.FileService/Api/Controllers/ExtractedContentController.cs), [IngestionAcknowledgmentsController.cs](src/CRA.FileService/Api/Controllers/IngestionAcknowledgmentsController.cs), [FileContracts.cs](src/CRA.FileService/Application/Contracts/FileContracts.cs), [FileValidators.cs](src/CRA.FileService/Application/Validators/FileValidators.cs), [FileAuthentication.cs](src/CRA.FileService/Api/Authentication/FileAuthentication.cs).
- Contract test examples: [RagHttpClientTests.cs](src/CRA.ChatService/Tests/Contracts/RagHttpClientTests.cs), [ExternalRagDeliveryTests.cs](src/CRA.FileService/Tests/Contracts/ExternalRagDeliveryTests.cs), [IngestionAcknowledgmentTests.cs](src/CRA.FileService/Tests/Api/IngestionAcknowledgmentTests.cs), [FileIngestionAcknowledgmentTests.cs](src/CRA.FileService/Tests/Unit/FileIngestionAcknowledgmentTests.cs).

### Expected RAG developer deliverables

Provide the three Python routes, authenticated File fetch/callback integration, durable scoped jobs/checkpoints/indexes, recovery tools/metrics, deployment configuration examples containing placeholders only, and passing contract/isolation/restart tests. Include a live acceptance report identifying model resources used and any remaining limitations. Backend application code and the Python repository were not changed when this guide was authored.
