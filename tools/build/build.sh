#!/usr/bin/env bash
# Builds and tests everything, then publishes the program and tests the published version.
# Usage: build.sh [--quick]     --quick: build and test only; do not publish
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$root"

echo "== Restore"
dotnet restore NETWebServer.slnx --locked-mode -v quiet
echo "== Build"
dotnet build NETWebServer.slnx -c Release --no-restore -v quiet --nologo
echo "== Test"
dotnet test --solution NETWebServer.slnx -c Release --no-build

if [[ "${1:-}" != "--quick" ]]; then
    "$root/tools/build/publish.sh"
    arch="$([[ "$(uname -m)" == aarch64 ]] && echo arm64 || echo x64)"
    echo "== Test the published program"
    NWS_TEST_PROGRAM="$root/artifacts/linux/publish/NETWebServer.Server/release_linux-$arch/netwebserver" \
        dotnet test --project tests/NETWebServer.Server.Tests -c Release --no-build
fi
echo "All steps passed."
