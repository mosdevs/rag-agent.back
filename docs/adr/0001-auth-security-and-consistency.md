# ADR 0001: Auth identity, credentials, and durable registration events

- Status: Accepted for Phase 1 implementation
- Date: 2026-12-12

## Context

The architecture outlines an Iranian mobile passwordless Auth bounded context, RS256 access tokens, refresh rotation, and registration events. Its illustrative SHA256 phone lookup and raw-phone event payload conflict with `CLAUDE.md` privacy requirements. Multiple replicas must enforce OTP limits and prevent refresh replay without treating PostgreSQL and RabbitMQ as one transaction.

## Decisions

1. Auth alone owns PostgreSQL's `auth` schema, including users, refresh credentials, OTP challenges/send reservations, and an outbox. No other service reads its tables. Migrations are applied by an explicit deployment/operator command.
2. Iranian phone numbers normalize to E.164 before lookup, rate limiting, or SMS delivery. `PhoneHash` is HMAC-SHA256 with a stable private lookup key, superseding the illustrative unkeyed hash. The required raw phone remains private Auth profile data. A separate private key hashes OTPs together with phone lookup and challenge identity.
3. PostgreSQL transaction-scoped advisory locks coordinate exact rolling per-phone OTP limits (3/minute, 10/hour), latest-challenge replacement, and single-use verification across replicas. Reservations count failed SMS attempts. Challenges expire after five minutes with five verification attempts. SMS HTTP calls run after the reservation transaction commits; only successful delivery activates the exact reserved challenge. Timeouts are not retried automatically.
4. Access JWTs use RS256, a 15-minute lifetime, issuer/audience/algorithm/signature/expiry checks, and 30-second skew. JWT subjects are nonempty UUIDs. Profile identity comes exclusively from this validated subject. Public OTP and refresh routes allow anonymous requests; refresh authenticates its own credential.
5. Refresh credentials contain 256 random bits and are stored as SHA256 hashes, expiring after 30 days. Each login creates an independent family. Rotation holds a family lock; replay or concurrent losing reuse commits revocation of all active family members before rejecting authentication. Already-issued access JWTs remain valid until expiry.
6. User creation, initial refresh state, and a versioned registration notification commit atomically in PostgreSQL. A worker retries pending outbox messages with bounded batches, publishing deadlines, and bounded exponential backoff. Broker delivery is at least once: stable payload/transport message IDs support consumer deduplication. Publish to topic exchange `cra.events`, routing key `auth.user.registered`.
7. `UserRegisteredV1` contains UUID identity, version, occurrence time, correlation, and causation; omit phone numbers and names. Domain events and integration contracts are separate types. No consumers are deployed in this phase; consumers must honor the versioned contract and deduplicate message identity.
8. Signing keys have `kid` identifiers and an optional previous-public-key ring. Phone/OTP keys require an explicit data migration to rotate. Private keys, API keys, OTPs, refresh credentials, profile content, SQL text, and exception bodies are excluded from application telemetry.
9. Auth API adds bounded per-instance peer-IP send/verify/refresh limits and a global concurrency cap. Forwarded headers are not trusted until a known proxy topology is configured. Per-phone limits remain distributed independently of those local safeguards.

## Consequences and verification

The Auth public profile DTO uses microsecond timestamp precision so the immediate login response matches a later PostgreSQL profile read.

- Login remains available during a broker outage; notifications stay pending for replay. Consumers must tolerate redelivery, including a crash after broker acknowledgment but before the outbox commit.
- Expired OTP/send records, token replay history, and dispatched outbox rows require an operational purge policy. No retention duration or organization tenancy decision is introduced by this phase.
- Malformed outbox payloads indicate database corruption or incompatible manual edits. The worker retains and retries them instead of silently discarding registration events. Operators must inspect and repair/quarantine the affected row while preserving its identity before resuming delivery; no administrative repair endpoint is exposed.
- PostgreSQL integration tests cover generated-migration/model parity, unique phone lookup, concurrent first login, OTP expiry/attempt limits/send limits, concurrent OTP use, refresh races, independent families, and outbox failure/retry identity. API tests exercise real middleware/controllers/PostgreSQL with mocked SMS delivery. Live paid SMS and live RabbitMQ delivery are separate operational smoke tests.
