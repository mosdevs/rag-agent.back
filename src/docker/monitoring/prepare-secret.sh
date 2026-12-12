#!/bin/sh
set -eu
repo_root=$(CDPATH= cd -- "$(dirname -- "$0")/../../.." && pwd)
secret_dir=${CRA_SECRET_DIRECTORY:-$repo_root/src/.docker/secrets}
case "$secret_dir" in /*) ;; *) echo "CRA_SECRET_DIRECTORY must be an absolute path." >&2; exit 1 ;; esac
[ -d "$secret_dir" ] && [ ! -L "$secret_dir" ] || { echo "Generate base local secrets first." >&2; exit 1; }
command -v openssl >/dev/null
umask 077
# noclobber prevents replacing an existing bootstrap password.
(set -C; openssl rand -hex 32 > "$secret_dir/grafana_admin_password") || { echo "Preserve the existing Grafana secret." >&2; exit 1; }
chmod 444 "$secret_dir/grafana_admin_password"
echo "Created the file-backed local Grafana password. Username: cra-admin."
