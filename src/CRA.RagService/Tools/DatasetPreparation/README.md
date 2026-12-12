# CRA dataset preparation

This offline .NET 10 tool validates a CRA export and prepares unchunked documents for the external Python RAG owner. It preserves the existing service structure and uses no additional NuGet packages. It makes no network, database or model calls. The .NET RAG API remains unused scaffolding. [ADR 0006](../../../../docs/adr/0006-cra-dataset-preparation.md) records the boundary and incremental design.

The backend and `/home/mos/Desktop/rag/` currently contain no real CRA JSON/JSONL/CSV/Parquet export. The four arXiv PDFs are demonstration material. The Python loader accepts PDFs and has no CRA interchange adapter or authenticated bulk-import API. Its storage contains no built indexes. Actual acquisition, accepted field mapping, corpus approval, importing and search-quality checks remain pending.

## Prepare an export

Run from the repository root with its pinned SDK. Keep source exports in a protected location outside Git. The output below is ignored by `src/.gitignore` and contains full source text. Restrict permissions and retention like the input; the utility inherits the process umask.

```bash
umask 077
./.dotnet/dotnet run --project src/CRA.RagService/Tools/DatasetPreparation -- prepare \
  --input /secure/exports/cra.jsonl \
  --output src/CRA.RagService/Tools/DatasetPreparation/artifacts/cra-2026-12 \
  --dataset cra-regulations --revision 2026-12 \
  --scope-reference corpus-policy-review-42 \
  --id-field regulation_id --text-field body \
  --title-field title --url-field source_url --batch-size 100
```

The example field names are placeholders, not a verified CRA schema. Supply the actual export's stable string ID and text fields. Optional title/URL mappings can be omitted. Mappings are exact, case-sensitive top-level names. Use distinct mapped fields. Optional JSON values can be absent/null; configured CSV columns must exist. Unmapped fields are ignored. Blank IDs/text, duplicate source IDs, duplicate JSON properties/CSV headers, invalid URLs and malformed records fail preparation. URLs permit only absolute HTTP/HTTPS without embedded credentials and are never fetched.

Input must be strict UTF-8, optionally with a UTF-8 BOM:

| Format | Shape |
| --- | --- |
| `json` | Array of objects |
| `jsonl` | One object per nonempty line |
| `csv` | Comma-separated header and matching rows, including quoted multiline values/escaped quotes |

Use `--format json|jsonl|csv` to override extension detection. Parquet requires separately reviewed conversion; retain the original export hash, conversion recipe and converted-file hash. This tool hashes only its input. Do not silently use positional row numbers as stable IDs.

Dataset IDs are 1–64 lowercase ASCII letters/digits/dot/underscore/hyphen, starting with a letter/digit. Revision is a nonempty printable label of at most 128 characters; scope reference is a nonempty printable policy reference of at most 2048 characters. Neither determines authorization or version ordering.

## Documents and progress

Each `batch-000001.jsonl` line contains:

| Field | Meaning |
| --- | --- |
| `schemaVersion` | `1` |
| `datasetId`, `sourceId`, `revision` | Dataset namespace, stable source ID, operator revision label |
| `sourceType` | `cra_dataset` |
| `documentId` | Lowercase SHA256 of UTF-8 `datasetId + NUL + sourceId`, stable across revisions |
| `content`, `contentSha256` | Exact original text and SHA256 of its UTF-8 bytes |
| `title`, `url` | Optional original citation metadata, otherwise null |
| `accessScope`, `scopeReference` | `cra_corpus` and explicit policy reference; neither grants access |

Persian letter variants, ZWNJ, whitespace and content line endings remain intact. No normalization, chunking, tokens, embeddings or model choices occur here. JSON Unicode escapes decode to the original text. Batches are deterministic for identical input/settings and retain input order.

`manifest.json` records schema version, `preparing`/`prepared` status, input SHA256, settings/input fingerprint, dataset/revision/scope reference, document count and each batch's filename, count and SHA256. Console progress reports counts only. A complete manifest follows validation of every document and a final input-hash comparison. Consumers must require `prepared` and verify all batch hashes before import. Prepared documents have not been indexed, published or made searchable.

Limits: 1 MiB UTF-8 per content field; 8 MiB per raw record and serialized batch; 2048 characters per mapped metadata field; 4096 CSV columns; 64 JSON nesting levels; 1,000,000 documents and 10,000 batches. Configure 1–1000 documents per batch; the byte budget can flush earlier. Mapping option names have a 128-character limit. The reader streams input, buffering a bounded record and batch; duplicate detection retains IDs up to the document budget. Partition larger exports deliberately with stable dataset identities.

## Resume

A fresh run requires an absent output directory. After interruption, repeat the same command with `--resume`. Input bytes, mappings, batch size, identity, revision, format and policy reference must match the checkpoint. Corrected source data/settings require a new output directory. Exit codes: `0` prepared; `1` data/filesystem/integrity failure; `2` invalid arguments; `130` cancellation. CLI diagnostics omit source values/private paths.

An exclusive `.prepare.lock` prevents concurrent local writers. Batches/manifests use flushed temporary writes and rename. Resume validates committed hashes, replays input from the beginning and compares canonical batches before continuing. It tolerates an identical batch renamed just before a checkpoint interruption. Missing/changed committed batches, unrelated output files and output links fail. A crash before the initial manifest commits requires a new output directory. Storage corruption/power loss can require backup recovery; this is not a database transaction or remote ingestion checkpoint.

Never import a `preparing` directory or consume batches while preparation runs. A later invalid row, duplicate ID, cancellation or input mutation can leave batch files beside an incomplete manifest.

## External import and acceptance

The future Python adapter must map `documentId` to LlamaIndex `Document.id_`, `content` to `Document.text`, and source identity/revision/hash/title/URL/policy to metadata. Preserve source links and policy on every hierarchy level and graph provenance. Build both retrieval stores from the same shared nodes and publish only when both are durably consistent. Its existing PDF-only loader does not implement this mapping. Preserve its approved chunking/model policy. Do not insert .NET `DocumentChunk` rows or repurpose private File V1 events.

An authorized corpus operator must approve export rights, source mapping and audience before import. The external service must resolve the policy reference and enforce access before vector ranking, graph traversal, parent merging, caching and citations. `cra_corpus` does not mean public; private upload ownership stays separate. There is no public gateway import route or automatic remote submission.

Future incremental imports compare stable IDs plus content and canonical provenance/policy hashes. Use explicitly ordered generations, idempotent upserts, tombstones, reconciliation and publication of both stores together. This tool does not compute a provenance-only hash or change set. Absence from a partial export never authorizes deletion; require an authoritative snapshot and reviewed deletion set.

Real acceptance requires an approved CRA export, external adapter and controlled bulk load with actual both-store progress. Evaluate representative Persian questions against reviewed relevant source IDs/citations, insufficient evidence and cross-corpus/private access denial. Include ZWNJ/letter variants and mixed-language queries. Synthetic preparation tests do not establish retrieval quality, working external APIs or built indexes.

## Verification

From the repository root:

```bash
./.dotnet/dotnet test src/CRA.RagService/Tests/CRA.RagService.Tests.csproj \
  --logger trx --results-directory /tmp/cra-dataset-test-results
./.dotnet/dotnet build src/CRA.RagChatbot.sln --no-restore
./.dotnet/dotnet format src/CRA.RagChatbot.sln --no-restore --verify-no-changes
```

Tests use synthetic Persian data and temporary directories, covering format/provenance mapping, text preservation, deterministic identity/batching, interrupted resume, malformed/oversized input and integrity checks.
