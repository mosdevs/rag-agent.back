# RAG boundary: existing external Python service

**Current integration:** the backend uses the frozen Python graph through its [backend-owned subprocess bridge](Bridge/README.md). Shared corpus only; private attachments are rejected. [Audit resolution](../operations/RAG-ALIGNMENT.md) supersedes the future HTTP service assumption below. The remaining HTTP sections describe the explicit optional Http transport, not requirements imposed on the unchanged RAG project.

Retrieval and generation belong to the separate `/home/mos/Desktop/rag/` repository. This backend does not implement another RAG engine. The existing `CRA.RagService` projects remain unused scaffolding; do not deploy them as the external service. The Python project's models, hierarchical retrieval, property graph and clarification workflow remain its responsibility.

The Python repository currently provides a CLI/library, not HTTP endpoints. The contracts below describe what its eventual API must implement. This backend change neither edits that repository nor establishes live end-to-end operation. Do not enable File HTTP delivery until the external service supports durable ingestion, deletion and private attachment isolation.

Phase 6 adds an [offline CRA dataset preparation tool](Tools/DatasetPreparation/README.md) under this boundary. It produces validated, unchunked documents and resumable batch manifests for a future Python adapter. The real CRA export, corpus access approval, external import and retrieval evaluation remain pending; preparation does not make documents indexed or searchable.

## Answer streaming

Set `Chat__Rag__BaseUrl` to the external API's origin, for example `https://rag.internal.example/`. HTTPS is required except loopback HTTP for local tests. Embedded credentials, paths, queries and fragments are rejected. Chat disables redirects and forwards the validated caller's access JWT:

```http
POST /api/rag/ask
Authorization: Bearer <user-access-jwt>
Accept: text/event-stream
Content-Type: application/json

{"question":"پرسش کاربر","sessionId":"<uuid>","attachedFileIds":[]}
```

The external API must validate RS256 signature, issuer, audience, expiry and UUID subject, and derive ownership from that subject. Chat already authorizes session membership. A body `userId` is never sent. The external API must authorize all attachment IDs and apply that scope before retrieval, including graph paths and auto-merged parents. The current Python global indexes lack private ownership filtering; until that exists, reject nonempty attachment lists rather than search a shared index.

Successful responses use UTF-8 `text/event-stream`:

```text
data: {"token":"بخشی از پاسخ"}

data: {"token":" و ادامه"}

data: [DONE]

```

Each frame ends with a blank line. Empty tokens and extra JSON metadata are allowed; Chat currently persists text only, so structured citations/usage need a later explicit contract. Keep frames and lines within 16,384 UTF-16 units and total output within 32,000 units, matching persisted messages. Chat requires `[DONE]` and rejects malformed UTF-8/JSON, error events, oversize output and truncated streams. A failure may send `event: error` with a sanitized error payload and must not send successful completion. Connection loss, cancellation or the two-minute generation deadline leaves the user message saved and discards partial assistant output. Chat does not automatically retry generation.

For the existing Python clarification workflow, expose the complete clarification question as normal token text followed by `[DONE]`. Chat will save and display it as the assistant turn. The next question in the same authenticated owner/session can then resume the pending Python clarification. The external service must bind an opaque graph thread to that owner/session, serialize continuation and isolate it from other users. Typed clarification frames alone are unsupported by Chat's token-only protocol. Durable checkpoints, cancellation, bounded turn state and restart behavior remain external implementation work.

## Durable File notifications

By default, File continues publishing its versioned notifications through `cra.events`. To select HTTP for ingestion and deletion, configure:

| Setting | Value |
| --- | --- |
| `File__Rag__Enabled` | `true` only after the external API implements this contract |
| `File__Rag__BaseUrl` | External HTTPS origin, or loopback HTTP for local tests |
| `File__Rag__ServiceToken` | Secret service JWT with the external API's separate audience and ingestion/deletion privilege |
| `File__Rag__TimeoutSeconds` | 1–30 seconds, default 10 |

The File SQL outbox sends `DocumentReadyForIngestionV1` JSON to `POST /api/rag/ingest` and `DocumentDeletedV1` JSON to `POST /api/rag/delete`. Fields and casing match the existing persisted event contract. It adds `Authorization: Bearer <service-jwt>` and `Idempotency-Key: <MessageId>`. Redirects are disabled. Other File events still use RabbitMQ. Each notification uses one selected transport; changing transports does not replay already-dispatched rows, so drain pending work and retain remote deduplication during a transition.

The remote API must return exactly **202 Accepted only after durable acceptance**, deduplicate by `MessageId`, and bound its response to 8 KiB. A 200, 204, redirect, error, timeout or oversized response leaves durable work available for retry. File preserves the same message identity and JSON across retries, applies bounded backoff and quarantines after ten failed attempts. Repair and replay exact outbox rows without assigning new IDs. The remote endpoint must accept quickly and perform expensive indexing asynchronously.

The ready event contains `FileId`, `UserId`, extraction `Version`, `SourceType`, canonical relative `ContentPath`, SHA256 `ExtractedTextHash`, `ExtractionVersion`, timestamps, correlation/causation and `ContractVersion:1`. It excludes content, names and storage credentials. The external service must fetch the File reference with its own short-lived service credential (`files.extract.read`), check canonical owner/version/deletion, and verify the UTF-8 text hash. Never fetch an arbitrary URL supplied in an event. It must own chunking and both indexes, keep private data scoped throughout retrieval, and persist generation tombstones so delayed ready events cannot recreate deleted documents. An HTTP acceptance response does not prove indexing completed.

## Indexing acknowledgment

After durable indexing succeeds, the external service may publish `DocumentIngestedV1` on `rag.document.ingested`, or use the callback:

```http
POST /api/files/internal/<FileId>/ingested
Authorization: Bearer <file-service-audience-jwt>
Content-Type: application/json

{
  "messageId":"<stable-acknowledgment-uuid>",
  "fileId":"<file-uuid>",
  "userId":"<original-owner-uuid>",
  "version":3,
  "extractedTextHash":"<64-hex-sha256>",
  "chunkCount":12,
  "correlationId":"<original-correlation-uuid>",
  "causationId":"<ready-message-uuid>",
  "contractVersion":1
}
```

Configure File's existing `File__IngestionJwt__*` public keys, issuer, separate audience and allowed service subjects. The callback requires `files.ingestion.ack`; extraction requires `files.extract.read`. Grant both scopes only when needed. User access JWTs cannot authorize either internal endpoint. File's key configuration contains public keys, never the external service's signing secret. Short-lived service credentials must be rotated by the deployment's credential issuer.

The callback returns 204 after the durable inbox/effect transaction. Malformed input or a route/body FileId mismatch returns 400. Duplicate, foreign-owner, stale-generation/hash, missing or deleted references are acknowledged without changing state, matching broker behavior. Only a matching extracted file transitions to Ready. Reusing an acknowledgment ID over HTTP and RabbitMQ applies it once. Retry an uncertain callback using the same acknowledgment ID.

## Verification and remaining external work

Backend tests exercise real HTTP streaming against a controlled external endpoint, JWT forwarding, cancellation and failure handling, delivery response bounds, retry identities, callback authentication and real PostgreSQL inbox/state transitions. They do not run the Python models, build its indexes or prove its ownership guarantees.

External work still required: authenticated API and deployment, dependency lock/environment, built indexes, owner-scoped upload ingestion/deletion, durable graph continuation and notification processing, source citations, search quality evaluation and live end-to-end validation. The old pgvector/BGE-M3/Qwen roadmap is superseded by this external boundary; no model/provider migration or GPU deployment is performed in this backend task.
