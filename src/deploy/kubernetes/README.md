# Kubernetes reference deployment

These manifests describe the .NET backend as a reference Kubernetes target. They do not select a cloud/provider or install a Kubernetes distribution. Staging and production namespaces are isolated; the environments share no credentials. Replace all example domains, IP ranges, image names, GatewayClass, secret-store, and egress proxy references from approved environment configuration before applying anything.

## Scope and dependency ownership

Kustomize deploys YARP Gateway, Auth, Chat, and File. The separate Python project at `/home/mos/Desktop/rag/` owns the intended RAG engine, but its current `main.py` is a CLI that calls `input()` and runs `stream_turn` in-process. It has no HTTP server, JWT validation, File client/callback, Dockerfile, dependency lock/manifest, or deployment resources. This repository does not package or deploy that Python project. Therefore its image, HTTPS API, authentication, private upload handling, index/model storage, and provider acceptance are outstanding external work. The configured RAG upstream and private File listener below are future integration contracts; they do not make the current CLI reachable. There is deliberately no RAG scaffold Deployment, GPU request, search index, or model server here. Gateway readiness continues to fail until a real authenticated HTTP RAG service is separately implemented and deployed at the configured HTTPS destination.

A separate private Gateway API route to File is included as a future integration contract and exposes only `/api/files/internal/*` for authenticated extraction fetch and acknowledgment. If these manifests are applied, the route is attached to the `cra-internal` GatewayClass; keep that Gateway restricted to the approved private/VPN network and do not direct Python traffic to it until a separately reviewed HTTP adapter implements the File V1 fetch/acknowledgment/deletion contract. The current CLI cannot call it. This route does not enable File's outbound HTTP delivery, which also stays disabled until that complete contract is implemented.

PostgreSQL databases/schemas, MongoDB, RabbitMQ, ClamAV, the external RAG service, the Gateway API controller, External Secrets Operator, secret provider, OTLP collector, and the narrow SMS egress proxy are existing private infrastructure. Provision, back up, upgrade, monitor, and rotate them using their own service owners' runbooks. These files create no data services, provider accounts, credentials, or cluster controllers.

## Render and deploy

Use current kubectl (Kustomize included):

    kubectl kustomize deploy/kubernetes/overlays/staging
    kubectl kustomize deploy/kubernetes/overlays/production

Review the rendered output and run it through the destination cluster's policy/admission checks. The staging overlay reduces initial/HPA replica counts for cost; production app images must be immutable image digests supplied by CI. The unpublished images and example.invalid values are intentional blockers, not deployable defaults. Pin every image to a verified release digest. Apply staging and production through the release workflow and environment approval; production must receive the same promoted digest that passed staging.

The repository release script applies the namespace, restrictive policy and ExternalSecrets first, waits for every ExternalSecret to report Ready, runs the three SQL migration jobs serially, then applies services, HPA/PDB and workloads and waits for rollout. Do not start app replicas ahead of reviewed migrations. The jobs are under jobs/ because deployment automation must run each job once per release and check its exit status. Delete/replace an already-completed Job before reusing its fixed name. Use the CI script for orchestration instead of applying all YAML blindly.

Every release needs reviewed, separate per-service database credentials and an audited database backup. Migration identities require their service schema's DDL rights for that job; runtime identities use only their existing least-privilege service grants. Each runtime ConnectionStrings__*Database value must set PostgreSQL SSL Mode=VerifyFull;Root Certificate=/run/trust/ca-bundle.crt; Chat/File MongoDB URIs must enable TLS and validate certificates. Migration jobs use PostgreSQL TLS verify-full, PGSSLROOTCERT=/run/trust/ca-bundle.crt, and the infrastructure-provided DNS name plus a CA-valid certificate. The migration image applies the reviewed idempotent SQL and serializes concurrent migration runners with an advisory lock. Migration application still needs the ordinary operator backup/change policy.

The repository SDK is pinned to .NET 10 RC2 and the runtime Docker base is also prerelease. This is an explicit production release blocker: an environment may run only images promoted from a reviewed, supported, security-serviced .NET release. Do not deploy current prerelease images to production. A release must first change the repository SDK/runtime pins coherently, rebuild, verify and publish images. The production template does not resolve that framework lifecycle decision.

## Hostnames, certificates, and HTTPS

The edge uses Gateway API Gateway/HTTPRoute/BackendTLSPolicy, not the retired community ingress-nginx controller. The cluster operator supplies an approved, conformant Gateway API controller and GatewayClasses named cra-approved and cra-internal. The latter must be restricted to private/VPN connectivity and have no public address. The operator also confirms support for BackendTLSPolicy, TLS upstream verification, WebSockets, streaming flush, long-lived connections, and access-log query redaction. Verify the actual deployed controller's service/pod labels and source addresses before opening policy. Gateway API CRDs and controller are prerequisites and intentionally not installed by these manifests.

Public TLS terminates at the edge; the edge verifies HTTPS from Gateway, and Gateway uses HTTPS to each .NET service. Each application certificate must have a complete chain and matching DNS SAN:

| Secret | TLS DNS SAN |
| --- | --- |
| cra-public-tls | Replace api.example.invalid with the public API hostname |
| cra-gateway-tls | gateway.internal.example.invalid (also the BackendTLSPolicy hostname) |
| cra-auth-tls | auth-service |
| cra-chat-tls | chat-service |
| cra-file-tls | file-service |
| cra-private-rag-tls | Replace files.internal.example.invalid with the private File API hostname |

Every TLS Secret contains tls.crt and tls.key. cra-backend-ca must contain the correct public ca.crt that issued the internal certificates. cra-trust-bundle is a provider-managed Secret containing ca-bundle.crt in PEM form, with the required internal and public roots. It lets .NET validate backend/RAG/collector certificates and libpq verify the exact managed PostgreSQL DNS identity. Private keys and CA bundles must never be committed.

The internal TLS Gateway hostname is used by the controller to verify its backend connection; it does not change the public Host header. Configure the Gateway Deployment's AllowedHosts, Gateway__AllowedOrigins__0, Chat/File allowed origins, HTTPRoute hostname, public certificate, and external RAG URL for the actual sites. Preserve exact HTTPS origins including scheme and port; no wildcard origins are allowed. The external RAG value must point to a separately deployed HTTP service that implements the Chat `/api/rag/ask` SSE contract and independently validates caller JWTs; the current Python CLI cannot satisfy it.

HTTP port 8080 serves only private /live and /ready probes. It is not in a Service or public route. Application traffic uses HTTPS 8443. The public route exposes /api/* and /hubs/chat/*; the reference private route exposes only `/api/files/internal/*` on the private File hostname directly to File. It uses a separate GatewayClass and TLS certificate. Keep this hostname on private DNS and the Gateway on the approved private/VPN network. A future Python adapter can use it after implementing the reviewed contract and supplying its own approved root CA. The File service still requires its dedicated ingestion JWT, allowed subject and scope; private network placement is not the authorization check. Configure the File app's allowed host to the same private hostname. Do not use the public Gateway for this route: its explicit deny is intentional.

The readiness endpoints retain their real dependency checks: Auth/PostgreSQL, Chat/MongoDB + PostgreSQL migrations, File/PostgreSQL + MongoDB, and Gateway/all configured destinations including the external Python RAG endpoint. A red dependency should keep the workload unready; do not add a readiness bypass or point it at unused .NET RAG code.

Api__TrustedProxies__0 is intentionally not set to a broad subnet. Only configure exact, stable ingress source IPs after the controller's actual forwarding behavior and source addresses are verified. Until then the gateway sees the edge peer for its per-IP limiter (all proxied users may share that limit bucket). Never trust arbitrary X-Forwarded-* values. Ensure the controller preserves the intended HTTP method/body/Authorization headers and redacts access-token query strings and other sensitive query parameters from every access log.

## Secrets and external store

The reference expects External Secrets Operator CRDs external-secrets.io/v1 and an approved, pre-provisioned ClusterSecretStore named cra-approved-store. Each ExternalSecret reads a flattened secret entry at cra/{staging|production}/<key> and creates the same-named namespaced Kubernetes Secret. The overlay already sets these prefixes. Provider authorization must be least-privilege and confined to the relevant namespace/environment. Staging and production should use separate remote secret paths or accounts.

Remote secret entries must contain these keys:

| Target | Required keys |
| --- | --- |
| cra-auth-config | ConnectionStrings__AuthDatabase, Auth__Jwt__Issuer, Auth__Jwt__Audience, Auth__Jwt__KeyId, Auth__Jwt__PrivateKeyPem, Auth__Jwt__PublicKeyPem, Auth__Secrets__PhoneHashKey, Auth__Secrets__OtpHashKey, Auth__Sms__ApiKey, Auth__Sms__TemplateId, RabbitMq__Host, RabbitMq__Username, RabbitMq__Password |
| cra-chat-config | ConnectionStrings__ChatDatabase, ChatMongo__ConnectionString, ChatMongo__DatabaseName, Chat__Jwt__Issuer, Chat__Jwt__Audience, Chat__Jwt__KeyId, Chat__Jwt__PublicKeyPem, RabbitMq__Host, RabbitMq__Username, RabbitMq__Password |
| cra-file-config | ConnectionStrings__FileDatabase, FileStorage__ConnectionString, FileStorage__DatabaseName, FileStorage__BucketName, File__Jwt__Issuer, File__Jwt__Audience, File__Jwt__KeyId, File__Jwt__PublicKeyPem, File__IngestionJwt__Issuer, File__IngestionJwt__Audience, File__IngestionJwt__KeyId, File__IngestionJwt__PublicKeyPem, File__IngestionJwt__AllowedSubjects__0, RabbitMq__Host, RabbitMq__Username, RabbitMq__Password |
| cra-gateway-config | Gateway__Jwt__Issuer, Gateway__Jwt__Audience, Gateway__Jwt__KeyId, Gateway__Jwt__PublicKeyPem, Gateway__RateLimiting__PermitLimit, Gateway__RateLimiting__AnonymousPermitLimit, Gateway__RateLimiting__WindowSeconds |
| cra-{auth,chat,file,gateway}-tls | tls.crt, tls.key |
| cra-private-rag-tls | tls.crt, tls.key |
| cra-trust-bundle | ca-bundle.crt |
| cra-observability-config | OTEL_EXPORTER_OTLP_HEADERS with an encoded Authorization: Bearer token for the collector |
| cra-{auth,chat,file}-migration | PGHOST, PGDATABASE, PGUSER, PGPASSWORD |
| cra-public-tls | tls.crt, tls.key |

The dedicated app-config secrets above contain only that service's credential and validated JWT settings. Do not put Auth private signing or hash keys in Chat, File, or Gateway. File ingestion JWT trust is independently issued, scoped and subject-restricted; if the external integration is not active, keep File ingestion disabled and do not set these keys. Gateway JWT PreviousPublicKeys may be supplied as individual double-underscore environment variables during the documented overlap. Auth, Chat, and File can use prior verification keys similarly. Rotation and overlap follow each runbook.

## Network controls and egress

The policies start with ingress/egress deny. They allow the public Gateway API controller only into Gateway; the separate private controller only into File on HTTPS; Gateway only into Auth/Chat/File; public ingress paths only through the public edge; and each service only to its own stores, private broker, File's private ClamAV, DNS, the approved collector, and necessary authenticated RAG/SMS egress. A future Python adapter would reach only the two service-authenticated internal File paths through the private listener; it receives no general File-service network exception.

Kubernetes NetworkPolicy cannot select an external DNS hostname. 192.0.2.10/32, .20/32, .30/32, .40/32 are RFC 5737 documentation-only placeholders for PostgreSQL, MongoDB, RabbitMQ, and external RAG/edge egress. They intentionally make the policy fail closed until a deployment operator patches them to stable, dedicated approved service addresses and renders/reviews the final policies. Do not replace them with 0.0.0.0/0. For cloud-managed services with changing addresses, configure private endpoints/service endpoints or a narrowly scoped authenticated egress proxy and adjust both application addresses and policies. RAG HTTPS must use its externally issued DNS name and trusted certificate; the policy pins its resolved egress addresses until the reviewed DNS/egress design is configured. SMS traffic must use the explicit sms-egress-proxy over TCP 3128; it must allow only api.sms.ir:443, validate upstream TLS, require authentication, and not log request bodies or credentials. HTTPS_PROXY is an explicit runtime dependency for that proxy.

The checked-in RabbitMQ setup configures host/vhost and username/password; its RabbitMqOptions.Port is not passed to the MassTransit host builder, so the application client uses the AMQP default TCP 5672. The 192.0.2.30/32 rule is fail-closed until replaced with the private broker address. Allow direct 5672 only to an approved private network whose transport encryption is enforced independently. As a proxy option, the policy also allows only the named infrastructure/rabbitmq-tls-proxy pod on TCP 5672. That proxy must enforce encrypted transport on both hops (for example, pod-to-proxy mesh mTLS and proxy-to-broker verified TLS); the application itself does not provide AMQP TLS settings, and an ordinary plaintext in-cluster proxy hop is insufficient. The broker must never be public. PostgreSQL must use certificate-verified TLS. MongoDB connection strings must also enable TLS and validate the service DNS certificate. ClamAV is private and accepts connections from File only; its protocol is not a substitute for network access control.

The selector kube-system / k8s-app=kube-dns assumes standard CoreDNS labels. Match the actual cluster DNS labels or add the cluster-specific DNS policy before applying. Similar operator-defined telemetry/collector, infrastructure/clamav, infrastructure/sms-egress-proxy, and cra-edge/approved-gateway-controller / approved-private-gateway-controller selectors must be patched to the actual service ownership labels and namespaces. Validate NetworkPolicy behavior in the selected CNI; Kubernetes permits NetworkPolicy implementations with differing enforcement capabilities. Network policy alone does not prove encrypted transport or upstream authentication.

## Rollouts, storage, and operations

Chat is pinned to one replica and Recreate strategy because the current SignalR connection manager is in-process and there is no verified backplane. This gives a short connection interruption during deployment, bounded by the actual .NET graceful-shutdown implementation and client reconnect behavior. Do not scale Chat or use overlapping rolling update until the Redis backplane/connection topology is implemented and acceptance-tested. Production PDBs protect one ready replica per workload. Staging intentionally sets PDB minAvailable to zero because each Deployment starts with one replica and staging accepts node-drain interruption; its PDB does not promise availability.

Auth, File, and Gateway have CPU HPAs and multiple replicas. Check cluster Metrics Server and capacity thresholds before rollout. Resource requests are initial scheduling budgets, not measured load recommendations. File receives a private size-limited /tmp emptyDir (1 GiB) and bounded ephemeral storage so streamed uploads and isolated extraction child processes work with the read-only root filesystem. The child receives no service credentials. Size the node ephemeral-storage and pod memory capacity against the configured 50 MiB upload, archive expansion, extraction child limits, and expected concurrent requests.

Readiness probes depend on stores and require SQL migrations to be applied. Liveness checks process only. A storage outage removes a pod from service without repeatedly restarting it. The Gateway /ready also probes external RAG, so monitor its unready reasons with the existing external provider rather than installing a placeholder.

terminationGracePeriodSeconds 180 gives the orchestrator a window to signal shutdown and honor the Chat generation/lease; it does not extend .NET's own hosted-service shutdown timeout. Long-running streams can be cancelled at shutdown and clients must recover committed history/request IDs per the Chat runbook. The HTTPRoute leaves request timeout disabled for WebSocket and SSE streams; the selected edge still needs reviewed idle timeout, maximum connection duration, drain, and flush settings compatible with two-minute generation and reconnects.

Prometheus/Grafana/Tempo/Collector remain a separate private monitoring overlay described under src/docker/monitoring. This K8s reference expects an HTTPS OTLP Collector in the telemetry namespace, verifies its server certificate, and sends its bearer credential from cra-observability-config. It does not install or expose a monitoring dashboard. Rotate this token and restart the deployments to load a refreshed credential. OTLP observations must retain existing sanitization and low-cardinality label rules. Monitoring is unavailable until OTEL_EXPORTER_OTLP_ENDPOINT, DNS, certificate trust, token, and NetworkPolicy selectors match the actual collector.

Kubernetes updates mounted Secret volumes eventually, but environment variables populated from ExternalSecret targets are read at process start, and Kestrel loads its certificate at startup. After rotating any application config, TLS, trust, or collector Secret, wait for External Secrets Operator to report Ready with the new version and explicitly roll out the affected Deployments. Verify the new certificate/credential before removing the previous key/certificate from the issuer.

This plan does not decide multi-tenancy, data retention, scale targets, notification receivers, managed-database vendors, or Python/model acceptance. Use the operations and individual service runbooks for backups, migration rollback limits, recovery, key rotation, telemetry, and real-provider checks.
