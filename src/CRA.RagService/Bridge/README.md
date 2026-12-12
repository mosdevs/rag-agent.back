# Backend bridge to the unchanged Python RAG

Chat calls the existing Python graph as a library through rag_bridge.py. The RAG checkout, graph, models, prompts, retrieval and index format stay unchanged. The backend owns process isolation, authenticated sessions, history, clarification continuation, streaming conversion and cancellation. The unused .NET RAG API is not deployed.

Only the existing shared corpus is supported. Every user of this deployment must be authorized for that corpus. Private upload attachments are rejected before a user message or generation is created. File HTTP ingestion stays disabled; uploaded files can be scanned/extracted but cannot become searchable through this bridge.

Configure Chat using environment variables:

~~~sh
export Chat__Rag__Mode=Python
export Chat__Rag__Python__PythonExecutable=/absolute/rag-runtime/bin/python
export Chat__Rag__Python__RagRoot=/home/mos/Desktop/rag
~~~

The published Chat application includes RagBridge/rag_bridge.py. Override Chat__Rag__Python__BridgePath only with an absolute path to the backend bridge. The interpreter needs the dependencies in requirements.in; requirements.lock records the resolved runtime. The checkout needs its existing hierarchical/property graph indexes and model environment. Provision those externally using the RAG project's instructions. Building indexes and asking questions calls the configured providers; prerequisite checks do not.

Run the prerequisite check from the backend repository root:

~~~sh
/absolute/rag-runtime/bin/python -B -u src/CRA.RagService/Bridge/rag_bridge.py --rag-root /home/mos/Desktop/rag --check
~~~

Exit zero and {"ready":true} establish dependency/config imports and readable index prerequisites. This check avoids loading full indexes and does not establish index integrity, model accessibility or retrieval quality. Actual turns load both existing retrievers. A sanitized error with nonzero exit means Chat remains unready. Gateway probes Chat rather than requiring nonexistent Python HTTP endpoints.

Generation uses one JSON object on stdin and NDJSON output. No JWT, prompt or document content is placed in process arguments. Output contains bounded token frames followed by one done frame with pending continuation or null, and requires process exit zero. Cancellation kills the child process tree; generation is never automatically retried. User messages remain saved on failure, while partial assistant output is discarded.

Python mode accepts a question/clarification answer up to 4,000 UTF-16 units. Responses are capped at 32,000 units. Context contains at most 20 recent owned messages and 32,000 units. Pending clarification JSON is bounded to 6,000 units to fit canonical assistant metadata. A pending turn is reconstructed from committed assistant metadata and the next answer, then the unchanged analyzer reruns with its original query and clarification history. This is semantic continuation through the existing graph API, not restoration of a Python process checkpoint. The graph's four-round clarification limit remains. Failed turns cannot overwrite committed continuation state.

The legacy HTTP transport is available only by explicitly setting Chat__Rag__Mode=Http and Chat__Rag__BaseUrl. It supports an independently implemented HTTP provider and existing contract tests. The frozen Python checkout has no such protocol. Direct public /api/rag/ask is removed; generation runs through authenticated Chat sessions and SignalR.

Run deterministic regression tests from the backend root:

~~~sh
python3 -B -m unittest discover -s src/CRA.RagService/Bridge/tests -p 'test_*.py' -v
~~~

These tests use controlled dependencies and do not establish live model quality. Before operational acceptance, use the configured runtime and approved shared-corpus questions, including Persian clarification and contextual follow-ups.
