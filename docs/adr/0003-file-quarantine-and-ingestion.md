# ADR 0003: File quarantine, extraction ownership and durable ingestion handoff

- Status: Accepted for Phase 3 implementation
- Date: 2026-12-12

## Context

Architecture and plan assign chunking to both File and RAG; their examples place large extracted text on the broker and mark extraction as ready. PostgreSQL metadata, GridFS and RabbitMQ cannot commit as a single transaction. Upload/processing/deletion can race, and synchronous document parsers cannot reliably honor cooperative cancellation.

## Decisions

1. Preserve File's Api/Application/Domain/Infrastructure/Tests boundaries. PostgreSQL's isolated `files` schema is authoritative for metadata, processing leases/work, deletion tombstones, durable inbox and outbox. GridFS owns immutable original/extracted blobs. MongoDB `uploaded_files` is a version-checked rebuildable progress mirror, never authorization authority.
2. File exclusively validates uploads, quarantines, scans and extracts. RAG exclusively owns tokenizer-based recursive chunking, Persian normalization, embedding/indexing and chunk deletion. This supersedes Phase3's illustrative character splitter; implementing tokenization without the chosen model tokenizer would misrepresent token budgets and duplicate Phase4. Preserve original extraction Unicode for citations.
3. States distinguish Uploading, Processing, Extracted, Ready, Failed and Deleted. Only matching version/hash/owner ingestion acknowledgment supplies chunk count and advances Ready. Extraction success is not searchable/indexed readiness.
4. Reserve deterministic generated original/text storage IDs together with canonical work before external writes. File upload is streamed/disk-bounded to50MiB. Successful GridFS write precedes durable Processing/outbox commit; stale reservations and failed/deleted work reconcile partial/orphaned blobs. No distributed transaction is claimed.
5. Processing claims a fenced five-minute lease while I/O/scan/parser work has shorter bounded deadlines. Scanner unavailable/timeouts retain quarantine and retry; infected content never reaches extraction or downloads. Parser child processes enforce deadlines, bounded output, managed heap limits and monitored working set; OS/container quotas provide hard memory/CPU/temp-disk enforcement. DOCX external resolution, macros, expansion and XML counts are bounded. Service credentials are absent in parser subprocesses.
6. SQL mutation/outbox commits atomically; dispatch uses durable IDs, leases, bounded batches/backoff and quarantine after ten failures. Topic exchange `cra.events` carries versioned notifications and content-free authenticated relative extraction references, with owner, generation/hash and provenance. Durable SQL processing does not depend on broker availability.
7. RAG fetches text through a separate RS256 service audience, explicit allowed subjects and `files.extract.read` scope. File verifies canonical owner, immutable extraction generation and deletion on each fetch. User JWTs do not authorize this operation. Public REST always derives ownership from validated UUID subject claims; foreign resources return404.
8. Canonical deletion immediately tombstones and queues a versioned deletion notification. Physical cleanup waits beyond bounded in-flight writes, removes both GridFS IDs/partial chunks idempotently, and retains durable retry/quarantine state. RAG Phase4 must persist tombstones and idempotently delete chunks, rejecting stale ready messages and late acknowledgments. File never accesses RAG persistence. Existing in-flight download streams may complete.
9. Consumer inbox/effects commit together; acknowledgment duplicates/reordered or foreign versions cannot resurrect or modify deleted/other-owner files. Mongo progress updates only advance versions. No automatic production migrations, retention duration, or organization tenancy decision is introduced.

## Scanner transport compatibility

Inspection and protocol tests of the scaffold's pinned ClamAV.Net 0.1.166 found uncancellable connection and synchronous session-disposal paths ([connection source](https://github.com/petertsu/ClamAV.Net/blob/15a6bcdf2d891b6b0b8d87de2da36368a310ddc4/src/ClamAV.Net/Socket/TcpSocketClient.cs), [client disposal source](https://github.com/petertsu/ClamAV.Net/blob/15a6bcdf2d891b6b0b8d87de2da36368a310ddc4/src/ClamAV.Net/Client/ClamAvClient.cs)). File therefore implements clamd's INSTREAM protocol with bounded asynchronous socket I/O, cancellation, capped responses and fail-closed response handling. This replaces the plan's illustrative client-library integration; the unused File package reference is removed without upgrading shared dependency versions. TCP and Unix socket endpoints remain configurable. Controlled protocol fixtures verify behavior; they do not replace live clamd signature/database smoke checks.

## Consequences and verification

Until RAG implements the Phase4 contracts, successful extraction remains Extracted and downstream vector deletion is pending consumption. Durable work and authenticated references make that boundary explicit. A real scanner daemon/signature update policy and broker smoke check are operational prerequisites; controlled protocol tests and recording publishers are not evidence of live delivery.

Tests cover aggregate transitions, streamed limits, owner isolation, quarantine/scanner failure, TXT/PDF/DOCX extraction and hostile formats, ClamAV protocol responses, JWT/service authorization, real PostgreSQL migrations/model parity, GridFS partial/idempotent cleanup, outbox retry identities, ingestion deduplication and deletion races. Verification results and deployment limits are recorded in the plan and File runbook.
