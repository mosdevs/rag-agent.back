# Auth service

Phase 1 implements passwordless Iranian mobile login in the existing `Api → Application → Domain` and `Infrastructure → Application/Domain` structure. PostgreSQL owns the `auth` schema; RabbitMQ receives versioned registration notifications from a durable outbox.

## Local configuration

Use the repository SDK at `.dotnet/dotnet` from the repository root (or an installed SDK accepted by `global.json`). Configuration follows normal ASP.NET Core environment-variable conventions. No SMS calls are made by the automated tests.

| Variable | Meaning |
| --- | --- |
| `ConnectionStrings__AuthDatabase` | PostgreSQL connection string for the Auth-owned database/schema |
| `SMS_IR_API_KEY` | sms.ir API key, supplied through local secret storage |
| `SMS_IR_TEMPLATE_ID` | sms.ir verification template; the supplied template is `136721` |
| `SMS_IR_BASE_URL` | `https://api.sms.ir` |
| `Auth__Sms__CodeParameterName` | Template parameter name, default `CODE`; must match the configured sms.ir template |
| `Auth__Jwt__Issuer` / `Auth__Jwt__Audience` | Required issuer and service audience |
| `Auth__Jwt__KeyId` / `Auth__Jwt__PrivateKeyPem` | Active RSA key identifier and PEM private key, at least 2048 bits |
| `Auth__Jwt__PublicKeyPem` | Optional corresponding public PEM; derived from the private key when omitted |
| `Auth__Jwt__PreviousPublicKeys__<kid>` | Previous public keys accepted during signing-key rotation |
| `Auth__Secrets__PhoneHashKey` / `Auth__Secrets__OtpHashKey` | Independent base64 secrets, each at least 32 random bytes |
| `RabbitMq__Host` / `RabbitMq__Username` / `RabbitMq__Password` | Broker connection credentials |
| `AllowedHosts` | Explicit allowed host names; default `localhost` |

The ignored `Api/.env.local` holds the supplied SMS credentials and generated development signing/hash keys on this workstation. It is shell configuration, loaded explicitly; ASP.NET Core does not automatically read dotenv files. Do not commit this file. From the repository root:

```bash
source src/CRA.AuthService/Api/.env.local
export ConnectionStrings__AuthDatabase='Host=localhost;Database=cra_auth;Username=cra;Password=<local-password>'
export RabbitMq__Username='<local-user>'
export RabbitMq__Password='<local-password>'
.dotnet/dotnet run --project src/CRA.AuthService/Api
```

Startup validates required secrets and key consistency. Apply migrations separately before starting the service; application replicas never migrate automatically:

```bash
# With dotnet-ef 9.0.3 installed and the repository SDK on PATH:
dotnet ef database update --project src/CRA.AuthService/Infrastructure
dotnet ef migrations script --idempotent --project src/CRA.AuthService/Infrastructure
```

`AuthDbContextFactory` reads `ConnectionStrings__AuthDatabase` for tooling. Review generated SQL before applying it to shared environments. Run behind HTTPS. IP limits use the direct peer address; a future gateway must configure trusted proxies explicitly before forwarded addresses are accepted.

## HTTP contract

| Method/path | Request | Result |
| --- | --- | --- |
| `POST /api/auth/otp/send` | `{ "phoneNumber": "09123456789" }` | `202`, independent of whether the user already exists |
| `POST /api/auth/otp/verify` | `{ "phoneNumber": "09123456789", "code": "123456" }` | Access token, refresh token, both expirations, and user profile |
| `POST /api/auth/refresh` | `{ "refreshToken": "<credential>" }` | New credentials; works after access expiry |
| `GET /api/auth/profile` | Bearer access JWT | Current subject's profile |
| `PUT /api/auth/profile` | Bearer JWT and `{ "fullName": "...", "avatarUrl": null, "locale": "fa", "theme": "dark" }` | Updated current subject's profile |

Development OpenAPI is available at `/swagger`. `/live` checks the process; `/ready` checks Auth PostgreSQL. Expected failures use sanitized ProblemDetails; credentials and profiles are not cached or written to request logs.

Phones accept `09`, `+98`, or `0098`, Persian/Arabic digits, and common separators, then normalize to E.164. Profiles default to `fa`/`dark`; locales are `fa|en`, themes `light|dark|system`. Names allow 200 characters; avatars must use HTTPS. Optional names/avatars can be cleared.

## Security and delivery

OTP challenges expire after five minutes, allow five verification attempts, and succeed once. PostgreSQL advisory locks coordinate the exact rolling limits of three sends/minute and ten/hour per normalized phone across replicas. Failed sends count toward limits and never activate a challenge. Resending replaces the prior challenge; delayed SMS responses cannot activate another challenge. Additional bounded IP limits and a global concurrency cap protect the API; IP limits apply per instance.

RS256 access tokens last 15 minutes with a 30-second validation skew. Refresh credentials contain 256 random bits and are stored only as SHA256 hashes. Refresh rotation serializes each family; any reuse, including a concurrent losing request, durably revokes that family. Separately issued login families remain valid. Access tokens already issued retain their remaining 15-minute lifetime.

User creation, the initial refresh token, and `UserRegisteredV1` are one PostgreSQL transaction. The outbox dispatches to topic exchange `cra.events` with routing key `auth.user.registered`; retries preserve payload message identity. Delivery is at least once: consumers must deduplicate by `MessageId`. Broker outages do not lose registration events. Events carry identity, version, timestamp, correlation, and causation, with no phone/name payload.

Retain old JWT public keys until issued access tokens have expired. Treat phone/OTP HMAC keys as stable database lookup material: changing them requires an explicit data/key migration. Raw phone numbers remain private Auth data; the keyed lookup is not a claim that the stored profile is anonymous. Purging expired challenges, old send reservations for inactive phones, refresh history, and dispatched outbox rows needs an operational retention policy; preserve token replay history for each family's usable lifetime.

## Verification

The Auth xUnit project includes domain/handler tests, mocked sms.ir wire-contract and JWT checks, real PostgreSQL migration/locking/outbox tests, and a WebApplicationFactory API suite. By default it starts disposable PostgreSQL containers. When Docker is unavailable, point it at a disposable local PostgreSQL server; the account must be able to create/drop test databases:

```bash
export AUTH_TEST_DATABASE='Host=localhost;Port=55432;Database=cra_auth_api_tests;Username=<test-user>'
dotnet test src/CRA.AuthService/Tests/CRA.AuthService.Tests.csproj
```

The named API test database must exist and be disposable. Persistence tests create and remove a separate randomly named database. Tests never send paid SMS. Live sms.ir delivery and RabbitMQ delivery require separate configured smoke tests.
