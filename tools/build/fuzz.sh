#!/usr/bin/env bash
# Runs the fuzzer for one target, or for all of them side by side.
# Usage: fuzz.sh [target|all] [minutes] [seed]
set -euo pipefail
target="${1:-all}"
minutes="${2:-10}"
seed="${3:-$RANDOM}"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
project="$root/tests/NETWebServer.Fuzz"
program="$(mktemp -d)"
trap 'rm -rf "$program"' EXIT

dotnet publish "$project" -c Release -o "$program/run" -v quiet --nologo
# A second copy does the work, because an assembly cannot be changed while it is loaded.
cp -r "$program/run" "$program/tool"
dotnet "$program/tool/NETWebServer.Fuzz.dll" --instrument "$program/run"

[[ "$target" == all ]] && targets=(http1-head http1-chunked http1-response cgi-response fastcgi memcached dns preface client-hello cache-file cache-headers config hpack http3 jwt) || targets=("$target")
pids=()
for name in "${targets[@]}"; do
    output="$root/artifacts/linux/fuzz/$name"
    mkdir -p "$output"
    dotnet "$program/run/NETWebServer.Fuzz.dll" "$name" "$minutes" "$project/corpus/$name" "$output" "$seed" &
    pids+=($!)
done
failed=0
for pid in "${pids[@]}"; do wait "$pid" || failed=1; done
[[ $failed == 0 ]] || { echo "failed, seed $seed" >&2; exit 1; }
