#!/bin/sh
set -eu
# Compose mounts a password file; Kubernetes supplies the same dedicated
# migration credential through its Secret. All other libpq PG* settings (TLS,
# host, database and user) remain operator-owned. Never prompt in a release job.
if [ -z "${PGPASSWORD:-}" ]; then
    password_file=${PGPASSWORD_FILE:-/run/secrets/database_password}
    [ -r "$password_file" ] || { echo "A required migration credential is missing." >&2; exit 1; }
    PGPASSWORD=$(cat "$password_file")
    export PGPASSWORD
fi
# Every -c/-f runs in this one session. The session lock survives the EF script's
# transactions and is released on process failure, preventing concurrent jobs
# from both observing a pending migration. Bound time spent waiting for locks.
exec psql --no-psqlrc --no-password --set ON_ERROR_STOP=1 \
    --command "SET lock_timeout TO '60s'; SELECT pg_advisory_lock(1129464141);" \
    --file /migrations/migration.sql \
    --command 'SELECT pg_advisory_unlock(1129464141);'
