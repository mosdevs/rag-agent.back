# Backend acceptance tests

This suite hosts the actual Auth, Chat and File entry points and uses their HTTP contracts, real JWT validation, MongoDB transactions/GridFS, PostgreSQL migrations, isolated extraction worker, durable File outbox HTTP adapter and Chat SSE parser. It adds cross-service coverage to the service-owned unit, persistence and contract suites.

Run from src/ with the pinned SDK:

~~~sh
../.dotnet/dotnet test CRA.IntegrationTests/CRA.IntegrationTests.csproj --logger 'trx;LogFileName=acceptance.trx'
~~~

By default the fixture starts disposable PostgreSQL and MongoDB replica-set containers. When Docker is unavailable, set CRA_TEST_POSTGRES to a PostgreSQL connection string whose account can create and drop disposable databases, and CRA_TEST_MONGO to a MongoDB replica-set URI. AUTH_TEST_DATABASE and CHAT_TEST_MONGO are compatible fallbacks. The fixture always creates unique isolated service databases and deletes only those databases during cleanup. Never point the suite at production infrastructure.

The three scenarios establish:

- New registration, subsequent OTP login, refresh, acceptance of Auth-issued tokens by Chat, Persian SignalR streaming, ordered durable history and request deduplication after reconnect.
- Auth-issued tokens accepted by File, quarantine, owner isolation, real TXT extraction, versioned content-reference HTTP delivery, service-only extraction fetch/hash verification, acknowledgment before Ready, attachment forwarding and persisted SSE answer, foreign attachment rejection, and deletion propagation.
- A truncated external event stream cannot commit a partial assistant message, including after reconnect.

SMS and antivirus responses are controlled test dependencies. Broker hosted services are disabled; the File dispatcher is invoked explicitly, with non-RAG broker notifications treated as successful no-ops. A loopback HTTP contract peer validates JWTs and ownership and echoes accepted fixture text. The peer is not the external Python implementation, an index or a model. These tests do not establish live SMS, ClamAV, RabbitMQ, Gateway/TLS deployment, Python retrieval quality, GPU behavior or full-stack acceptance. Live broker tracing and external indexing remain operational gates.
