#!/bin/sh
set -eu
# The ignored directory protects readable container secret files.
repo_root=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
secret_dir=${CRA_SECRET_DIRECTORY:-$repo_root/src/.docker/secrets}
case "$secret_dir" in /*) ;; *) echo "CRA_SECRET_DIRECTORY must be an absolute path." >&2; exit 1 ;; esac
[ ! -e "$secret_dir" ] || { echo "Secret directory already exists; preserve existing keys." >&2; exit 1; }
command -v openssl >/dev/null
umask 077
mkdir -p "$secret_dir"
chmod 700 "$secret_dir"
for name in postgres_admin_password auth_db_password chat_db_password files_db_password mongo_admin_password chat_mongo_password file_mongo_password rabbitmq_password redis_password gateway_tls_password; do
    openssl rand -hex 32 > "$secret_dir/$name"
done
openssl rand -base64 48 > "$secret_dir/mongo_replica_key"
openssl rand -base64 32 > "$secret_dir/phone_hash_key"
openssl rand -base64 32 > "$secret_dir/otp_hash_key"
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out "$secret_dir/auth_signing_key" 2>/dev/null
openssl pkey -in "$secret_dir/auth_signing_key" -pubout -out "$secret_dir/auth_public_key" 2>/dev/null
openssl req -x509 -newkey rsa:3072 -nodes -days 30 -subj /CN=localhost \
    -addext 'subjectAltName=DNS:localhost,IP:127.0.0.1' \
    -keyout "$secret_dir/gateway_tls_key" -out "$secret_dir/gateway_tls_cert" 2>/dev/null
openssl pkcs12 -export -inkey "$secret_dir/gateway_tls_key" -in "$secret_dir/gateway_tls_cert" \
    -out "$secret_dir/gateway_tls.pfx" -passout "file:$secret_dir/gateway_tls_password"
printf '%s\n' 'replace-with-authorized-sms-ir-api-key' > "$secret_dir/sms_api_key"
# Compose file-backed secrets retain host ownership; 0444 is needed by the non-root app UID.
# Their containing host directory remains 0700 and Docker mounts only the declared individual files.
chmod 444 "$secret_dir"/*
echo "Created local secrets. Replace sms_api_key before requesting an OTP. Use gateway_tls_cert to verify localhost HTTPS."
