#!/usr/bin/env bash
# Install the exact SDK pinned by global.json inside this checkout only.
set -euo pipefail
cd -- "$(dirname -- "$0")"
version=$(python3 -c 'import json; print(json.load(open("global.json"))["sdk"]["version"])')
if [[ ! -x .dotnet/dotnet ]] || ! .dotnet/dotnet --list-sdks | grep -Fq "$version ["; then
    mkdir -p .dotnet
    export TMPDIR
    TMPDIR=$(mktemp -d "$PWD/.dotnet/install.XXXXXXXX")
    trap 'rm -rf -- "$TMPDIR"' EXIT
    curl --proto '=https' --tlsv1.2 -fsSL https://dot.net/v1/dotnet-install.sh -o "$TMPDIR/dotnet-install.sh"
    bash "$TMPDIR/dotnet-install.sh" --version "$version" --install-dir "$PWD/.dotnet" --no-path
fi
[[ $(.dotnet/dotnet --version) == "$version" ]]
printf 'Local SDK %s is available at %s/.dotnet/dotnet\n' "$version" "$PWD"
