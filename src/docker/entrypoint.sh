#!/bin/sh
set -eu
# Explicit secret mappings keep private keys out of the Compose model and image layers.
load_secret() {
    [ -r "$2" ] || { echo "A required service secret is missing." >&2; exit 1; }
    export "$1=$(cat "$2")"
}
configure_jwt() {
    export "${1}__Jwt__Issuer=${JWT_ISSUER:?}"
    export "${1}__Jwt__Audience=${JWT_AUDIENCE:?}"
    export "${1}__Jwt__KeyId=${JWT_KEY_ID:?}"
}
case "$CRA_SERVICE" in
    AuthService)
        configure_jwt Auth
        load_secret Auth__Jwt__PrivateKeyPem /run/secrets/auth_signing_key
        load_secret Auth__Secrets__PhoneHashKey /run/secrets/phone_hash_key
        load_secret Auth__Secrets__OtpHashKey /run/secrets/otp_hash_key
        load_secret Auth__Sms__ApiKey /run/secrets/sms_api_key
        load_secret password /run/secrets/auth_db_password
        export ConnectionStrings__AuthDatabase="Host=postgres;Database=cra_auth;Username=cra_auth;Password=$password"
        assembly=CRA.AuthService.Api.dll
        ;;
    ChatService)
        configure_jwt Chat
        load_secret Chat__Jwt__PublicKeyPem /run/secrets/auth_public_key
        load_secret password /run/secrets/chat_db_password
        export ConnectionStrings__ChatDatabase="Host=postgres;Database=cra_chat;Username=cra_chat;Password=$password"
        load_secret password /run/secrets/chat_mongo_password
        export ChatMongo__ConnectionString="mongodb://cra_chat:$password@mongodb:27017/cra_chat?authSource=cra_chat&replicaSet=rs0"
        assembly=CRA.ChatService.Api.dll
        ;;
    FileService)
        configure_jwt File
        load_secret File__Jwt__PublicKeyPem /run/secrets/auth_public_key
        # Optional external-RAG integration is enabled only through an explicit override.
        if [ -e /run/secrets/rag_service_token ]; then
            load_secret File__Rag__ServiceToken /run/secrets/rag_service_token
        fi
        if [ -e /run/secrets/file_ingestion_public_key ]; then
            load_secret File__IngestionJwt__PublicKeyPem /run/secrets/file_ingestion_public_key
        fi
        load_secret password /run/secrets/files_db_password
        export ConnectionStrings__FileDatabase="Host=postgres;Database=cra_files;Username=cra_files;Password=$password"
        load_secret password /run/secrets/file_mongo_password
        export FileStorage__ConnectionString="mongodb://cra_files:$password@mongodb:27017/cra_files?authSource=cra_files&replicaSet=rs0"
        assembly=CRA.FileService.Api.dll
        ;;
    ApiGateway)
        configure_jwt Gateway
        load_secret Gateway__Jwt__PublicKeyPem /run/secrets/auth_public_key
        load_secret Kestrel__Certificates__Default__Password /run/secrets/gateway_tls_password
        assembly=CRA.ApiGateway.dll
        ;;
    *) echo "Unsupported service." >&2; exit 1 ;;
esac
if [ "$CRA_SERVICE" != ApiGateway ]; then
    load_secret RabbitMq__Password /run/secrets/rabbitmq_password
fi
unset password
exec dotnet "$assembly" "$@"
