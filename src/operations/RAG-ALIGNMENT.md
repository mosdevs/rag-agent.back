# Audit resolution: frozen RAG shared corpus

The December 12, 2026 audit found backend HTTP requirements absent from /home/mos/Desktop/rag/. The user selected an unchanged RAG component and shared-corpus support. This decision supersedes ADR 0004's assumption that the Python repository would later implement the backend's HTTP contract.

The backend consumes the existing graph library through a bounded Python subprocess bridge owned by this repository. No model, retrieval, prompt, chunking or index code is replaced. Authenticated Chat remains the public generation entry point; Gateway has no direct RAG route or cluster. Chat checks Python prerequisites. Durable history and pending clarification are stored with canonical Chat messages; each turn is reconstructed in a fresh process.

| Audit finding | Resolution |
| --- | --- |
| Missing Python HTTP/SSE endpoints | Python library transport defaults on; backend translates graph events to SignalR. |
| Private ingestion/deletion absent | Shared corpus only; private attachments rejected, File HTTP delivery disabled. |
| No durable clarification/history | Recent canonical owned messages and committed pending clarification supplied on each call. |
| Response limits disagree | Both transports use Chat's 32,000-unit domain cap. |
| HTTP header deadline | Default Python transport uses the two-minute generation deadline without an HTTP headers phase. |
| Nonexistent RAG readiness URL | Removed public RAG proxy destination; Chat checks its Python prerequisites. |
| CI requires deployment placeholders | Structural validation accepts references and configured values; release still rejects placeholders. |

A compatible runtime, model environment and existing indexes must be provisioned outside the frozen checkout. Compose mounts the checkout and runtime read-only; Kubernetes expects reviewed read-only PVCs and model environment secrets. Model-free tests do not prove live model access, answer quality or private document support.

See [bridge setup](../CRA.RagService/Bridge/README.md). Historical ADRs and the original audit record the earlier boundary; this decision records the revised authorized scope. No retention, tenancy, model migration or production SDK upgrade is introduced.

## Verification on December 12, 2026

Only the backend repository changed. The separate `/home/mos/Desktop/rag` checkout has a clean Git status, and SHA-256 hashes of its 18 Python source files match the pre-change baseline. No RAG commit or push is required, and nothing was deployed. The bridge, dependency lock and controlled test fixtures are backend files under `src/CRA.RagService/Bridge`.

| Check | Final result |
| --- | --- |
| Full solution build | Passed; zero warnings and errors. |
| Full .NET suite, real disposable PostgreSQL and MongoDB replica set | 541 passed, zero failed or skipped, across seven assemblies. |
| Formatting and Git whitespace validation | Passed. |
| Deterministic Python bridge tests | 26 passed. |
| Actual unchanged graph with locked Python dependencies and controlled models/retrievers | 3 passed. |
| CI delivery tests | 16 passed, including configured Kubernetes values and bridge packaging. |
| CI actionlint, shell checks, staging and production rendering/validation | Passed. |
| Local Chat publish packaging | Passed; published output includes `RagBridge/rag_bridge.py`. No deployment or upload. |
| Actual checkout prerequisite probe | Correctly rejected with `RAG_UNAVAILABLE`; required indexes are absent. |

The .NET suites contain Auth 98, Chat 132, File 147, RAG dataset 68, Gateway 55, observability 38 and cross-service acceptance 3 tests. Chat covers authenticated SignalR through the Python bridge, Persian streaming, persisted clarification after host restart, owner isolation, rejected private attachments, malformed output, cancellation and readiness under generation load. The retained HTTP acceptance tests use a controlled provider and do not demonstrate Python private ingestion.

Real-graph tests exercise the existing LangGraph API, both retrieval branches, the four-round clarification limit and conversation history with controlled dependencies; no model API was called. They do not establish production retrieval relevance, index integrity or provider accessibility. Provision a compatible external Python runtime, existing shared indexes and model configuration before live acceptance. This requires no RAG source change or push.

Evidence is retained in `/tmp/cra-rag-aligned-50v_iuvb`: `build-final.log`, `tests-final.log`, `results-final/*.trx`, `format-final.log`, `ci.log`, `real-graph.log`, `actual-prerequisites.log` and `frozen-rag-hashes.json`. The original audit is `/tmp/cra-rag-audit-0svlc9v1/INTEGRATION-AUDIT.md`. Validate individual .NET outcomes with `python3 operations/validate-results.py /tmp/cra-rag-aligned-50v_iuvb/results-final`.

Project skill guidance used: C# expert, Web API, test authoring and test runner. This session has no Claude Skill invocation tool; their on-disk instructions were followed as the disclosed fallback.
