#!/bin/sh
# Install a complete relocatable interpreter. A host venv alone cannot run in Chat's image.
set -eu
umask 022
src=$(CDPATH='' cd -- "$(dirname -- "$0")/.." && pwd)
lock="$src/CRA.RagService/Bridge/requirements.lock"
version=3.12.16
runtime="$src/.docker/rag-runtime"

if [ "$(uname -s)" != Linux ] || ! command -v uv >/dev/null 2>&1; then
    echo 'Run this script with uv on a Linux host matching the Chat image architecture.' >&2
    exit 1
fi

fingerprint="$version $(sha256sum "$lock" | cut -d ' ' -f 1)"
if [ -e "$runtime" ] || [ -L "$runtime" ]; then
    if [ -x "$runtime/bin/python" ] && [ -f "$runtime/.rag-lock" ] && [ "$(cat "$runtime/.rag-lock")" = "$fingerprint" ]; then
        echo "RAG runtime already installed at $runtime"
        exit 0
    fi
    echo "Existing runtime at $runtime differs. Move it aside before installing a new one." >&2
    exit 1
fi

mkdir -p -m 700 "$src/.docker"
stage=$(mktemp -d "$src/.docker/runtime.XXXXXXXX")
trap 'rm -rf -- "$stage"' EXIT
trap 'exit 1' INT TERM HUP
uv python install --no-bin --install-dir "$stage" "$version"
set -- "$stage"/cpython-"$version"-linux-*-gnu
if [ "$#" != 1 ] || [ ! -x "$1/bin/python" ]; then
    echo 'Could not locate the standalone glibc Python runtime.' >&2
    exit 1
fi
python_dir=$1
uv pip install --python "$python_dir/bin/python" --target "$python_dir/lib/python3.12/site-packages" \
    --link-mode copy --compile-bytecode --only-binary :all: --require-hashes -r "$lock"
printf '%s\n' "$fingerprint" > "$python_dir/.rag-lock"
# Chat reads the runtime through a read-only mount. NLTK requires the bundled
# language files to be protected against group and world writes on the host.
chmod -R a+rX,go-w "$python_dir"
mv -T "$python_dir" "$runtime"
echo "Installed the RAG runtime at $runtime"
