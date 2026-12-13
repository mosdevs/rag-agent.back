#!/usr/bin/env bash
set -euo pipefail
source_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
export PYTHONDONTWRITEBYTECODE=1
python3 "$source_root/ci/test_delivery.py"
python3 -B -m unittest discover -s "$source_root/CRA.RagService/Bridge/tests" -p 'test_*.py'
python3 -B -m unittest discover -s "$source_root/windows-dev/tests" -p 'test_*.py'
for script in "$source_root/ci/"*.sh "$source_root/docker/"*.sh; do bash -n "$script"; done
scratch=$(mktemp -d)
repo_root=$(cd -- "$source_root/.." && pwd)
if [[ -d "$repo_root/.github/workflows" ]]; then
    workflows=("$repo_root/.github/workflows/"*.yml)
    actionlint_config="$repo_root/.github/actionlint.yaml"
else
    # The source templates are linted before GitHub workflow files are promoted.
    workflows=("$source_root/ci/workflows/"*.yml)
    actionlint_config="$source_root/ci/actionlint.yaml"
fi
trap 'rm -rf -- "$scratch"' EXIT
actionlint -config-file "$actionlint_config" "${workflows[@]}"
for environment in staging production; do
    kubectl kustomize "$source_root/deploy/kubernetes/overlays/$environment" > "$scratch/$environment.yaml"
done
python3 "$source_root/ci/validate-kubernetes.py" "$scratch/staging.yaml" "$scratch/production.yaml"
