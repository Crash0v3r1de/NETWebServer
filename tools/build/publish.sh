#!/usr/bin/env bash
# Publishes the program as a native executable for this system and reports its size.
# Needs clang and the zlib development files.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
arch="$([[ "$(uname -m)" == aarch64 ]] && echo arm64 || echo x64)"

commit="$(git -C "$root" rev-parse --short=12 HEAD 2>/dev/null || echo unknown)"
if [[ -n "$(git -C "$root" status --porcelain 2>/dev/null)" ]]; then commit+="-modified"; fi

echo "== Publish netwebserver"
dotnet publish "$root/src/Hosts/NETWebServer.Server" -c Release -r "linux-$arch" -v quiet --nologo "-p:SourceRevisionId=$commit"
find "$root/artifacts/linux/publish/NETWebServer.Server/release_linux-$arch" -type f ! -name '*.dbg' -printf '%12s  %f\n'
