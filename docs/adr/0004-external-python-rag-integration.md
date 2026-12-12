# ADR 0004: External Python RAG ownership and backend integration

- Status: Accepted for backend integration; external API implementation pending
- Date: 2026-12-12

## Context

The implementation plan assumed a new .NET RAG service with pgvector, BGE-M3 and Qwen. The user clarified that the RAG engine already lives in `/home/mos/Desktop/rag/`, and explicitly limited this task to backend changes. That Python project uses LlamaIndex hierarchical retrieval/property graph and LangGraph clarification/generation. It currently exposes a CLI/library, with global indexes, in-memory checkpoints and no HTTP authentication, private upload isolation or incremental File integration.

## Decisions

1. The existing Python project owns retrieval, chunking, embeddings, graph indexes, model selection and generation. Do not introduce a duplicate .NET RAG engine or change the Python repository. Existing CRA.RagService projects remain unused scaffolding. The older Phase 4 provider/store examples are superseded for this integration; no model migration or GPU deployment is authorized by this revised scope.
2. Chat calls the external origin using its existing authenticated `/api/rag/ask` SSE contract. It forwards the validated user JWT, session ID and attachment IDs; user identity never comes from JSON. Strict UTF-8, bounded parsing, cancellation and mandatory completion prevent corrupt or partial assistant messages from being committed. The external API must independently authenticate and scope retrieval before ranking, including graph traversal and parent merging. Until its private isolation exists, it must reject private attachments.
3. Preserve the Python clarification flow by returning the full clarification question as ordinary token text followed by successful completion; the next user turn may resume the graph for the same authenticated owner/session. The external API owns secure thread binding, serialization, durable checkpoints and bounded state. This is the required interoperability contract, not a claim that the current CLI already implements it.
4. Keep existing File V1 events and durable SQL outbox. An optional, disabled-by-default HTTP adapter delivers only ingestion/deletion notifications, with the exact stored event JSON and stable MessageId as Idempotency-Key. Other File notifications retain RabbitMQ. Exactly 202 means remote durable acceptance, not indexing completion. Reject redirects and other success codes, apply bounded response/deadline limits, and reuse existing lease/backoff/quarantine handling. Operators must coordinate transport switches because previously dispatched records are not replayed automatically.
5. Add an authenticated indexing acknowledgment callback to File, using a distinct service audience/allowed subjects and `files.ingestion.ack` scope. `files.extract.read` alone cannot acknowledge indexing. HTTP and broker delivery map to the same application acknowledgment contract and atomic inbox/effect transaction. Only a matching owner/extraction generation/hash advances Extracted to Ready; duplicates and stale/foreign/deleted acknowledgments have no effect. Preserve ADR 0003 deletion and quarantine semantics.
6. The external API must durably deduplicate notifications, fetch canonical File extraction references using its own scoped credential, verify content hashes, index both retrieval stores within explicit ownership scopes, and persist deletion tombstones. These requirements remain external work. File HTTP mode must stay disabled until that service implements them.

## Consequences and verification

Backend-only implementation can establish the transport/authorization contracts and test them against controlled HTTP endpoints and real disposable PostgreSQL/MongoDB. It cannot establish working Python HTTP endpoints, built indexes, owner-scoped retrieval, durable remote ingestion or live model quality. Those gates remain pending in the plan. No database schema migration or package upgrade is needed for the backend adapter and callback.

Configuration, message bodies, callback semantics and operational prerequisites are documented in the [external RAG runbook](../../src/CRA.RagService/README.md). No retention or organization tenancy decision is introduced.
