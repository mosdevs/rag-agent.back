#!/usr/bin/env bash
# Called only after the protected GitHub Environment authorizes this release.
set -euo pipefail
source_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
environment=${1:?staging or production is required}
release=${2:?immutable release.json path is required}
case "$environment" in staging|production) ;; *) echo 'Unsupported environment.' >&2; exit 1 ;; esac
: "${KUBE_CONFIG:?Protected environment KUBE_CONFIG is required}"
: "${KUBE_CONTEXT:?Explicit Kubernetes context is required}"
: "${CRA_NAMESPACE:?Explicit namespace is required}"
: "${CRA_CONFIG_REVISION:?Reviewed configuration revision is required}"
: "${CRA_PUBLIC_ORIGIN:?Public HTTPS origin is required}"
: "${CRA_SMOKE_ACCESS_TOKEN:?Approved existing smoke-account JWT is required}"
[[ $CRA_NAMESPACE == "cra-$environment" ]] || { echo 'Namespace does not match the selected environment.' >&2; exit 1; }
revision=$(git -C "$source_root" rev-parse HEAD)
[[ $CRA_CONFIG_REVISION == "$revision" ]] || { echo 'Environment configuration has not been approved for this revision.' >&2; exit 1; }
python3 "$source_root/ci/release.py" validate "$release"
python3 - "$release" "$revision" <<'PY'
import json, sys
if json.load(open(sys.argv[1]))['revision'] != sys.argv[2]:
    raise SystemExit('Release images and configuration must come from the same commit.')
PY
# Validate public origin and token syntax before any Kubernetes mutation.
python3 - <<'PY'
import os
from urllib.parse import urlsplit
p = urlsplit(os.environ['CRA_PUBLIC_ORIGIN'])
if p.scheme != 'https' or not p.hostname or p.hostname.endswith('.invalid') or p.username or p.password or p.path not in ('', '/') or p.query or p.fragment:
    raise SystemExit('Configure an approved public HTTPS origin.')
if any(c.isspace() for c in os.environ['CRA_SMOKE_ACCESS_TOKEN']):
    raise SystemExit('Smoke JWT must not contain whitespace.')
PY
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT
umask 077
printf '%s\n' "$KUBE_CONFIG" > "$scratch/kubeconfig"
unset KUBE_CONFIG
export KUBECONFIG="$scratch/kubeconfig"
# Kubeconfig is a protected environment secret; no user credentials are printed.
kubectl --context "$KUBE_CONTEXT" config view --raw --minify -o json > "$scratch/context.json"
python3 - "$scratch/context.json" <<'PY'
import json, sys
value=json.load(open(sys.argv[1]))
if any('exec' in user.get('user', {}) for user in value.get('users', [])):
    raise SystemExit('This reference pipeline requires directly provisioned runner credentials, without exec plugins.')
PY
kubectl kustomize "$source_root/deploy/kubernetes/overlays/$environment" > "$scratch/source.yaml"
python3 "$source_root/ci/render-release.py" "$scratch/source.yaml" "$source_root/deploy/kubernetes/jobs" "$release" "$CRA_NAMESPACE" "$scratch/rendered"
kube=(kubectl --context "$KUBE_CONTEXT" --namespace "$CRA_NAMESPACE")
# Validate APIs/admission before changing either schema or running workloads.
# First-time namespace/controller bootstrap is an operator prerequisite.
"${kube[@]}" get namespace "$CRA_NAMESPACE" >/dev/null
"${kube[@]}" apply --dry-run=server -f "$scratch/rendered/all.yaml" >/dev/null
"${kube[@]}" apply -f "$scratch/rendered/prerequisites.yaml" >/dev/null
"${kube[@]}" wait --for=condition=Ready externalsecret --all --timeout=180s
for component in auth chat file; do
    "${kube[@]}" apply --dry-run=server -f "$scratch/rendered/$component-migrate.yaml" >/dev/null
done
# No replicas run EF migrations. migrate.sh advisory locking also serializes other
# release runners. SQL must be reviewed as additive; never auto-down-migrate.
for component in auth chat file; do
    job_name="cra-$component-migrate-${revision:0:8}-${GITHUB_RUN_ID:-local}-${GITHUB_RUN_ATTEMPT:-$BASHPID}"
    python3 - "$scratch/rendered/$component-migrate.yaml" "$job_name" <<'PY'
from pathlib import Path
import sys, yaml
path=Path(sys.argv[1]); value=yaml.safe_load(path.read_text())
value['metadata']['name']=sys.argv[2]
path.write_text(yaml.safe_dump(value, sort_keys=False))
PY
    "${kube[@]}" create -f "$scratch/rendered/$component-migrate.yaml" >/dev/null
    "${kube[@]}" wait --for=condition=complete "job/$job_name" --timeout=720s
    # Job TTL preserves trusted diagnostics. DB errors can include private schema
    # details; this pipeline never prints Job logs into Actions output.
done
"${kube[@]}" apply -f "$scratch/rendered/workloads.yaml" >/dev/null
for deployment in auth-service chat-service file-service gateway; do
    "${kube[@]}" rollout status "deployment/$deployment" --timeout=480s
done
python3 "$source_root/ci/smoke.py"
printf 'Released revision %s to %s; schema rollback requires an operator plan.\n' "$revision" "$environment"
