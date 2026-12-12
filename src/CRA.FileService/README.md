# File Service

Phase 3 uses the existing Api/Application/Domain/Infrastructure/Tests projects. PostgreSQL's `files` schema owns metadata, processing leases, cleanup work, and inbox/outbox records; MongoDB GridFS stores immutable blobs and extracted text. MongoDB `uploaded_files` mirrors canonical progress asynchronously. No cross-store transaction is assumed.

## Configuration and startup

Use environment variables or approved local secret storage; never commit connection passwords or private keys. Required settings:

- `ConnectionStrings__FileDatabase`: dedicated PostgreSQL connection with access to the `files` schema.
- `FileStorage__ConnectionString`, `FileStorage__DatabaseName`, `FileStorage__BucketName`: MongoDB/GridFS location. File does not require MongoDB transactions or a replica set.
- `File__Jwt__Issuer`, `Audience`, `KeyId`, `PublicKeyPem`: Auth RS256 public verification configuration. Optional `PreviousPublicKeys` supports rotation. User subjects must be nonempty UUIDs. Access lifetime follows Auth; query-string credentials are never accepted.
- `File__IngestionJwt__Issuer`, `Audience`, `KeyId`, `PublicKeyPem`, `AllowedSubjects__0`: optional separate service audience and explicitly allowed RAG subjects. Service JWTs require `files.extract.read` scope. With no configuration, internal extraction access is disabled. Never share an Auth signing private key with File.
- `File__AllowedOrigins__0`: explicit browser origin; no wildcard credential policy.
- `ClamAv__Endpoint`: private `tcp://host:3310` or Unix socket; bounded `TimeoutSeconds` (default 30). Enable and configure clamd INSTREAM support and StreamMaxLength above 50 MiB. Do not expose this daemon publicly.
- `RabbitMQ` settings follow Shared.Messaging. Events use topic exchange `cra.events`; provision private producer/consumer credentials and ACLs.

Apply reviewed migrations explicitly before starting the service. From repository root, with dotnet-ef 9.0.3 installed and the pinned repository SDK on PATH:

```sh
dotnet ef database update --project src/CRA.FileService/Infrastructure --startup-project src/CRA.FileService/Infrastructure --context FileDbContext
.dotnet/dotnet run --project src/CRA.FileService/Api
```

Migration execution must be a deployment/operator operation, never performed concurrently by API replicas. The isolated extractor requires the .NET runtime host and the deployed API assembly/dependencies; single-file and native-AOT publication are not supported. The private `--extract-file` CLI is a parser child entry point, not a public processing endpoint.

`/live` checks process liveness; `/ready` checks PostgreSQL and MongoDB. Monitor scanner availability and broker/backlog separately: dependency outages retain durable work. Development Swagger is `/swagger`; request examples are in `Api/Files.http`.

## API and status

All public operations require the owner's validated user JWT:

| Method | Path | Behavior |
| --- | --- | --- |
| POST | `/api/files/upload` | One multipart `file` field; 201 + Location after durable metadata/blob reservation completes |
| GET | `/api/files?offset=0&limit=50` | Owner-only bounded pagination; maximum 100, offset 10000 |
| GET | `/api/files/{id}` | Owner-only metadata/progress |
| GET | `/api/files/{id}/download` | Attachment only after successful scan/extraction; quarantined files return 409 |
| DELETE | `/api/files/{id}` | Immediate canonical tombstone; 204, asynchronous blob/vector cleanup |
| GET | `/api/files/internal/{id}/extracted?userId={owner}&version={generation}` | Separate authorized service JWT; exact owner and immutable extraction generation required |

Missing, foreign, and deleted resources return 404. A caller cannot select upload ownership. Resource bodies never expose storage IDs or database entities. Downloads disable caching and content sniffing.

Status JSON values are lowercase. `Uploading → Processing → Extracted → Ready`; terminal failures become `Failed`, deletion becomes `Deleted`. `Extracted` means safely scanned and extracted, with progress 80 and chunk count 0. Only a matching, deduplicated `DocumentIngestedV1` acknowledgment advances to `Ready`/100 and supplies the actual chunk count. No document becomes searchable merely because extraction succeeded.

## Upload and parser bounds

Only extension/MIME/magic-matched PDF, DOCX and UTF-8 TXT are accepted. Files stream through private temporary disk files with a 50 MiB cap; the entire upload is never held in RAM. Multipart parsing disables MVC form buffering and rejects extra fields/files. Requests have a two-minute deadline; local concurrency/rate limits bound API pressure. Configure reverse-proxy body limits to allow multipart overhead above 50 MiB.

Virus scanning uses bounded asynchronous clamd INSTREAM calls. The scaffold's pinned ClamAV.Net client has uncancellable connection/disposal paths, so File uses direct TCP/Unix socket transport instead (see ADR 0003). Virus scanning precedes extraction. Infected content fails permanently; scanner timeout/unavailability retries without enabling downloads, extraction or ingestion. TXT rejects binary controls/invalid UTF-8. DOCX expansion, entries, compression ratio, XML character counts, DTD/external-resource resolution, macros, and package type are checked. PdfPig enforces page/text limits; OpenXml streams the main document. Original Persian text, ZWNJ and letter forms are preserved for citation provenance; normalization/tokenization belong to RAG.

Extraction runs in a separate process with a hard parent deadline, bounded stdout, a managed heap cap, and monitored working-set cap (default 512 MiB). The parent kills the process tree on timeout/memory overflow/cancellation. Working-set sampling can briefly overshoot the threshold; deploy with container memory/CPU/PID/temp-disk quotas for OS enforcement. Child processes receive no service credentials. Configure `DocumentExtraction` limits at startup. OCR and password-protected PDF support are not supplied.

## Delivery, deletion and recovery

Processing is driven by canonical SQL work records, so a broker outage does not prevent scanning/extraction. Five-minute leases fence workers; processing has a shorter two-minute deadline. At most ten processing attempts are allowed. Storage identities are reserved before GridFS writes; retries reuse immutable IDs. Stale uploading reservations are reconciled after 30 minutes. PostgreSQL and GridFS require backup/recovery as a pair; restore metadata first and reconcile missing blobs before serving traffic.

Transactional outbox payloads contain owner, file identity, extraction generation/hash, contract version, timestamps and correlation/causation. No file text, display names, credentials, or signed fetch URLs are sent to RabbitMQ. Published routes:

- `file.document.uploaded`, `file.document.processed`, `file.document.failed`
- `rag.document.ready`: `DocumentReadyForIngestionV1`, source `user_upload`, immutable extraction version/hash and relative authenticated content path
- `file.document.deleted`: `DocumentDeletedV1`, ordered versioned tombstone

RAG publishes `DocumentIngestedV1` on `rag.document.ingested`; the durable `cra-files-ingested-v1` consumer deduplicates message IDs and checks owner, generation/hash and canonical status. Broker delivery is at least once. Outbox publish uses stable transport IDs and bounded leases/retries/backoff; ten failures quarantine a row for operator repair. Retain identities when replaying. RAG Phase 4 must enforce owner scope on fetch/search/citations, deduplicate ingestion generations, and retain deletion tombstones to reject reordered ready events. File never accesses RAG tables. Until Phase 4 implements these contracts, uploads remain `Extracted` and vector deletion is pending downstream consumption.

Deletion denies new reads immediately and persists a deletion notification in the same SQL transaction. Physical GridFS cleanup waits at least five minutes (and past an active worker lease) so late bounded writes cannot become orphaned after cleanup. Both blob/text IDs and interrupted GridFS chunks are removed idempotently. Failed uploads receive the same durable cleanup. Existing in-flight downloads can finish. Monitor `Work.CleanupAfter`, `CleanupQuarantined`, `MirroredVersion`, pending/quarantined `Outbox`, retry attempts and `Status`; inspect sanitized error codes rather than private document content. Repair dependencies, preserve row/message identities, then reset quarantined attempts/schedules using reviewed operator SQL. Replaying must never clear tombstones or reuse file identities for new content. No retention duration/tenancy choice is introduced.

## Verification

Tests use the pinned xUnit/Testcontainers stack, actual PostgreSQL migrations, MongoDB/GridFS, real JWT middleware, and a controlled ClamAV INSTREAM endpoint. Optional existing disposable infrastructure can be supplied using `FILE_TEST_DATABASE` and `FILE_TEST_MONGO`; tests create/drop isolated random databases. API tests use a controlled scanner; no uploaded document or secret goes to an external provider.

```sh
.dotnet/dotnet test src/CRA.FileService/Tests/CRA.FileService.Tests.csproj --logger trx --results-directory /tmp/cra-files-results
.dotnet/dotnet build src/CRA.RagChatbot.sln --no-restore
.dotnet/dotnet format src/CRA.RagChatbot.sln --verify-no-changes --no-restore
```

A real clamd signature-database run and live RabbitMQ topology/delivery remain separate operational smoke checks. Contract tests do not claim that those daemons were deployed or exercised. See [ADR 0003](../../docs/adr/0003-file-quarantine-and-ingestion.md) and phase notes for verification actually executed in this task.

## External RAG integration

File can deliver ingestion/deletion notifications over authenticated HTTP using the same durable outbox, and accept a scoped indexing-completion callback. HTTP delivery is disabled by default. See the [external RAG integration runbook](../CRA.RagService/README.md) for configuration, endpoint contracts, retries and the external implementation prerequisites. Successful extraction remains Extracted until a matching callback or broker acknowledgment arrives.
