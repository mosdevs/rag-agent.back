# CRA chatbot API guide for frontend developers

**Backend snapshot** · December 13, 2026 · `e0951a8` · 17 public REST operations and one SignalR hub. All paths are relative to the gateway. Examples use Docker Compose defaults. The Kubernetes base also selects Python chat and disables external file delivery.

[Connection](#connection) · [Sign-in and profile](#sign-in-and-profile) · [Sessions and history](#sessions-and-history) · [Live chat](#live-chat) · [Files](#files) · [Errors and limits](#errors-and-limits) · [Other endpoints](#other-endpoints) · [Acceptance checks](#acceptance-checks)

## What to build

| Screen | Actions | Design constraint |
| --- | --- | --- |
| Sign-in | Request an SMS code, verify it, use the returned profile | First verification creates the account. Preserve leading zeros. |
| Settings | Read and replace the profile | Defaults are Persian (`fa`) and dark mode. Support RTL and mixed-direction text. |
| Conversations | Create, list, rename and delete sessions | Ordered by creation time. No message previews or total count. |
| Chat | Read history over REST, exchange turns over SignalR | One active generation per user across all sessions and tabs. Limit questions to 4,000 UTF-16 units. |
| Search | Search messages, open a hit by `sessionId` and `sequence` | Results span conversations. |
| File library | Upload, track, download and delete private files | **Keep attachments disabled in the default composer.** Send `attachedFileIds: []`. Uploads do not enter the shared Python corpus. |

## Connection

- Use `https://localhost:8443` locally. Trust the local gateway certificate in the browser. Configure the origin per environment without a trailing slash or an extra `/api` or `/v1` prefix.
- Compose allows `http://localhost:5173` by default. A different scheme, host or port requires updating `FRONTEND_ORIGIN`. For Windows/Visual Studio, use `windows-dev/configure.py --frontend-origin` as described in the [Windows guide](windows-dev/README.md). Gateway and Chat both check the hub origin. For a development proxy, forward `/api` and `/hubs/chat` including WebSocket upgrades.
- Send `Authorization: Bearer <accessToken>` except on the three anonymous application POSTs below. Ownership comes from the JWT. Omit `X-User-ID` and user IDs from public request bodies.
- Gateway CORS allows `Authorization`, `Content-Type`, `X-Correlation-ID`, `X-SignalR-User-Agent` and `X-Requested-With`, including browser SignalR negotiation. It exposes `X-Correlation-ID` and `Retry-After`.
- Use `application/json` for JSON bodies. GET and DELETE have no body. Success JSON contains the object directly. Skip JSON parsing for empty responses and read successful downloads as binary.
- Replace `{id}` with a nonzero UUID. Dates are ISO 8601 strings with offsets, e.g. `2026-12-13T08:00:00+00:00`. Counts, versions and cursors are integers. No write requires a version header.

The TypeScript examples share this request helper. It leaves refresh and retry decisions to the caller.

```ts
type UUID = string
type Instant = string
type Page<T> = { items: T[], offset: number, limit: number }
const originUrl = "https://localhost:8443"

async function request(path: string, method = "GET", token?: string, body?: unknown) {
  const headers = new Headers()
  if (token) headers.set("Authorization", "Bearer " + token)
  let data: BodyInit | undefined
  if (body instanceof FormData) data = body
  else if (body !== undefined) {
    headers.set("Content-Type", "application/json")
    data = JSON.stringify(body)
  }
  const response = await fetch(originUrl + path, { method, headers, body: data })
  if (!response.ok) {
    const problem = await response.json().catch(() => null)
    throw Object.assign(new Error(problem?.title || "Request failed"), {
      status: response.status, problem,
      correlationId: response.headers.get("X-Correlation-ID"),
      retryAfter: response.headers.get("Retry-After")
    })
  }
  return response
}
```

## Sign-in and profile

| Method and path | Access | Body | Success | Common failures |
| --- | --- | --- | --- | --- |
| `POST /api/auth/otp/send` | Anonymous | `{"phoneNumber":"09123456789"}` | `202` empty | `400` invalid number, `429` throttled, `503` SMS unavailable |
| `POST /api/auth/otp/verify` | Anonymous | `{"phoneNumber":"09123456789","code":"012345"}` | `200 Tokens` | `400` malformed input, `401` invalid or expired code, `429` |
| `POST /api/auth/refresh` | Anonymous | `{"refreshToken":"<current refresh token>"}` | `200 Tokens` | `400` malformed input, `401` expired, revoked or reused token, `429` |
| `GET /api/auth/profile` | Bearer | — | `200 Profile` | `401`, `404` missing profile |
| `PUT /api/auth/profile` | Bearer | `ProfileUpdate` below | `200 Profile` | `400` invalid fields, `401`, `404` |

```ts
type Settings = { locale: "fa" | "en", theme: "dark" | "light" | "system" }
type Profile = {
  id: UUID, phoneNumber: string, fullName: string | null, avatarUrl: string | null,
  settings: Settings, createdAt: Instant, updatedAt: Instant
}
type ProfileUpdate = Settings & { fullName?: string | null, avatarUrl?: string | null }
type Tokens = {
  accessToken: string, accessTokenExpiresAt: Instant,
  refreshToken: string, refreshTokenExpiresAt: Instant, user: Profile
}
```

### SMS flow

1. Accept an Iranian mobile number up to 32 characters. `09123456789`, `+989123456789` and `00989123456789` represent the same number. The server normalizes Persian and Arabic-Indic digits, spaces, parentheses and hyphens. Profiles return canonical `+989…` numbers.
2. On `202` show verification. The response reveals no registration status, code, challenge ID or countdown. Real delivery requires a configured SMS provider. The values above are illustrative.
3. Submit the same number and **six ASCII digits as a string**. Normalize localized OTP digits before sending. A code is single-use, valid for five minutes and allows five attempts. A new challenge replaces the old one. Send attempts are limited to three per minute and ten per hour per normalized phone, including provider failures.
4. On success initialize the UI from `user`. A verification `401` means the user should check the code or request another one. Skip token refresh here.

### Session renewal and sign-out

The access JWT lasts 15 minutes. Each successful refresh issues a new access token and a new 30-day refresh token. Use the returned expiry times. Send the refresh token unchanged in JSON (32–512 characters, no whitespace). No valid access token is required.

- Share one in-flight refresh across concurrent requests and coordinate tabs if they share tokens. Replace both tokens together. Reusing a rotated refresh token revokes the remaining refresh tokens in its family.
- If a protected read returns `401`, refresh once and retry the read. On refresh rejection, clear user state and return to sign-in. If the response is lost, avoid replaying the old refresh token automatically.
- Keep tokens out of logs and analytics. Sign-out is client-side. Stop SignalR, clear credentials and clear cached private data. There is no public logout or revocation endpoint.

### Profile editor

Send a flat replacement body. Read `locale` and `theme` from `user.settings` after login or `settings` on the profile response.

```json
{
  "fullName": "Sara Ahmadi",
  "avatarUrl": null,
  "locale": "fa",
  "theme": "system"
}
```

Both settings are required and case-sensitive. `fullName` allows 200 characters and no control characters. `avatarUrl` allows 2,048 characters and must be an absolute HTTPS URL without embedded credentials. Blank, omitted or null optional fields clear their values. Include both current values when changing only settings. There is no avatar upload or phone-change operation.

## Sessions and history

All seven operations require a bearer token. Missing, deleted and other users’ sessions return `404`. Invalid input can return `400`.

| Method and path | Input | Success |
| --- | --- | --- |
| `POST /api/chat/sessions` | `{"title":"Research notes"}` | `201 Session`. Use the returned `id` to join. |
| `GET /api/chat/sessions` | `?offset=0&limit=20` | `200 Page<Session>`, newest created first |
| `GET /api/chat/sessions/{id}` | Session ID | `200 Session` with metadata only |
| `PUT /api/chat/sessions/{id}` | `{"title":"Updated notes"}` | `200 Session` |
| `DELETE /api/chat/sessions/{id}` | Session ID | `204` empty. Removes the session and its history, including search results. |
| `GET /api/chat/sessions/{id}/messages` | `?afterSequence=0&limit=50` | `200 HistoryPage`, increasing sequence |
| `GET /api/chat/messages/search` | `?search=network&offset=0&limit=20` | `200 Page<ChatMessage>`, newest messages first |

```ts
type Session = {
  id: UUID, title: string, messageCount: number, lastMessageAt: Instant | null,
  createdAt: Instant, version: number
}
type ChatMessage = {
  id: UUID, sessionId: UUID, role: "user" | "assistant" | "system",
  content: string, sequence: number, tokenCount: number,
  metadataJson: string | null, createdAt: Instant
}
type HistoryPage = { items: ChatMessage[], afterSequence: number, limit: number }
```

- **Titles** require 1–200 characters, some non-whitespace text and no control characters. The server trims them. A new session starts with `messageCount: 0`, `lastMessageAt: null` and `version: 1`. Both user and assistant messages count.
- **Offset pages** use the defaults shown above and in [Files](#files). Valid `offset` is 0–10,000 and `limit` is 1–100. Advance by the returned item count. Stop on a short page or at the offset bound. No page includes a total or `hasMore`. Refresh the first page after creates and deletes.
- **History** accepts `afterSequence >= 0` and `limit` 1–100. Only committed messages with a strictly greater sequence are returned. The response echoes the input cursor. After receiving sequences 1–50, request `?afterSequence=50&limit=50`. Use the last contiguous sequence per session when reconnecting. A full page can require one more request.
- **Search** requires 1–200 characters of nonblank text. Use `URLSearchParams` to encode it. The server trims and performs a case-insensitive literal substring match across the user's active message history. To open a hit, load its session and page to its sequence. There is no separate message-by-ID route.
- **Metadata** is a nullable JSON-encoded string. Parse defensively if matching a pending message by `requestId`. It can include `attachedFileIds` and assistant `ragPending` state. Leave clarification state to the server. `tokenCount` can be zero even for long answers.

### Example history response

For a session with one completed turn, a request with `afterSequence=1&limit=50` returns only the assistant reply. The next cursor is `2`. Notice the escaped JSON inside `metadataJson`.

```json
{
  "items": [
    {
      "id": "bb4eab63-7310-4159-a604-559df4bce7b8",
      "sessionId": "b109f797-0cd6-4013-aaae-f1b521e369a4",
      "role": "assistant",
      "content": "کدام موضوع؟",
      "sequence": 2,
      "tokenCount": 0,
      "metadataJson": "{\"requestId\":\"08b33b41-bd24-419c-8b97-df76e3633ad9\",\"attachedFileIds\":[],\"ragPending\":{\"userQuery\":\"این موضوع را توضیح بده\",\"clarificationHistory\":[],\"clarificationQuestion\":\"کدام موضوع؟\"}}",
      "createdAt": "2026-12-13T08:00:05+00:00"
    }
  ],
  "afterSequence": 1,
  "limit": 50
}
```

## Live chat

Use an ASP.NET Core SignalR client at `/hubs/chat`. This is the only public way to send a question. There is no REST send, standalone RAG ask, regenerate, edit-message or cancel-turn operation.

### Connect and subscribe

Use the current access JWT from an `accessTokenFactory`. SignalR normally handles `POST /hubs/chat/negotiate` and its transport requests. Negotiation and long polling require a bearer header. Only secure WebSocket and SSE connections to the exact hub path support `access_token` in the query. Let the library manage this and avoid logging connection URLs.

| Client invocation | Arguments in order | Behavior |
| --- | --- | --- |
| `JoinSession` | `sessionId: UUID` | Subscribe this connection to an owned session. Fetch history separately. |
| `LeaveSession` | `sessionId: UUID` | Stop receiving the session's events on this connection. |
| `SetTyping` | `sessionId: UUID, isTyping: boolean` | Broadcast typing status to joined connections, including the sender if joined. |
| `SendMessage` | One object as shown below | Checks ownership, joins the session and processes the turn. |

All four invocations complete without a result object. Register the following callbacks before connecting. Track state by session so a late event cannot update the wrong conversation.

| Server callback | Arguments in order | UI action |
| --- | --- | --- |
| `ReceiveMessageComplete` | `sessionId: string, message: ChatMessage` | Insert or update the committed message by ID. A user event confirms the outgoing bubble. An assistant event replaces the draft. |
| `ReceiveToken` | `sessionId: string, token: string` | An initial empty string starts the assistant draft. Append subsequent text exactly, including whitespace. |
| `ReceiveError` | `sessionId: string, error: string` | Mark the draft interrupted, show one error and reconcile history. |
| `TypingIndicator` | `sessionId: string, userId: string, isTyping: boolean` | Show or clear a transient indicator. This is a private session and other tabs can belong to the same user. |

### Send a turn

```json
{
  "sessionId": "b109f797-0cd6-4013-aaae-f1b521e369a4",
  "content": "این موضوع را توضیح بده",
  "attachedFileIds": [],
  "requestId": "08b33b41-bd24-419c-8b97-df76e3633ad9"
}
```

- Supply all four fields. Use an existing owned session and generate a fresh UUID per intended turn. Content must be nonblank, contain no NUL and fit the **4,000** JavaScript `string.length` limit for Python mode. A nonempty attachment list fails before the user message is written.
- The generic chat validator permits up to 32,000 UTF-16 units and 20 distinct nonzero file IDs. These upper bounds apply only where the configured provider supports them. The hub also caps the entire incoming frame at 64 KiB. There is no public capability-discovery endpoint.
- A successful turn normally produces a committed user message, an empty token, text chunks and a committed assistant message, in that order. A chunk can be the whole answer. Render content as text or sanitized Markdown. If the assistant asks for clarification, send the answer as another turn in the same session. The backend restores context.

### Browser example

This example uses `@microsoft/signalr` and assumes WebSockets are available through the gateway. It skips negotiation, so there is no transport fallback. Supply the token getter and UI callbacks from your app. The `sync` callback should merge REST history from the last contiguous sequence, deduplicate by ID and sort by sequence.

```ts
import { HubConnectionBuilder, HttpTransportType } from "@microsoft/signalr"

type ChatUI = {
  sync: (id: UUID) => Promise<void>
  complete: (id: UUID, message: ChatMessage) => void
  token: (id: UUID, text: string) => void
  error: (id: UUID, text: string) => void
  typing: (id: UUID, userId: UUID, active: boolean) => void
  offline: (reason?: unknown) => void
}

async function openChat(sessionId: UUID, getToken: () => Promise<string>, ui: ChatUI) {
  const hub = new HubConnectionBuilder()
    .withUrl(originUrl + "/hubs/chat", {
      accessTokenFactory: getToken,
      transport: HttpTransportType.WebSockets,
      skipNegotiation: true
    })
    .withAutomaticReconnect()
    .build()
  hub.on("ReceiveMessageComplete", ui.complete)
  hub.on("ReceiveToken", ui.token)
  hub.on("ReceiveError", ui.error)
  hub.on("TypingIndicator", ui.typing)
  async function subscribe() {
    await hub.invoke("JoinSession", sessionId)
    await ui.sync(sessionId)
  }
  hub.onreconnecting(ui.offline)
  hub.onclose(ui.offline)
  hub.onreconnected(() => { void subscribe().catch(ui.offline) })
  await hub.start()
  try { await subscribe() }
  catch (error) { await hub.stop(); throw error }
  return {
    send: (content: string, requestId: UUID) => hub.invoke("SendMessage", {
      sessionId, content, attachedFileIds: [], requestId
    }),
    typing: (active: boolean) => hub.invoke("SetTyping", sessionId, active),
    close: () => hub.stop()
  }
}
```

### Failure and reconnect behavior

1. Generate `requestId` with `crypto.randomUUID()` and keep it on the pending bubble. Disable duplicate sends until the invocation settles. The server runs one invocation per connection at a time and one generation per user across sessions. Generation has a two-minute deadline. An abandoned lock can last up to three minutes.
2. Catch rejected invocations as well as `ReceiveError`. Validation or ownership failures can reject the invocation alone. Typical messages include `Invalid request.`, `Session not found.` and `A turn is already processing or this request was already used.` These are human-readable errors without HTTP status codes. Avoid matching exact prose for control flow.
3. A generation failure can leave only the user message saved. A lost final event can also hide a saved assistant answer. Fetch history before offering a retry. A repeated request ID can be rejected and does not replay a stored answer. A deliberate new send with a new ID creates another user message.
4. The server closes the connection on authentication expiry. Reconnect with a fresh token, rejoin active sessions and sync history. Disable send while offline or resyncing. Handle initial connection failure and exhausted reconnects with a manual reconnect action. A disconnect can cancel generation. Leaving a group is a subscription change. It does not cancel generation.

## Files

All five operations require a bearer token. Access is private to the current user. Missing, deleted and other users’ files return `404`.

| Method and path | Input | Success | Common failures |
| --- | --- | --- | --- |
| `POST /api/files/upload` | Multipart form, one `file` part | `201 FileInfo`, usually `processing` | `400` invalid file or form, `409` interrupted upload, `413` too large, `415` wrong request media type |
| `GET /api/files` | `?offset=0&limit=50` | `200 Page<FileInfo>`, newest created first | `400` invalid pagination |
| `GET /api/files/{id}` | File ID | `200 FileInfo`, current status | `404` |
| `GET /api/files/{id}/download` | File ID | `200` original bytes as an attachment | `404`, `409` unavailable at current stage |
| `DELETE /api/files/{id}` | File ID | `204` empty. Hide immediately while storage cleanup runs. | `404` |

```ts
type FileStatus = "uploading" | "processing" | "extracted" | "ready" | "failed" | "deleted"
type FileInfo = {
  id: UUID, originalName: string, mimeType: string, sizeBytes: number,
  status: FileStatus, progress: number, chunkCount: number,
  errorCode: string | null, createdAt: Instant, version: number
}

async function upload(file: File, token: string): Promise<FileInfo> {
  const form = new FormData()
  form.append("file", file, file.name)
  return (await request("/api/files/upload", "POST", token, form)).json()
}

async function download(file: FileInfo, token: string) {
  const response = await request("/api/files/" + file.id + "/download", "GET", token)
  const url = URL.createObjectURL(await response.blob())
  const link = document.createElement("a")
  link.href = url
  link.download = file.originalName
  link.click()
  setTimeout(() => URL.revokeObjectURL(url), 60_000)
}
```

### Upload rules

Use a single `multipart/form-data` request per file. Let the browser set the boundary. Extra form fields and multiple parts are rejected. Size must be **1–52,428,800 bytes** (50 MiB maximum), with up to 64 KiB additional multipart overhead and a two-minute upload deadline. The trimmed filename must be 1–255 characters and exclude path separators, control characters and the names `.` and `..`.

| Extension | File part MIME type | Content |
| --- | --- | --- |
| `.pdf` | `application/pdf` | PDF with extractable text |
| `.docx` | `application/vnd.openxmlformats-officedocument.wordprocessingml.document` | Word Open XML document |
| `.txt` | `text/plain` | UTF-8 text |

The extension and MIME type must match. The backend also checks the bytes. A document that passes upload can still fail scanning or text extraction. Download with authenticated fetch and use `originalName` for the save dialog. The gateway does not expose `Content-Disposition` to cross-origin JavaScript.

### Status and polling

| `status` | `progress` | Download | Suggested display |
| --- | --- | --- | --- |
| `uploading` | 0 | No | Upload pending. Track browser transfer separately. |
| `processing` | 10 | No | Scanning or extracting. The worker may retry. |
| `extracted` | 80 | Yes | Text extracted. This is the normal stopping point in the supplied configuration. |
| `ready` | 100 | Yes | External indexing acknowledged. `chunkCount` is positive. |
| `failed` | Previous value | No | Show failure and offer delete or a new upload where appropriate. |
| `deleted` | Previous value | No | Internal state. Lists omit the file and lookups return `404`. |

There is no file status push event. Poll metadata while `uploading` or `processing`, for example every five seconds with backoff. For multiple uploads, refresh the list together. Pause when hidden, ignore stale versions and stop on deletion or failure. In the default deployment, stop at `extracted`. Waiting for `ready` can leave a spinner running forever. Even `ready` does not enable attachments in Python mode.

Use `status` to decide whether processing failed. A retrying file can already have an `errorCode`. Known codes include `UPLOAD_INTERRUPTED`, `SCAN_INFECTED`, `SCANNER_UNAVAILABLE`, `INVALID_CONTENT`, `PROCESSING_TIMEOUT`, `STORAGE_UNAVAILABLE` and `PROCESSING_RETRIES_EXHAUSTED`. Provide a fallback for unknown codes. There is no public reprocess endpoint.

## Errors and limits

Use the HTTP status first. Many failures return `application/problem+json`. Some authentication, transport and rate-limit responses can have an empty or non-JSON body. An illustrative validation response follows.

```json
{
  "status": 400,
  "title": "Invalid request",
  "errors": { "request": ["The request is invalid."] },
  "traceId": "ui-42",
  "correlationId": "ui-42"
}
```

`errors`, `traceId` and `correlationId` are optional. Validate forms locally because the service can return only a generic message. Capture the response `X-Correlation-ID` for support. A supplied ID must contain 1–64 ASCII letters, digits, periods, underscores or hyphens. The server generates a replacement when missing or invalid.

| Status | Frontend response |
| --- | --- |
| `400` | Check required fields, body format, supported values and query bounds. |
| `401` | Follow the endpoint-specific verification, refresh or protected-request flow. |
| `403` | Check access and the exact browser origin for hub requests. |
| `404` | Treat the resource as unavailable. Refresh the parent list. |
| `409` | Refetch the resource before trying again. A file may still be processing. |
| `413` / `415` | Check payload size or request content type. Auth JSON is capped at 16 KiB and Chat requests at 64 KiB. |
| `429` | Honor `Retry-After` in seconds when present. Otherwise back off and avoid repeated clicks. |
| `5xx` or network error | Preserve input, report temporary failure and retry safe reads with backoff. Reconcile state before repeating writes, SMS requests or chat turns. |

Gateway defaults are 10 requests per minute per IP per anonymous route and 60 per minute per authenticated user per gateway route. Endpoints under the same route share a budget. Services also enforce their own limits. File allows a burst of 60 per user and replenishes 30 per minute, with eight concurrent requests across the service. Debounce search and avoid tight polling.

## Other endpoints

### Operations and development

| Method and path | Availability and result |
| --- | --- |
| `GET /live` | Anonymous gateway process check. Normally `200` plain text. |
| `GET /ready` | Anonymous aggregate readiness for Auth, Chat and File. Expect `200` when healthy or `503` when unhealthy. Chat checks the Python runtime in Python mode. |
| `GET /swagger/index.html` | Development gateway UI for the three public specifications. |
| `GET /docs/auth/openapi.json` | Development Auth OpenAPI JSON. |
| `GET /docs/chat/openapi.json` | Development Chat REST OpenAPI JSON. SignalR is documented separately above. |
| `GET /docs/files/openapi.json` | Development File OpenAPI JSON excluding internal actions. |

Probes also exist on each deployed backend service. The Kubernetes public edge only routes `/api` and `/hubs/chat`. Do not depend on probes or docs during app startup. The gateway and corresponding services must run in Development for the specifications to load. Service-local Swagger uses `/swagger/v1/swagger.json` and File additionally provides `/swagger/public-v1/swagger.json`.

### Private File service

These two operations complete the backend inventory. The public gateway returns `404` for `/api/files/internal/**`. They require dedicated service identities and have no frontend action.

| Method and path | Service input | Success |
| --- | --- | --- |
| `GET /api/files/internal/{id}/extracted` | Scope `files.extract.read`, query `userId` (UUID) and `version` (positive extraction version) | `200 text/plain; charset=utf-8` extracted text. `409` if unavailable or version differs. |
| `POST /api/files/internal/{id}/ingested` | Scope `files.ingestion.ack`, acknowledgment JSON below | `204` empty. Duplicate or stale acknowledgments may be ignored. |

```ts
type FileIngestionAcknowledgment = {
  messageId: UUID, fileId: UUID, userId: UUID, version: number,
  extractedTextHash: string, chunkCount: number, correlationId: UUID,
  causationId: UUID | null, contractVersion: 1
}
```

`fileId` must match the path. The hash is 64 hexadecimal characters, `chunkCount` is 1–1,000,000 and `contractVersion` defaults to 1. The Python bridge runs inside the Chat workflow and provides no separate HTTP endpoints to the browser.

## Acceptance checks

- [ ] Verify a code with a leading zero. Check expired codes, resend limits and a failed SMS delivery.
- [ ] Change only the theme, reload and confirm that the name and avatar survive. Trigger two protected reads near expiry and verify a single refresh.
- [ ] Create and rename a session, send a Persian question and answer a clarification. Confirm each committed bubble appears once after reconnecting.
- [ ] Exercise a failed answer and a concurrent send from another tab. Keep the saved question and avoid duplicate turns.
- [ ] Load multiple history pages, open a search hit, delete the session and confirm its history disappears.
- [ ] Upload a valid file, check the processing state, download at `extracted` and delete it. Check empty, oversize and mismatched files. Confirm the composer still sends `[]`.
- [ ] Sign out and verify that a different account sees none of the previous user's cached content.

### Where to verify future changes

Paths are relative to `src/`. Check `CRA.ApiGateway/appsettings.json` and `CRA.ApiGateway/Program.cs` for routing. Each service's `Api/Controllers`, `Application/Contracts`, `Application/Validators` and `Tests/Api` define and exercise the HTTP contract. For live behavior see `CRA.ChatService/Api/Hubs`, `CRA.ChatService/Application/Commands/SendMessageCommandHandler.cs` and `CRA.ChatService/Infrastructure/Rag/PythonRagClient.cs`. Check `CRA.FileService/Domain/Entities/UploadedFile.cs` for state transitions and `docker/compose.yml` and `deploy/kubernetes/base/workloads.yaml` for deployment defaults.
