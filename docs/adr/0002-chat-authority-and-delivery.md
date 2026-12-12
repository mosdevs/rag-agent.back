# ADR 0002: Chat authority, ordering and durable delivery

- Status: Accepted for Phase 2 implementation
- Date: 2026-12-12

## Context

The architecture names MongoDB as the conversation source of truth while its illustrative send flow writes EF first. A standalone MongoDB deployment cannot atomically persist messages, aggregate counters and an outbox. Clients reconnect, messages/events can be redelivered, and session deletion can race with generation or projection processing.

## Decisions

1. Chat owns MongoDB sessions, messages, generation identities/leases and outbox records. PostgreSQL's isolated `chat` schema contains rebuildable session/message projections and an inbox. REST/history queries use authoritative MongoDB for immediate ownership/deletion checks. This supersedes the illustrative EF-first send flow. Public UUIDs use BSON standard UUID; no implicit UUID/ObjectId conversion.
2. Authoritative writes commit in MongoDB majority transactions, requiring a replica set or sharded cluster. Every mutation writes a stable, content-free versioned outbox notification in the same transaction. No distributed transaction spans MongoDB, PostgreSQL and RabbitMQ. Compose's standalone Mongo example needs explicit replica-set setup before Chat can start.
3. Session versions advance monotonically for content mutations. Message sequence allocation, message insertion and aggregate counters commit atomically. Stable sequence cursors order message reads. All repository operations apply the validated user's identity. Search is a bounded literal substring operation scoped by owner; it does not claim Persian linguistic ranking.
4. Caller-supplied request UUIDs are durable deduplication identities. Reusing a submitted request returns conflict, requiring history reconciliation after reconnect. Mongo generation leases enforce one active response per session and user across replicas. Two-minute generation deadlines expire before three-minute crash-recovery leases. Cancellation uses bounded independent cleanup; a crashed worker recovers by lease expiration.
5. User messages commit before RAG or streaming. Assistant messages commit only after a complete, bounded upstream stream. Disconnect, timeout, malformed/truncated stream and upstream failure leave no partial assistant record. The validated caller bearer is forwarded to a fixed HTTPS RAG origin with redirects disabled. RAG must independently authorize JWT and attachment IDs. No private signing key is shared with Chat.
6. Chat JWT validation requires RS256, matching issuer/audience, signature, expiry and nonempty UUID subject. Query credentials are accepted only at the exact WebSocket/SSE hub transport path; REST/negotiation use Authorization headers. Connections close at token expiry. Every group join, mutation and typing operation checks canonical ownership. Browser origins are explicitly allowed. Hub request URL logs and automatic hub URL spans are excluded to prevent credential disclosure.
7. Notifications use `ChatChangedV1` with stable message ID, session/owner/resource identity, version, kind, occurrence time and correlation/causation. No titles or chat text go onto RabbitMQ. Topic exchange `cra.events` routes `chat.session.created`, `chat.session.renamed`, `chat.session.deleted`, `chat.message.sent`. A worker projects locally then publishes; the queue `cra-chat-projections-v1` also consumes `chat.#` for idempotent replay.
8. PostgreSQL inbox plus effects commit atomically under a per-session transaction advisory lock. Projection processing consults current canonical state and versions, so duplicate or reordered notifications converge. Outbox backoff is bounded; ten failed attempts quarantine the durable record for operator repair. Rebuild streams canonical state without truncation or public administrative endpoints.
9. Deletion atomically tombstones the session, removes messages and cancels generation state. Every late append checks ownership, deletion and active lease. Projection processing honors tombstones and removes projected messages; old notifications cannot resurrect content. No TTL or retention duration is introduced. Organization tenancy remains open; per-user isolation is mandatory.
10. SignalR uses one API instance until the planned Redis backplane is implemented and verified. Database/outbox concurrency works across replicas; cross-instance connection delivery is a later deployment prerequisite. Token counts remain zero when the upstream supplies no authoritative tokenizer usage.

## Consequences and verification

MongoDB backups are authoritative; PostgreSQL can be rebuilt. Keep durable deduplication/tombstones/inbox/outbox state until an explicit operational purge policy is agreed. Operators apply EF migrations explicitly before serving traffic, monitor quarantine/pending notifications, preserve event IDs during repair, and redact query strings in proxy logs.

Unit tests cover invariants, ownership, validation, partial failure and cancellation. Real Mongo replica-set/PostgreSQL tests cover atomic effects, ordering, races, deduplication, projection redelivery and deletion. API and functional SignalR tests use actual JWT middleware and a mocked RAG provider; HTTP streaming contract tests cover Persian tokens, credential propagation, truncation and bounds. Live RabbitMQ and a deployed Phase 4 RAG provider remain operational checks.
