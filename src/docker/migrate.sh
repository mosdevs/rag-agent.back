#!/bin/sh
set -eu
export PGPASSWORD="$(cat /run/secrets/database_password)"
exec psql --no-psqlrc --set ON_ERROR_STOP=1 --file /migrations/migration.sql
