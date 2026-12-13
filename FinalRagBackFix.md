# FinalRagBackFix.md

## Backend-RAG Integration Discrepancy Analysis & Remediation Plan

**Date:** 2026-12-13  
**Scope:** Compare `/home/mos/Desktop/rag-agent.back` (C# .NET 10 backend) with `/home/mos/Desktop/rag` (Python RAG service)  
**Status:** Critical discrepancies identified — backend assumes RAG capabilities that the Python service does not provide

---

## Executive Summary

The backend implements a **full microservices architecture** expecting a **production-ready RAG HTTP service** with:
- Authenticated `/api/rag/ask` SSE endpoint
- Private upload isolation and ingestion/deletion APIs
- BGE-M3 embeddings (1024-dim) + Qwen2.5 generation via vLLM on H200
- pgvector/HNSW vector store with hybrid BM25 search

**Reality:** The Python RAG service at `/home/mos/Desktop/rag` is a **CLI/library only** with:
- ❌ No HTTP server, no `/api/rag/ask` endpoint
- ❌ No JWT authentication/authorization
- ❌ No private upload isolation — uses global indexes
- ❌ No incremental ingestion/deletion APIs
- ❌ Uses **OpenAI models** (gpt-5.6-luna, text-embedding-3-large), **not** BGE-M3/Qwen
- ❌ No Dockerfile, no deployment manifests, no locked dependencies
- ❌ In-memory checkpoints only (no durable clarification continuation)
- ❌ No production observability, health checks, or readiness probes

**Audit Result (2026-12-12):** User selected **unchanged Python RAG + subprocess bridge**. Backend uses `rag_bridge.py` to call Python graph as library. Only **shared corpus** supported; private attachments **rejected**; File HTTP ingestion **disabled**.

---

## Discrepancy Matrix

| # | Area | Backend Expectation (Architecture/Plan) | Python RAG Reality | Gap Severity | Resolution |
|---|------|----------------------------------------|-------------------|--------------|------------|
| 1 | **Transport** | HTTP/SSE `POST /api/rag/ask` with JWT auth | CLI `main.py` using `input()` | **Critical** | Backend uses subprocess bridge (`rag_bridge.py`) — **implemented** |
| 2 | **Authentication** | RS256 JWT validation, issuer/audience/expiry checks | None — no auth concept | **Critical** | Bridge runs as backend user; Chat forwards user JWT to Python via stdin (not validated by Python) — **partial** |
| 3 | **Private Uploads** | Per-user isolation, attachment IDs scoped before retrieval | Global indexes only; no ownership filtering | **Critical** | **Rejected** — Chat returns error if `AttachedFileIds.Count > 0` when `!rag.SupportsAttachments` — **implemented** |
| 4 | **Ingestion API** | `POST /api/rag/ingest` + `POST /api/rag/delete` with 202 acceptance | None — `build_indexes.py` is offline batch only | **Critical** | **Disabled** — File HTTP delivery stays off (`File__Rag__Enabled=false`) — **implemented** |
| 5 | **Clarification** | Durable thread binding, session-bound continuation, bounded state | In-memory `InMemorySaver` only; no persistence | **High** | Bridge reconstructs pending state from committed assistant metadata on each call — **implemented** |
| 6 | **Embeddings** | BGE-M3 1024-dim on H200 (FP8) via vLLM/TGI | OpenAI `text-embedding-3-large` (3072-dim) | **High** | **Architecture superseded** — ADR 0004: Python owns model choice; backend does not enforce dimensions |
| 7 | **Generation** | Qwen2.5-14B on H200 via vLLM (streaming, PagedAttention) | OpenAI `gpt-5.6-luna` via LangChain `ChatOpenAI` | **High** | **Architecture superseded** — ADR 0004: Python owns model choice |
| 8 | **Vector Store** | pgvector + HNSW (`DocumentChunk.Embedding vector(1024)`) | LlamaIndex `VectorStoreIndex` + `PropertyGraphIndex` (file-based) | **High** | **Architecture superseded** — Python owns storage |
| 9 | **Chunking** | RecursiveCharacterTextSplitter 512 tokens / 64 overlap, Persian separators | LlamaIndex `HierarchicalNodeParser` (2048/512/128 tokens) | **Medium** | **Architecture superseded** — ADR 0003: RAG owns chunking; File preserves raw extraction |
| 10 | **Hybrid Search** | pgvector similarity + PostgreSQL `tsvector` BM25 + RRF | `AutoMergingRetriever` + `PGRetriever` (synonym + vector) | **Medium** | **Architecture superseded** — Python owns retrieval |
| 11 | **Deployment** | Docker/K8s, GPU resources, health checks, TLS, secrets | None — no Dockerfile, no Compose, no K8s manifests | **Critical** | **External work** — backend Compose mounts readonly checkout + runtime |
| 12 | **Observability** | OpenTelemetry, structured logs, metrics, distributed tracing | `print()` statements, optional LangSmith tracing | **Medium** | Backend adds tracing around bridge; Python internals uninstrumented |
| 13 | **Dependencies** | Pinned versions, `requirements.lock`, security scanning | `requirements.in` only (if exists), no lock file | **High** | Backend generates `requirements.lock` for bridge runtime |
| 14 | **Indexes** | Built via ingestion pipeline, updated incrementally | `build_indexes.py` — full rebuild only | **High** | **External work** — no incremental indexing in Python |
| 15 | **Citations** | Source references in retrieved metadata | `node_id`, `source_id`, `metadata` in results — **available** | **Low** | Bridge passes through; Chat persists text only (structured citations deferred) |

---

## Critical Fixes Required

### 1. Python RAG Service Must Implement HTTP API (External Work)

**File:** `/home/mos/Desktop/rag/` (new files needed)

**Required endpoints:**
```http
POST /api/rag/ask          # SSE streaming with JWT auth
POST /api/rag/ingest       # Document ingestion (202 durable acceptance)
POST /api/rag/delete       # Document deletion (202 durable acceptance)
POST /api/rag/ready        # Health/readiness probe
GET  /api/rag/health       # Liveness probe
```

**Authentication requirements:**
- RS256 JWT validation (signature, issuer, audience, expiry, subject)
- Derive `user_id` from `sub` claim — **never** trust body `userId`
- Scope retrieval to authenticated user before ranking/graph traversal/parent merge
- Reject requests with `attachedFileIds` until private isolation implemented

**SSE Contract (must match `RagHttpClient.cs` expectations):**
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
- Durable checkpoints required (not `InMemorySaver`)

### 2. Private Upload Isolation (External Work)

**Current Python state:** Global indexes only — no ownership concept.

**Required changes in Python RAG:**
```python
# Retrieval must filter by owner before ranking
def retrieve_with_ownership(query: str, user_id: str, attached_file_ids: list[str]):
    # 1. Verify user owns all attached_file_ids via File Service callback
    # 2. Build filter: (source_type == 'cra_dataset') OR (source_id IN attached_file_ids AND owner == user_id)
    # 3. Apply filter in BOTH hierarchical retriever AND knowledge graph retriever
    # 4. Auto-merging and parent merging must respect ownership filter
    pass
```

**Until implemented:** Backend correctly rejects private attachments (`Chat__Rag__SupportsAttachments=false`).

### 3. Ingestion/Deletion API (External Work)

**File Service sends (when `File__Rag__Enabled=true`):**
```http
POST /api/rag/ingest
Authorization: Bearer <service-jwt>
Idempotency-Key: <MessageId>
Content-Type: application/json

{
  "fileId": "uuid",
  "userId": "uuid",
  "version": 3,
  "sourceType": "user_upload",
  "sourceId": "uuid",
  "contentPath": "extractions/uuid-v3.txt",
  "extractedTextHash": "sha256...",
  "extractionVersion": 1,
  "timestamp": "2026-12-13T...",
  "correlationId": "uuid",
  "causationId": "uuid",
  "contractVersion": 1
}
```

**Python must:**
1. Return **202 Accepted** only after **durable acceptance** (not indexing completion)
2. Deduplicate by `MessageId` (idempotency key)
3. Fetch canonical extraction via `GET /api/files/internal/{fileId}/extract` with `files.extract.read` scope
4. Verify `userId`, `version`, `extractedTextHash` match
5. Chunk using **tokenizer budgets** (not character counts)
6. Index into **both** hierarchical and property graph stores
7. Persist **deletion tombstones** so late `ready` events cannot resurrect deleted docs
8. Publish `DocumentIngestedV1` on `rag.document.ingested` or callback `POST /api/files/internal/{fileId}/ingested`

### 4. Model & Infrastructure Alignment (External Work)

| Component | Architecture Spec | Python Current | Required Action |
|-----------|------------------|----------------|-----------------|
| Embedding | BGE-M3 1024-dim on H200 | OpenAI text-embedding-3-large 3072-dim | Deploy BGE-M3 on H200 or update architecture |
| Generation | Qwen2.5-14B on H200 vLLM | OpenAI gpt-5.6-luna | Deploy Qwen on H200 or update architecture |
| Vector Store | pgvector + HNSW | LlamaIndex file-based | Keep LlamaIndex or migrate to pgvector |
| Chunking | 512 tokens / 64 overlap | Hierarchical 2048/512/128 | Align or document divergence |
| Persian Normalization | Custom (ZWNJ, letter variants) | None visible | Implement in Python ingestion |

**Decision point:** Either
- **Option A:** Update Python RAG to match architecture (BGE-M3, Qwen, pgvector, Persian chunking)
- **Option B:** Update architecture docs to reflect Python reality (OpenAI models, LlamaIndex stores)

**ADR 0004 currently chooses Option B** — Python owns models/retrieval. But architecture docs still reference BGE-M3/Qwen/pgvector.

### 5. Deployment & Operations (External Work)

**Missing in Python RAG:**
- [ ] `Dockerfile` with multi-stage build (runtime + model deps)
- [ ] `docker-compose.yml` for local dev (with model serving)
- [ ] Kubernetes manifests (Deployment, Service, HPA, PDB, NetworkPolicy)
- [ ] Health/readiness endpoints (`/health`, `/ready`)
- [ ] Locked dependencies (`requirements.lock` via `pip-tools` or `uv`)
- [ ] Security scanning (Trivy, Snyk, or GitHub Dependabot)
- [ ] OpenTelemetry instrumentation (traces, metrics, logs)
- [ ] Structured JSON logging (UTC, correlation IDs)
- [ ] Graceful shutdown (SIGTERM handling, in-flight request drain)
- [ ] GPU resource requests/limits for H200

---

## Backend Fixes (Already Implemented / Verified)

The following backend changes correctly adapt to the frozen Python RAG:

| Fix | Location | Status |
|-----|----------|--------|
| Subprocess bridge (`rag_bridge.py`) | `src/CRA.RagService/Bridge/rag_bridge.py` | ✅ Implemented |
| PythonRagClient with SSE parsing | `src/CRA.ChatService/Infrastructure/Rag/PythonRagClient.cs` | ✅ Implemented |
| Chat rejects private attachments when `!SupportsAttachments` | `SendMessageCommandHandler.cs:28-29` | ✅ Implemented |
| File HTTP ingestion disabled by default | `File__Rag__Enabled=false` | ✅ Implemented |
| Clarification reconstruction from assistant metadata | `SendMessageCommandHandler.cs:46-65` | ✅ Implemented |
| Chat readiness checks Python prerequisites | `PythonRagReadiness.cs` | ✅ Implemented |
| Gateway removes public RAG route | `CRA.ApiGateway` routes | ✅ Implemented |
| Dataset preparation tool (offline) | `CRA.RagService/Tools/DatasetPreparation/` | ✅ Implemented |

---

## Architecture Document Updates Required

The following files in `/home/mos/Desktop/rag-agent.back/docs/` contain **outdated assumptions** that must be corrected:

### 1. `Architecture.md` — Section "RAG Service (Knowledge & Retrieval)" (lines 57-73)
**Current:** Describes pgvector, BGE-M3, Qwen2.5, hybrid search as if implemented in .NET
**Fix:** Update to reflect ADR 0004 — Python owns retrieval; backend only integrates via bridge/HTTP. Remove .NET RAG implementation details.

### 2. `Architecture.md` — Section "RAG Pipeline (Persian, H200 GPU)" (lines 355-419)
**Current:** Detailed BGE-M3/Qwen specs, pgvector SQL, chunking strategy
**Fix:** Move to "External Python RAG Specification" section; mark as **requirements for Python service**, not backend implementation.

### 3. `Architecture.md` — Section "Project Structure" (lines 434-489)
**Current:** Shows `CRA.RagService` with Api/Application/Domain/Infrastructure
**Fix:** Mark `CRA.RagService` as **"Unused scaffolding — see ADR 0004"**. Only `Bridge/` and `Tools/DatasetPreparation/` are active.

### 4. `Architecture.md` — Section "Key NuGet Packages" (lines 554-575)
**Current:** Lists `pgvector.EntityFrameworkCore`, vLLM clients
**Fix:** Remove RAG-specific packages; they belong to Python `requirements.lock`.

### 5. `Architecture.md` — Section "Implementation Priority" (lines 578-585)
**Current:** Week 4: "RAG Service (pgvector, BGE-M3, Qwen2.5, Hybrid search)"
**Fix:** Replace with "Week 4: External RAG Integration (bridge, contracts, dataset prep) — Python implements retrieval"

### 6. `plan.md` — Phase 4 (lines 235-277)
**Current:** Checklist for .NET RAG implementation
**Fix:** Already updated per ADR 0004 — but verify all items reflect **backend-only** scope.

### 7. `plan.md` — Phase 6 (lines 328-359)
**Current:** Dataset preparation tool ✅
**Fix:** Ensure "External import and acceptance gates" (6.3) clearly state Python responsibility.

### 8. `plan.md` — Open Decisions table (lines 447-461)
**Current:** "Persian text normalization", "Reranker model" — assigned to backend
**Fix:** Move to "External Python RAG Decisions" section; backend cannot decide.

---

## Python RAG Service Remediation Checklist

**Owner:** Python RAG repository maintainer (`/home/mos/Desktop/rag/`)  
**Priority:** Blocking for production deployment

### Must Have (P0 — Blocks Live Integration)

| ID | Task | File/Location | Notes |
|----|------|---------------|-------|
| P0-1 | Add FastAPI/Starlette HTTP server | New `server.py` | Expose `/api/rag/ask`, `/api/rag/ingest`, `/api/rag/delete`, `/ready`, `/health` |
| P0-2 | Implement RS256 JWT validation middleware | New `auth.py` | Use `python-jose` or `authlib`; validate iss/aud/exp/sub |
| P0-3 | Implement SSE streaming endpoint | `server.py` / `rag_handler.py` | Match backend contract exactly (see §1) |
| P0-4 | Add durable checkpointing (replace `InMemorySaver`) | `graph.py` | Use `PostgresSaver` or `SqliteSaver` with user/session binding |
| P0-5 | Implement ownership filtering in retrievers | `retrieval/hierarchical.py`, `retrieval/knowledge_graph.py` | Filter by `user_id` before ranking/merge |
| P0-6 | Implement ingestion endpoint | `server.py` | 202 acceptance, deduplication, fetch from File Service |
| P0-7 | Implement deletion endpoint | `server.py` | Tombstones, idempotent chunk deletion |
| P0-8 | Add Dockerfile + docker-compose.yml | Root | Multi-stage, GPU support, health checks |
| P0-9 | Generate `requirements.lock` | Root | `pip-tools compile` or `uv lock` |
| P0-10 | Add structured JSON logging + OpenTelemetry | New `observability.py` | UTC, correlation IDs, trace propagation |

### Should Have (P1 — Production Readiness)

| ID | Task | Notes |
|----|------|-------|
| P1-1 | Kubernetes manifests (Kustomize) | Staging/production overlays |
| P1-2 | Health/readiness probes with index verification | `/ready` checks retrievers loaded |
| P1-3 | Graceful shutdown (drain in-flight) | SIGTERM handling |
| P1-4 | Rate limiting per user/IP | Prevent abuse |
| P1-5 | Request/response size limits | Match backend bounds (32K output) |
| P1-6 | Prometheus metrics exposition | `/metrics` endpoint |
| P1-7 | Distributed tracing (W3C traceparent) | Propagate from backend |
| P1-8 | Integration tests with backend contracts | Real HTTP + JWT + SSE |

### Nice to Have (P2 — Alignment with Architecture)

| ID | Task | Notes |
|----|------|-------|
| P2-1 | Deploy BGE-M3 on H200 (replace OpenAI embeddings) | If architecture decision stands |
| P2-2 | Deploy Qwen2.5 on H200 (replace OpenAI generation) | If architecture decision stands |
| P2-3 | Migrate to pgvector + HNSW | If architecture decision stands |
| P2-4 | Implement Persian normalization (ZWNJ, letter variants) | In ingestion pipeline |
| P2-5 | Add cross-encoder reranker (BGE-Reranker-v2-M3) | Optional precision boost |
| P2-6 | Incremental indexing (not full rebuild) | For large corpus updates |

---

## Verification Gates

### Backend Verification (Already Passing — 2026-12-12)

| Gate | Result |
|------|--------|
| Full solution build | ✅ Passed (0 warnings/errors) |
| .NET test suite (541 tests) | ✅ 541 passed, 0 failed/skipped |
| Formatting (`dotnet format --verify-no-changes`) | ✅ Passed |
| Git whitespace (`git diff --check`) | ✅ Passed |
| Python bridge unit tests | ✅ 26 passed |
| Real graph tests (controlled deps) | ✅ 3 passed |
| CI delivery tests | ✅ 16 passed |
| Chat publish packaging | ✅ Passed (includes `RagBridge/rag_bridge.py`) |
| Prerequisite probe | ✅ Correctly rejects missing indexes |

### Python RAG Verification (Required Before Live Deployment)

| Gate | Status | Notes |
|------|--------|-------|
| HTTP server starts and serves `/ready` | ❌ Not implemented | |
| JWT validation rejects invalid tokens | ❌ Not implemented | |
| SSE streaming returns valid tokens + `[DONE]` | ❌ Not implemented | |
| Clarification question returned as token + `[DONE]` | ❌ Not implemented | |
| Durable checkpoint survives process restart | ❌ Not implemented | InMemorySaver only |
| Ownership filtering in retrieval | ❌ Not implemented | Global indexes only |
| Ingestion endpoint returns 202 after durable accept | ❌ Not implemented | |
| Deletion endpoint creates tombstones | ❌ Not implemented | |
| Docker image builds and runs | ❌ Not implemented | No Dockerfile |
| `requirements.lock` exists and reproducible | ❌ Not implemented | |
| OpenTelemetry traces propagate from backend | ❌ Not implemented | |
| Load test: 10 concurrent streams < 2s latency | ❌ Not implemented | |
| Persian retrieval relevance on CRA corpus | ❌ Not evaluated | No CRA corpus indexed |

---

## Recommended Action Plan

### Immediate (This Sprint)
1. **Backend team:** Freeze current backend scope — no more RAG-related .NET code
2. **Python team:** Implement P0-1 through P0-5 (HTTP API + auth + SSE + durable checkpoints + ownership)
3. **Both:** Agree on exact SSE frame format, clarification protocol, error codes via shared OpenAPI spec

### Short Term (Next 2 Sprints)
4. **Python team:** Implement P0-6 through P0-10 (ingestion/deletion + Docker + lockfile + observability)
5. **Backend team:** Enable `File__Rag__Enabled=true` in staging; test HTTP delivery end-to-end
6. **Both:** Run cross-service acceptance tests (upload → ingest → chat with attachment)

### Medium Term (Before Production)
7. **Architecture team:** Decide Option A vs Option B for models/infrastructure (see §4)
8. **Python team:** Implement P2 items per architecture decision
9. **DevOps:** Deploy staging with real GPU, model serving, built indexes
10. **QA:** Full end-to-end validation with Persian CRA corpus

---

## Appendix: Key File References

### Backend Integration Points
- `src/CRA.RagService/Bridge/rag_bridge.py` — Subprocess bridge (frozen Python graph)
- `src/CRA.RagService/Bridge/README.md` — Bridge configuration & testing
- `src/CRA.ChatService/Infrastructure/Rag/PythonRagClient.cs` — HTTP client (legacy, for future HTTP RAG)
- `src/CRA.ChatService/Infrastructure/Rag/RagHttpClient.cs` — HTTP SSE client
- `src/CRA.ChatService/Application/Commands/SendMessageCommandHandler.cs` — RAG integration logic
- `src/CRA.FileService/Application/Interfaces/FilePorts.cs` — Ingestion acknowledgment callback
- `src/operations/RAG-ALIGNMENT.md` — Audit resolution record

### Python RAG Entry Points
- `/home/mos/Desktop/rag/main.py` — CLI entry point
- `/home/mos/Desktop/rag/graph.py` — LangGraph compilation
- `/home/mos/Desktop/rag/retrieval/hierarchical.py` — Hierarchical retriever
- `/home/mos/Desktop/rag/retrieval/knowledge_graph.py` — Property graph retriever
- `/home/mos/Desktop/rag/config.py` — Model configuration (OpenAI)
- `/home/mos/Desktop/rag/build_indexes.py` — Offline index building

### Architecture Decision Records
- `docs/adr/0004-external-python-rag-integration.md` — Primary boundary decision
- `docs/adr/0003-file-quarantine-and-ingestion.md` — File/RAG ownership split
- `docs/adr/0005-gateway-and-local-integration.md` — Gateway routes (no public RAG)
- `docs/adr/0006-cra-dataset-preparation.md` — Dataset prep boundary
- `docs/adr/0007-testing-and-observability.md` — Observability scope

---

## Conclusion

**The backend correctly implements its authorized scope** — integrating with an **unchanged, frozen Python RAG** via subprocess bridge, supporting **shared corpus only**, with private attachments rejected and File HTTP ingestion disabled.

**The Python RAG service is not production-ready** and requires significant work (P0 items) before live deployment. The architecture documents in the backend repository must be updated to reflect that RAG implementation details (BGE-M3, Qwen, pgvector, hybrid search) are **requirements for the Python service**, not backend implementation tasks.

**No further backend RAG work is needed** until the Python service implements the HTTP contract. The backend is ready to integrate once the external API exists.

---

*Generated by Claude Fable 5.2 on 2026-12-13*  
*Based on audit of `/home/mos/Desktop/rag-agent.back` (8 phases complete) vs `/home/mos/Desktop/rag` (CLI/library only)*