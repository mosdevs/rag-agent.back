#!/bin/sh
set -eu
# psql variables safely quote secret values. Database owners cannot access other service databases.
for service in auth chat files; do
    password=$(cat "/run/secrets/${service}_db_password")
    psql --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" --set ON_ERROR_STOP=1 \
        --set role="cra_$service" --set password="$password" <<'SQL'
CREATE ROLE :"role" LOGIN PASSWORD :'password';
CREATE DATABASE :"role" OWNER :"role";
REVOKE CONNECT ON DATABASE :"role" FROM PUBLIC;
SQL
done
unset password
