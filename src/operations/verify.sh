#!/usr/bin/env bash
# Reproducible backend gates. Tests use disposable databases and controlled providers.
set -euo pipefail
source_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
repository_root=$(cd -- "$source_root/.." && pwd)
dotnet_command=${DOTNET_COMMAND:-$repository_root/.dotnet/dotnet}
if [[ ! -x $dotnet_command ]]; then dotnet_command=dotnet; fi
results=${1:-$(mktemp -d /tmp/cra-verification.XXXXXX)}
mkdir -p -- "$results"
results=$(cd -- "$results" && pwd)
if find "$results" -name '*.trx' -print -quit | read -r _; then
    printf '%s\n' 'Use an empty results directory so old reports cannot mask a failed run.' >&2
    exit 1
fi
cd -- "$source_root"
printf 'Reports: %s\n' "$results"
python3 -B -m unittest discover -s "$source_root/CRA.RagService/Bridge/tests" -p 'test_*.py'
"$dotnet_command" restore CRA.RagChatbot.sln --disable-parallel
"$dotnet_command" build CRA.RagChatbot.sln --no-restore --disable-build-servers -m:1
"$dotnet_command" format CRA.RagChatbot.sln --verify-no-changes --no-restore
"$dotnet_command" test CRA.RagChatbot.sln --no-build --no-restore -m:1 \
    --logger trx --results-directory "$results"
python3 "$source_root/operations/validate-results.py" "$results"
git diff --check
