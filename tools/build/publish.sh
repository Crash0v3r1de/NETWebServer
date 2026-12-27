#!/usr/bin/env bash
# Publishes the programs as native executables for this system and reports their size.
# Needs clang and the zlib development files.
# Usage: publish.sh [--version 1.2.3]     default: the version in Directory.Build.props
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
arch="$([[ "$(uname -m)" == aarch64 ]] && echo arm64 || echo x64)"

version=()
if [[ "${1:-}" == --version ]]; then version=("-p:Version=${2:?--version needs a number}"); fi
commit="$(git -C "$root" rev-parse --short=12 HEAD 2>/dev/null || echo unknown)"
if [[ -n "$(git -C "$root" status --porcelain 2>/dev/null)" ]]; then commit+="-modified"; fi

for project in NETWebServer.Server NETWebServer.PhpHost; do
    echo "== Publish $project"
    dotnet publish "$root/src/Hosts/$project" -c Release -r "linux-$arch" -v quiet --nologo "-p:SourceRevisionId=$commit" ${version[@]+"${version[@]}"}
    find "$root/artifacts/linux/publish/$project/release_linux-$arch" -type f ! -name '*.dbg' -printf '%12s  %f\n'
done
